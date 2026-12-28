using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class AgentUserTokenLiveTests
{
    // Opt-in only: uses an existing blueprint credential from the caller's process environment.
    // No token or secret is written to a file, test output, or browser.
    [Fact]
    public async Task MmsAgentUserTokenCanListW365McpToolsWithoutATeamsTurn()
    {
        if (Environment.GetEnvironmentVariable("MMS_LIVE_AGENT_TOKEN_TEST") != "1") return;
        var secret = Environment.GetEnvironmentVariable("MMS_LIVE_BLUEPRINT_SECRET");
        Assert.False(string.IsNullOrWhiteSpace(secret));
        const string tenant = "9c0e1f2a-3b4d-4e5f-8a6b-7c8d9e0f1a2b";
        const string user = "c3c3c3c3-0000-4000-8000-00000000c001";
        const string audience = "da81128c-e5b5-4f9e-8d89-50d906f107c5";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TokenValidation:TenantId"] = tenant,
            ["Connections:ServiceConnection:Settings:ClientId"] = "b1b1b1b1-0000-4000-8000-00000000b001",
            ["Connections:ServiceConnection:Settings:AuthType"] = "ClientSecret",
            ["Connections:ServiceConnection:Settings:ClientSecret"] = secret,
            ["Frontend:AgentIdentityId"] = "a9a9a9a9-0000-4000-8000-00000000a001",
            ["Frontend:AgentUserId"] = user,
            ["Frontend:McpAudience"] = audience
        }).Build();
        using var provider = new AgentUserMcpTokenProvider(config);
        var token = await provider.GetAccessTokenAsync();
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Equal("user", jwt.Claims.First(c => c.Type == "idtyp").Value);
        Assert.Equal(tenant, jwt.Claims.First(c => c.Type == "tid").Value);
        Assert.Equal(user, jwt.Claims.First(c => c.Type == "oid").Value);
        Assert.Contains(audience, jwt.Audiences);
        Assert.Contains("Tools.ListInvoke.All", jwt.Claims.First(c => c.Type == "scp").Value);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "https://agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}",
            Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        var tools = await response.Content.ReadAsStringAsync();
        Assert.Contains("mcp_W365ComputerUse_StartSession", tools);
        Assert.Contains("mcp_W365ComputerUse_EndSession", tools);

        // Exercise the same pinned MCP SDK transport used by the browser BFF, not just
        // the raw protocol probe above. This must not invoke any listed tool.
        using var sdkHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(25) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var discovered = await BrowserMcpDiscovery.ListAsync(provider, sdkHttp, deadline.Token);
        Assert.Contains("mcp_W365ComputerUse_StartSession", discovered);
        Assert.Contains("mcp_W365ComputerUse_EndSession", discovered);
    }
}
