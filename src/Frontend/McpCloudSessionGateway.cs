using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Client;

namespace AgentHarness.Frontend;

internal interface ICloudSessionMcpTransport
{
    Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null);
    Task<Tool[]> ListDesktopAsync(string sessionId, CancellationToken ct) => Task.FromResult(Array.Empty<Tool>());
}

/// <summary>Server-only lifecycle and session-scoped desktop transport. Desktop effects require a saved-receipt dispatch permit.</summary>
internal sealed class CloudSessionMcpTransport(IServiceProvider services) : ICloudSessionMcpTransport
{
    // One singleton transport owns the desktop MCP client lifecycle gate. End/status remain independent.
    private readonly DesktopIoScheduler desktopIo = new();
    private static readonly string[] Names = ["mcp_W365ComputerUse_StartSession", "mcp_W365ComputerUse_GetSessionDetails", "mcp_W365ComputerUse_EndSession"];
    /// <summary>Live 2026-12-15: two StartSession calls sent no response headers within 60 s and became Unknown
    /// (blocking Studio) while the pool showed 0 active. Upstream lists "Timeout on Start Session: device provisioning
    /// took too long". StartSession is never retried (no confirmed idempotency field), so give it longer; every other
    /// call keeps the 60 s bound.</summary>
    internal static TimeSpan RequestTimeout(string tool) =>
        tool == Names[0] ? TimeSpan.FromSeconds(180) : TimeSpan.FromSeconds(60);
    public async Task<Tool[]> ListDesktopAsync(string sessionId, CancellationToken ct)
    {
        if (!CloudSessionJournal.ValidSessionId(sessionId)) throw new InvalidOperationException("session_identity_required");
        using var io = await desktopIo.EnterAsync(false, ct);
        try
        {
            using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("BrowserMcp");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await services.GetRequiredService<IAgentUserMcpTokenProvider>().GetAccessTokenAsync(ct));
            var transport = new SseClientTransport(new SseClientTransportOptions { Endpoint = McpEndpoint.Current, TransportMode = HttpTransportMode.StreamableHttp }, http);
            await using var client = await McpClientFactory.CreateAsync(transport, cancellationToken: ct);
            var response = await client.SendRequestAsync(new JsonRpcRequest { Method = "tools/list", Params = new JsonObject { ["_meta"] = new JsonObject { ["sessionId"] = sessionId } } }, ct);
            var catalog = response.Result?.Deserialize<ListToolsResult>() ?? throw new InvalidOperationException("desktop_catalog_unavailable");
            if (!string.IsNullOrEmpty(catalog.NextCursor) || catalog.Tools.Count > 100 || catalog.Tools.Select(t => t.Name).Distinct().Count() != catalog.Tools.Count)
                throw new InvalidOperationException("desktop_catalog_invalid");
            return catalog.Tools.Where(t => CloudDesktop.Allowed.Contains(t.Name)).ToArray();
        }
        catch (Exception ex) { LogFailure("catalog", ex); throw; }
    }
    public async Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null)
    {
        var screenshot = name == "take_screenshot";
        var desktop = CloudDesktop.Allowed.Contains(name);
        if (!screenshot && !desktop && !Names.Contains(name, StringComparer.Ordinal)) throw new InvalidOperationException("session_tool_denied");
        if (desktop && !screenshot && dispatch is not CloudDesktopDispatch) throw new InvalidOperationException("desktop_dispatch_required");
        string? sessionId = null;
        if ((screenshot || desktop) && (!args.TryGetValue("sessionId", out var sid) || sid is not string saved || !CloudSessionJournal.ValidSessionId(sessionId = saved)))
            throw new InvalidOperationException("session_identity_required");
        if (screenshot && dispatch is not CloudDesktopDispatch && args.Count != 1) throw new InvalidOperationException("session_identity_required");
        using var io = desktop ? await desktopIo.EnterAsync(screenshot && dispatch is null, ct) : null;
        ct = io?.Token ?? ct;
        {
            using var http = new HttpMessageInvoker(services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("BrowserMcp"), disposeHandler: false);
            using var observer = new CloudResponseObserver(http);
            try
            {
            var tokens = services.GetRequiredService<IAgentUserMcpTokenProvider>();
            var bearer = await tokens.GetAccessTokenAsync(ct);
            using var observedHttp = new HttpClient(observer) { Timeout = RequestTimeout(name) };
            observedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            var transport = new SseClientTransport(new SseClientTransportOptions
            {
                Endpoint = McpEndpoint.Current,
                TransportMode = HttpTransportMode.StreamableHttp
            }, observedHttp);
            await using var client = await McpClientFactory.CreateAsync(transport, cancellationToken: ct);
            if (screenshot || desktop)
            {
                // Same mechanism as upstream 5ba8194 RefreshW365DesktopToolsAsync.
                var catalog = await client.SendRequestAsync(new JsonRpcRequest
                {
                    Method = "tools/list", Params = new JsonObject { ["_meta"] = new JsonObject { ["sessionId"] = sessionId } }
                }, ct);
                var tools = catalog.Result?.Deserialize<ListToolsResult>();
                if (tools?.Tools?.Count(t => t.Name == name) != 1 || !string.IsNullOrEmpty(tools.NextCursor))
                    throw new BrowserPolicyException(503, "desktop_catalog_unavailable");
                // The model sees the session catalog schema; honor declared optional screenshot
                // arguments rather than applying the viewer's ID-only contract to agent tools.
                if (dispatch is CloudDesktopDispatch)
                {
                    var schema = tools.Tools.Single(t => t.Name == name).InputSchema;
                    if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object &&
                        args.Keys.Any(k => k != "sessionId" && !properties.TryGetProperty(k, out _)))
                        throw new BrowserPolicyException(400, "desktop_arguments_denied");
                    if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array &&
                        required.EnumerateArray().Any(k => k.ValueKind != JsonValueKind.String || !args.ContainsKey(k.GetString()!)))
                        throw new BrowserPolicyException(400, "desktop_arguments_denied");
                }
            }
            else
            {
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                if (!tools.Any(t => t.Name == name)) throw new InvalidOperationException("session_tool_unavailable");
            }
            dispatch?.Connected();
            // Never retry StartSession. Upstream api-reference (2026-11) documents an idempotency key, but the
            // live StartSession input schema has not been re-captured to confirm its field name; until then
            // a lost StartSession response stays Unknown and blocks (see CloudSessionJournal).
            var arguments = args.ToDictionary(x => x.Key, x => x.Value);
            var result = name == Names[0] || dispatch is CloudDesktopDispatch
                ? await (dispatch ?? throw new InvalidOperationException("session_dispatch_required")).SendAsync(
                    async () => await client.CallToolAsync(name, arguments, cancellationToken: ct))
                : await client.CallToolAsync(name, arguments, cancellationToken: ct);
            var projected = JsonSerializer.SerializeToNode(result)!.AsObject();
            projected["_studioReceipt"] = JsonSerializer.SerializeToNode(observer.Diagnostic);
            return JsonSerializer.SerializeToElement(projected);
            }
            catch (CloudSessionStartCancelledException) { throw; }
            catch (BrowserPolicyException) { throw; }
            catch (Exception ex)
            {
                LogFailure("call", ex);
                throw new CloudSessionOutcomeException(observer.Diagnostic);
            }
        }

    }
    private void LogFailure(string stage, Exception ex) =>
        services.GetService<ILogger<CloudSessionMcpTransport>>()?.LogWarning("Studio MCP failed: stage={Stage} category={Category} types={Types}", stage, BrowserTurnFailure.Category(ex), BrowserTurnFailure.ExceptionShape(ex));
}

/// <summary>Inputs captured via live tools/list. Outputs have no live outputSchema:
/// only the sample's sessionId and documented Waiting/Live/Ready status are consumed.
/// No undocumented missing-ID recovery or release-success contract is invented.</summary>
internal sealed class McpCloudSessionGateway(ICloudSessionMcpTransport transport) : ICloudSessionGateway
{
    /// <summary>Bounded vocabulary token of the last GetSessionDetails status (live 2026-11-06: an
    /// unmapped status left a real allocated session Unknown with no clue why).</summary>
    public static string? LastRemoteStatus { get; private set; }
    public Task<int?> CapacityAsync(string pool, CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<string?> ReconcileAsync(CloudSessionReceipt receipt, CancellationToken ct) => Task.FromResult<string?>(null);
    public async Task<string> CheckoutAsync(CloudSessionReceipt receipt, ICloudSessionStartDispatch dispatch, CancellationToken ct)
    {
        // Captured live schema explicitly recommends omitting optional sessionKind:
        // it is not supported in every environment. Identity remains the same agent user.
        var result = await transport.CallAsync("mcp_W365ComputerUse_StartSession", new Dictionary<string, object?>(), ct, dispatch);
        try
        {
            var id = Property(result, "sessionId");
            if (!CloudSessionJournal.ValidSessionId(id)) throw new InvalidOperationException("session_start_outcome_unknown");
            return id!;
        }
        catch (Exception)
        {
            var diagnostic = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("_studioReceipt", out var saved)
                ? saved.Deserialize<CloudResponseDiagnostic>() : CloudResponseDiagnostic.FromResult(result);
            throw new CloudSessionOutcomeException(diagnostic!);
        }
    }
    public async Task<string> ReadAsync(CloudSessionReceipt receipt, CancellationToken ct)
    {
        LastRemoteStatus = null;
        JsonElement result;
        try { result = await transport.CallAsync("mcp_W365ComputerUse_GetSessionDetails", Args(receipt), ct); }
        catch (CloudSessionOutcomeException ex) when (DeviceNotReady(ex.Diagnostic))
        { LastRemoteStatus = "device_not_ready"; return "Starting"; }
        catch (CloudSessionOutcomeException ex) when (receipt.EndAttempted && ex.Diagnostic.IsError == true && ex.Diagnostic.Http.Any(h => h.Method == "tools/call" && h.Status == 200))
        { LastRemoteStatus = "ended:details-gone-after-end"; return "Ended"; }
        var diagnostic = Diagnostic(result);
        if (DeviceNotReady(diagnostic)) { LastRemoteStatus = "device_not_ready"; return "Starting"; }
        // Live 2026-11-06 (session 77b0b273): after an accepted EndSession, GetSessionDetails for the same
        // ID returns a tool-level isError (HTTP 200) and the pool reported active=0. The service exposes no
        // other release signal, so a tool error for OUR ended session ID is treated as released.
        if (receipt.EndAttempted && diagnostic.IsError == true && diagnostic.Http.Any(h => h.Method == "tools/call" && h.Status == 200))
        { LastRemoteStatus = "ended:details-gone-after-end"; return "Ended"; }
        try
        {
        var returned = Property(result, "sessionId");
        if (returned is null) { LastRemoteStatus = "(no sessionId)"; return "Unknown"; }
        if (returned != receipt.SessionId) throw new InvalidOperationException("session_identity_mismatch");
        var status = Property(result, "status");
        LastRemoteStatus = status is not null && System.Text.RegularExpressions.Regex.IsMatch(status, "^[A-Za-z_-]{1,32}$") ? status
            : status is null ? "(none; keys: " + PayloadShape(result) + ")" : "(unrecognized)";
        // Live 2026-11-06 (sessions 00ee364a, e13220a2): while booting the payload carries status=Waiting;
        // once ready GetSessionDetails returns session metadata {sessionId, createdAt, lastUsedAt,
        // environment, screenShareUrl} with NO status field. A matching sessionId with that ready-shape
        // (createdAt + screenShareUrl present) is Live.
        if (status is null && HasField(result, "createdAt") && HasField(result, "screenShareUrl")) { LastRemoteStatus = "(ready-shape)"; return "Live"; }
        return status switch { "Ready" => "Live", "Waiting" or "Live" => "Starting", _ => "Unknown" };
        }
        catch (Exception) { throw new CloudSessionOutcomeException(diagnostic); }
    }
    private static CloudResponseDiagnostic Diagnostic(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("_studioReceipt", out var saved)
            ? saved.Deserialize<CloudResponseDiagnostic>()! : CloudResponseDiagnostic.FromResult(result);
    private static bool DeviceNotReady(CloudResponseDiagnostic diagnostic) =>
        (diagnostic.ErrorCode == 503 || diagnostic.Http.Any(h => h.Method == "tools/call" && h.Status == 503)) &&
        System.Text.RegularExpressions.Regex.IsMatch(diagnostic.ErrorMessage ?? "", @"(?i)\bdevice\s+(?:is\s+)?not\s+ready\b") &&
        // A discovery/initialize outage is not a known device's starting state.
        (diagnostic.Http.Length == 0 || diagnostic.Http.Any(h => h.Method == "tools/call"));
    public async Task CheckinAsync(CloudSessionReceipt receipt, CancellationToken ct)
    {
        var result = await transport.CallAsync("mcp_W365ComputerUse_EndSession", Args(receipt), ct);
        try { _ = Property(result, "status"); } // Reject isError; acceptance is NOT proof of release.
        catch (Exception) { throw new CloudSessionOutcomeException(Diagnostic(result)); }
    }
    private static Dictionary<string, object?> Args(CloudSessionReceipt row)
    {
        if (!CloudSessionJournal.ValidSessionId(row.SessionId)) throw new InvalidOperationException("session_identity_required");
        return new() { ["sessionId"] = row.SessionId };
    }
    /// <summary>Property NAMES (and string values only when they are short enum-like tokens) of the
    /// GetSessionDetails payload; never URLs, tokens or free text. Live 2026-11-06: payload had a
    /// sessionId but no "status" field.</summary>
    private static string PayloadShape(JsonElement result)
    {
        var parts = new List<string>();
        void Walk(JsonElement e, string prefix, int depth)
        {
            if (e.ValueKind != JsonValueKind.Object || depth > 2) return;
            foreach (var p in e.EnumerateObject())
            {
                if (parts.Count >= 40 || !System.Text.RegularExpressions.Regex.IsMatch(p.Name, "^[A-Za-z0-9_@.-]{1,40}$")) continue;
                var v = p.Value.ValueKind == JsonValueKind.String && System.Text.RegularExpressions.Regex.IsMatch(p.Value.GetString()!, "^[A-Za-z_]{1,24}$")
                    ? "=" + p.Value.GetString() : ":" + p.Value.ValueKind.ToString().ToLowerInvariant();
                parts.Add(prefix + p.Name + v);
                Walk(p.Value, prefix + p.Name + ".", depth + 1);
            }
        }
        foreach (var p in result.EnumerateObject())
        {
            if (p.Name.Equals("structuredContent", StringComparison.OrdinalIgnoreCase)) Walk(p.Value, "sc.", 0);
            if (p.Name.Equals("content", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
                foreach (var item in p.Value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        try { using var json = JsonDocument.Parse(text.GetString()!); Walk(json.RootElement.Clone(), "t.", 0); }
                        catch (JsonException) { parts.Add("t:freetext"); }
                    }
        }
        var s = string.Join(",", parts);
        return s.Length > 600 ? s[..600] : s;
    }
    private static bool HasField(JsonElement result, string name)
    {
        try { return Property(result, name) is { Length: > 0 }; }
        catch (InvalidOperationException) { return false; }
    }
    internal static string? Property(JsonElement result, string name)
    {
        if (result.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("session_result_invalid");
        if ((result.TryGetProperty("isError", out var error) || result.TryGetProperty("IsError", out error)) && error.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException("session_tool_error");
        var matches = new HashSet<string>(StringComparer.Ordinal);
        // Only MCP envelopes and their direct JSON payloads are authoritative.
        // Do not collect a status from arbitrary nested metadata or unrelated images.
        void Payload(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object) return;
            if (name == "status" && !element.EnumerateObject().Any(p => p.Name.Equals("sessionId", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)) return;
            foreach (var p in element.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    matches.Add(p.Value.GetString()!);
        }
        foreach (var p in result.EnumerateObject())
        {
            if (p.Name.Equals("structuredContent", StringComparison.OrdinalIgnoreCase)) Payload(p.Value);
            if (p.Name.Equals("content", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
                foreach (var item in p.Value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        try { using var json = JsonDocument.Parse(text.GetString()!); Payload(json.RootElement); }
                        catch (JsonException) { /* Free text is not an authoritative status. */ }
                    }
        }
        if (matches.Count > 1) throw new InvalidOperationException("session_result_ambiguous");
        return matches.SingleOrDefault();
    }
}
