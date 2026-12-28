using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class McpEndpointTests
{
    private const string Tenant = "9c0e1f2a-3b4d-4e5f-8a6b-7c8d9e0f1a2b";
    private static IConfiguration Config(string? endpoint) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TokenValidation:TenantId"] = Tenant,
        ["Frontend:McpEndpoint"] = endpoint
    }).Build();

    [Fact]
    public void DefaultsToLegacyGatewayPathSoExistingInstallsAreUnchanged()
    {
        Assert.Equal("https://agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse", McpEndpoint.Resolve(Config(null)).AbsoluteUri);
    }

    [Fact]
    public void TenantKeywordExpandsToDocumentedTenantScopedPath()
    {
        Assert.Equal($"https://agent365.svc.cloud.microsoft/agents/tenants/{Tenant}/servers/mcp_W365ComputerUse",
            McpEndpoint.Resolve(Config("tenant")).AbsoluteUri);
    }

    [Fact]
    public void AcceptsExplicitTenantScopedPathForThisTenant()
    {
        var url = $"https://agent365.svc.cloud.microsoft/agents/tenants/{Tenant}/servers/mcp_W365ComputerUse";
        Assert.Equal(url, McpEndpoint.Resolve(Config(url)).AbsoluteUri);
    }

    [Theory]
    [InlineData("http://agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse")]
    [InlineData("https://evil.example/agents/servers/mcp_W365ComputerUse")]
    [InlineData("https://agent365.svc.cloud.microsoft/agents/servers/mcp_MailTools")]
    [InlineData("https://agent365.svc.cloud.microsoft/agents/tenants/11111111-1111-4111-8111-111111111111/servers/mcp_W365ComputerUse")]
    [InlineData("https://agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse?x=1")]
    [InlineData("https://user@agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse")]
    public void RejectsForeignHostsServersTenantsAndDecoratedUrls(string endpoint)
    {
        Assert.Throws<InvalidOperationException>(() => McpEndpoint.Resolve(Config(endpoint)));
    }
}
