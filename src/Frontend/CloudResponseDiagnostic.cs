using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentHarness.Frontend;

internal sealed record CloudHttpShape(string Method, int Status, string ContentType);
internal sealed record CloudResponseDiagnostic(CloudHttpShape[] Http, string[] RpcKeys, string[] ResultKeys,
    bool? IsError, int? ErrorCode, string? ErrorMessage)
{
    // Strict vocabulary projection, not a best-effort denylist. Unknown words (including
    // opaque credentials), URLs, bearer tails and quoted values cannot survive persistence.
    private static readonly HashSet<string> Words = new("device ready found tool invoking occurred exists expired SessionNotFound sessionKind sessionProperties sessionId invalid missing required not supported unavailable permission denied pool capacity session error failed allocation internal server request argument arguments is are was the for no available agentic local human default user authentication authorization timeout exhausted".Split(' '), StringComparer.OrdinalIgnoreCase);
    internal static string? SafeMessage(string? text)
    {
        if (text is null) return null;
        text = Regex.Replace(text, @"(?i)\b(?:https?://|www\.)\S+|\bBearer\s+\S+", " [redacted] ");
        return string.Join(" ", Regex.Matches(text[..Math.Min(text.Length, 4096)], @"[A-Za-z][A-Za-z0-9_]*|\[redacted\]")
            .Select(m => Words.Contains(m.Value) ? m.Value : "[redacted]").Take(60));
    }
    private static string[] Keys(JsonElement value) => value.ValueKind != JsonValueKind.Object ? [] :
        value.EnumerateObject().Select(p => new[] { "jsonrpc", "id", "result", "error", "content", "structuredContent", "isError", "code", "message", "sessionId", "status", "text", "type", "_meta" }
            .Contains(p.Name, StringComparer.OrdinalIgnoreCase) ? p.Name.ToLowerInvariant() : "[other]").Distinct().Take(20).ToArray();
    internal static CloudResponseDiagnostic FromResult(JsonElement result) => FromWire(result, []);
    internal static CloudResponseDiagnostic FromWire(JsonElement root, CloudHttpShape[] http)
    {
        if (root.ValueKind != JsonValueKind.Object) return new(http, [], [], null, null, null);
        var result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object ? r : root;
        bool? isError = null;
        int? code = null;
        string? message = null;
        void Error(JsonElement value, int depth = 0)
        {
            if (value.ValueKind != JsonValueKind.Object || depth > 4) return;
            if (value.TryGetProperty("error", out var e)) { Error(e, depth + 1); }
            if (value.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n)) code = n;
            if (value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = SafeMessage(m.GetString());
        }
        Error(root); Error(result);
        if (result.TryGetProperty("isError", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False) isError = flag.GetBoolean();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var item in content.EnumerateArray().Take(10))
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    var value = text.GetString()!;
                    try { using var json = JsonDocument.Parse(value); Error(json.RootElement); }
                    catch (JsonException) { if (isError == true) message = SafeMessage(value); }
                }
        return new(http, Keys(root), Keys(result), isError, code, message);
    }
}
internal sealed class CloudSessionOutcomeException(CloudResponseDiagnostic diagnostic) : InvalidOperationException("session_response_unknown")
{
    internal CloudResponseDiagnostic Diagnostic { get; } = diagnostic;
}

/// <summary>Observes the bytes the real SDK reads; never buffers/delays an SSE stream.
/// Raw prefix stays in memory only, bounded to 64 KiB. No URLs, headers or raw body escape.</summary>
internal sealed class CloudResponseObserver(HttpMessageInvoker upstream) : HttpMessageHandler
{
    private readonly List<CloudHttpShape> http = [];
    private readonly object gate = new();
    internal CloudResponseDiagnostic Diagnostic { get; private set; } = new([], [], [], null, null, null);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var method = request.Method.Method;
        if (request.Content is not null)
        {
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            if (json.RootElement.TryGetProperty("method", out var m))
                method = m.GetString() is "initialize" or "notifications/initialized" or "tools/list" or "tools/call" or "ping" ? m.GetString()! : "other";
        }
        var response = await upstream.SendAsync(request, ct);
        var type = response.Content.Headers.ContentType?.MediaType;
        type = type is "application/json" or "text/event-stream" ? type : "other";
        lock (gate)
        {
        http.Add(new(method, (int)response.StatusCode, type));
        if (http.Count > 10) http.RemoveAt(0);
        Diagnostic = Diagnostic with { Http = http.ToArray() };
        }
        // The SDK may throw on HTTP failures without consuming the body. Bound only JSON
        // error buffering; successful SSE remains incremental and never waits for EOF.
        if (method is "tools/call" or "tools/list" or "initialize" && !response.IsSuccessStatusCode && type == "application/json")
        {
            try
            {
                await response.Content.LoadIntoBufferAsync(65536, ct);
                Observe(await response.Content.ReadAsByteArrayAsync(ct), type);
            }
            catch (HttpRequestException) { /* Oversized error: retain HTTP shape only. */ }
        }
        if (method is "tools/call" or "tools/list" or "initialize") response.Content = new ObservedContent(response.Content, bytes => Observe(bytes, type));
        return response;
    }
    private void Observe(byte[] bytes, string type)
    {
        lock (gate)
        {
        try
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (type == "text/event-stream")
            {
                var events = text.Replace("\r\n", "\n").Split("\n\n");
                foreach (var frame in events.SkipLast(1))
                {
                    var data = string.Join("\n", frame.Split('\n').Where(l => l.StartsWith("data:")).Select(l => l[5..].TrimStart(' ')));
                    if (data.Length == 0) continue;
                    using var json = JsonDocument.Parse(data);
                    Diagnostic = CloudResponseDiagnostic.FromWire(json.RootElement, http.ToArray());
                }
            }
            else { using var json = JsonDocument.Parse(text); Diagnostic = CloudResponseDiagnostic.FromWire(json.RootElement, http.ToArray()); }
        }
        catch (JsonException) { /* Partial, malformed or oversized response retains HTTP-only shape. */ }
        }
    }
    private sealed class ObservedContent : HttpContent
    {
        private readonly HttpContent inner;
        private readonly Action<byte[]> observe;
        internal ObservedContent(HttpContent inner, Action<byte[]> observe)
        {
            this.inner = inner; this.observe = observe;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await (await CreateContentReadStreamAsync()).CopyToAsync(stream);
        protected override async Task<Stream> CreateContentReadStreamAsync() => new ObservedStream(await inner.ReadAsStreamAsync(), observe);
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
    private sealed class ObservedStream(Stream inner, Action<byte[]> observe) : Stream
    {
        private readonly MemoryStream prefix = new();
        private void Record(ReadOnlySpan<byte> bytes)
        {
            var count = Math.Min(bytes.Length, 65536 - (int)prefix.Length);
            if (count <= 0) return;
            prefix.Write(bytes[..count]); observe(prefix.ToArray());
        }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); Record(buffer.AsSpan(offset, n)); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await inner.ReadAsync(buffer, ct); Record(buffer.Span[..n]); return n; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); prefix.Dispose(); } base.Dispose(disposing); }
    }
}
