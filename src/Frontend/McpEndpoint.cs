namespace AgentHarness.Frontend;

/// <summary>
/// Single source for the W365 Computer-Use MCP gateway URL. Upstream docs (2026-11) document the
/// tenant-scoped form <c>/agents/tenants/{tenantId}/servers/mcp_W365ComputerUse</c>, which
/// <c>a365 develop add-mcp-servers</c> records. Unset keeps the legacy path so existing installs
/// do not change behavior; <c>Frontend:McpEndpoint=tenant</c> opts in to the tenant-scoped path.
/// </summary>
internal static class McpEndpoint
{
    internal const string Host = "agent365.svc.cloud.microsoft";
    internal const string Server = "mcp_W365ComputerUse";
    internal static readonly Uri Legacy = new($"https://{Host}/agents/servers/{Server}");

    /// <summary>Resolved once at host start (Program/readiness). Tests and defaults use Legacy.</summary>
    internal static Uri Current { get; private set; } = Legacy;

    internal static void Configure(IConfiguration config) => Current = Resolve(config);

    internal static Uri Resolve(IConfiguration config)
    {
        var value = config["Frontend:McpEndpoint"];
        if (string.IsNullOrWhiteSpace(value)) return Legacy;
        var tenant = config["TokenValidation:TenantId"];
        if (tenant is null || !Guid.TryParseExact(tenant, "D", out var tid) || tid == Guid.Empty)
            throw new InvalidOperationException("Frontend:McpEndpoint requires TokenValidation:TenantId.");
        var tenantScoped = new Uri($"https://{Host}/agents/tenants/{tenant}/servers/{Server}");
        if (value.Equals("tenant", StringComparison.OrdinalIgnoreCase)) return tenantScoped;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != Host ||
            !uri.IsDefaultPort || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new InvalidOperationException("Frontend:McpEndpoint must be the Agent 365 gateway over HTTPS.");
        if (uri.AbsolutePath == Legacy.AbsolutePath) return Legacy;
        if (uri.AbsolutePath == tenantScoped.AbsolutePath) return tenantScoped;
        throw new InvalidOperationException("Frontend:McpEndpoint must name mcp_W365ComputerUse for this tenant.");
    }
}
