namespace AgentHarness.Frontend;

/// <summary>Read-only MCP discovery; never invokes a tool or constructs a synthetic Bot turn.</summary>
internal static class BrowserMcpDiscovery
{
    internal const string ServerName = "mcp_W365ComputerUse";

    internal static async Task<string[]> ListAsync(IAgentUserMcpTokenProvider tokens,
        HttpClient http, CancellationToken cancellationToken)
    {
        await using var lease = await BrowserMcpLease.OpenAsync(tokens, http, cancellationToken);
        return await lease.ListAsync(cancellationToken);
    }
}
