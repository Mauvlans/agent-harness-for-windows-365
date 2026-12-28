using System.Net.Http.Headers;
using ModelContextProtocol.Client;

namespace AgentHarness.Frontend;

/// <summary>Turn-scoped client with server-only agent-user token. No tools/call API is exposed.</summary>
internal sealed class BrowserMcpLease(IMcpClient client) : IAsyncDisposable
{
    internal static async Task<BrowserMcpLease> OpenAsync(IAgentUserMcpTokenProvider tokens, HttpClient http, CancellationToken ct)
    {
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAccessTokenAsync(ct));
        var transport = new SseClientTransport(new SseClientTransportOptions
        {
            Endpoint = McpEndpoint.Current,
            TransportMode = HttpTransportMode.StreamableHttp
        }, http);
        var client = await McpClientFactory.CreateAsync(transport, cancellationToken: ct);
        return new(client);
    }
    internal async Task<string[]> ListAsync(CancellationToken ct)
    {
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        var names = tools.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Length is 0 or > 100 || names.Any(n => n.Length > 160 || !n.StartsWith("mcp_W365ComputerUse_", StringComparison.Ordinal) || n.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new InvalidOperationException("Unexpected MCP discovery.");
        return names;
    }
    public ValueTask DisposeAsync() => client.DisposeAsync();
}
