using System.Net.Sockets;

namespace AgentHarness.Frontend;

internal static class BrowserModelTransport
{
    // Live trace: pooled TLS read-ahead reset on the next model POST after a 13.5s tool.
    // Retire idle connections before that gap; do not extend tool or turn deadlines.
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5)
    };

    internal static bool IsConnectionReset(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is SocketException { SocketErrorCode: SocketError.ConnectionReset }) return true;
        return false;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode is null && IsConnectionReset(ex) && !ct.IsCancellationRequested)
        {
            // One retry of inference only, before any response headers/stream are observed.
            // The completed desktop results remain in the identical input. Never replay tools,
            // HTTP error statuses, partial SSE, or a cancelled turn. A second reset escapes.
            using var retry = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version, VersionPolicy = request.VersionPolicy,
                Content = new ByteArrayContent(await request.Content!.ReadAsByteArrayAsync(ct))
            };
            foreach (var header in request.Headers) retry.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var header in request.Content.Headers) retry.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return await http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }
}
