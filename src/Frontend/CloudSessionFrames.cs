using System.Buffers.Binary;
using System.Text.Json;

namespace AgentHarness.Frontend;

/// <summary>On-demand, non-persisted PNGs only. No ARI/MCP credentials or connection URLs cross the BFF.</summary>
internal sealed class CloudSessionFrames(CloudSessionJournal journal, ICloudSessionMcpTransport transport, IConfiguration config)
{
    private readonly SemaphoreSlim capture = new(1, 1);
    private readonly PresenterRequestBudget budget = new(30); // 20 reads/min at 3s + 10 reconnect/burst reads.
    internal static bool Watchable(CloudSessionReceipt? row) => row is { State: "Live", EndRequested: false, Attempted: true } && CloudSessionJournal.ValidSessionId(row.SessionId);
    private CloudSessionReceipt Owned(string owner, string conversation, string expected)
    {
        var row = journal.Read(owner, conversation);
        if (row is null) throw new BrowserPolicyException(409, "no_browser_session");
        if (row.SessionId != expected) throw new BrowserPolicyException(409, "session_identity_mismatch");
        if (!Watchable(row) || row.AgentUser != config["Frontend:AgentUserId"]) throw new BrowserPolicyException(409, "session_not_viewable");
        return row;
    }
    internal Task<byte[]> ReadAsync(string owner, string conversation, string expected, CancellationToken ct) => ReadCoreAsync(owner, conversation, expected, ct, false);
    internal Task<byte[]> ReadRecordingAsync(string owner, string conversation, string expected, CancellationToken ct) => ReadCoreAsync(owner, conversation, expected, ct, true);
    private async Task<byte[]> ReadCoreAsync(string owner, string conversation, string expected, CancellationToken ct, bool recording)
    {
        Owned(owner, conversation, expected);
        if (!await capture.WaitAsync(0, ct)) throw new BrowserPolicyException(429, "frame_rate_limited");
        try
        {
            if (!recording) budget.Consume(owner);
            Owned(owner, conversation, expected);
            var result = await transport.CallAsync("take_screenshot", new Dictionary<string, object?> { ["sessionId"] = expected }, ct);
            Owned(owner, conversation, expected); // End/retirement during I/O discards the frame.
            return Parse(result);
        }
        catch (BrowserPolicyException) { throw; }
        catch (Exception) { throw new BrowserPolicyException(502, "frame_unavailable"); }
        finally { capture.Release(); }
    }
    internal static byte[] Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || result.GetRawText().Length > 4 * 1024 * 1024 ||
            result.EnumerateObject().Any(p => p.Name.Equals("isError", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.False))
            throw new BrowserPolicyException(502, "frame_unavailable");
        var content = result.EnumerateObject().SingleOrDefault(p => p.Name.Equals("content", StringComparison.OrdinalIgnoreCase)).Value;
        if (content.ValueKind != JsonValueKind.Array) throw new BrowserPolicyException(502, "frame_unavailable");
        var images = content.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("type", out var type) && type.GetString() == "image").ToArray();
        if (images.Length != 1 || !images[0].TryGetProperty("mimeType", out var mime) || mime.GetString() != "image/png" ||
            !images[0].TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String)
            throw new BrowserPolicyException(502, "frame_unavailable");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data.GetString()!); }
        catch (FormatException) { throw new BrowserPolicyException(502, "frame_unavailable"); }
        if (bytes.Length < 45 || bytes.Length > 3 * 1024 * 1024 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) is 0 or > 8192 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) is 0 or > 8192 || !bytes.AsSpan(bytes.Length - 8, 4).SequenceEqual("IEND"u8))
            throw new BrowserPolicyException(502, "frame_unavailable");
        return bytes;
    }
}
