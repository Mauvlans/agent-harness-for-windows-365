using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserMcpDiscoveryTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Presenter = "22222222-2222-2222-2222-222222222222";
    private const string SyntheticToken = "unit-test-agent-user-not-a-real-credential";

    [Fact]
    public async Task IdentityUsesConfiguredAgentDisplayNameWithoutGrantingChat()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.Browser.GetAsync("/test/login/allowed");
        var me = await fixture.Browser.GetFromJsonAsync<JsonElement>("/ui/me");
        Assert.Equal("Fixture research agent", me.GetProperty("agent").GetString());
        Assert.False(me.GetProperty("capabilities").GetProperty("chat").GetBoolean());
    }

    [Fact]
    public async Task PresenterCookieListsRealSdkMcpToolsServerSideWithoutInvokingAnyTool()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.Browser.GetAsync("/test/login/allowed");
        using var response = await fixture.Browser.GetAsync("/ui/mcp/tools");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("discoveryReady").GetBoolean());
        Assert.False(json.GetProperty("capabilities").GetProperty("chat").GetBoolean());
        Assert.False(json.GetProperty("capabilities").GetProperty("stream").GetBoolean());
        Assert.Equal(new[] { "mcp_W365ComputerUse_EndSession", "mcp_W365ComputerUse_StartSession" },
            json.GetProperty("tools").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.DoesNotContain(SyntheticToken, json.ToString());
        Assert.Equal(1, fixture.Tokens.Calls);
        Assert.Contains("initialize", fixture.Methods);
        Assert.Contains("tools/list", fixture.Methods);
        Assert.DoesNotContain("tools/call", fixture.Methods);
        Assert.All(fixture.Authorizations, value => Assert.Equal("Bearer " + SyntheticToken, value));
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("denied", 403)]
    [InlineData("wrong-tenant", 403)]
    public async Task DeniedPresenterDoesNotAcquireAnAgentTokenOrContactMcp(string? login, int status)
    {
        await using var fixture = await Fixture.StartAsync();
        if (login is not null) await fixture.Browser.GetAsync("/test/login/" + login);
        fixture.Browser.DefaultRequestHeaders.Authorization = new("Bearer", SyntheticToken);
        using var response = await fixture.Browser.GetAsync("/ui/mcp/tools");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(0, fixture.Tokens.Calls);
        Assert.Empty(fixture.Methods);
    }

    [Theory]
    [InlineData("https://other.invalid", null)]
    [InlineData(null, "cross-site")]
    [InlineData(null, "same-site")]
    public async Task CrossOriginRequestCannotTriggerDiscoveryEvenWithAnAllowedCookie(string? origin, string? fetchSite)
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.Browser.GetAsync("/test/login/allowed");
        if (origin is not null) fixture.Browser.DefaultRequestHeaders.Add("Origin", origin);
        if (fetchSite is not null) fixture.Browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", fetchSite);
        using var response = await fixture.Browser.GetAsync("/ui/mcp/tools");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, fixture.Tokens.Calls);
        Assert.Empty(fixture.Methods);
    }

    [Theory]
    [InlineData("mcp-denied")]
    [InlineData("token-failure")]
    [InlineData("empty-tools")]
    public async Task UpstreamFailureReturnsSanitizedUnavailableNotAChatReply(string failure)
    {
        await using var fixture = await Fixture.StartAsync(failure);
        await fixture.Browser.GetAsync("/test/login/allowed");
        using var response = await fixture.Browser.GetAsync("/ui/mcp/tools");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("MCP discovery is unavailable.", body);
        Assert.DoesNotContain(SyntheticToken, body);
        Assert.DoesNotContain("discoveryReady", body);
        Assert.DoesNotContain("tools/call", fixture.Methods);
    }

    private sealed class Tokens(string? failure) : IAgentUserMcpTokenProvider
    {
        public int Calls;
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (failure == "token-failure") throw new InvalidOperationException(SyntheticToken);
            return Task.FromResult(SyntheticToken);
        }
    }

    private sealed class RedirectToLoopback(Uri origin) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://agent365.svc.cloud.microsoft/agents/servers/mcp_W365ComputerUse", request.RequestUri?.AbsoluteUri);
            request.RequestUri = new Uri(origin, "/mcp");
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Fixture(WebApplication app, WebApplication mcp, HttpClient browser, Tokens tokens,
        List<string> methods, List<string> authorizations) : IAsyncDisposable
    {
        public HttpClient Browser { get; } = browser;
        public Tokens Tokens { get; } = tokens;
        public List<string> Methods { get; } = methods;
        public List<string> Authorizations { get; } = authorizations;

        public static async Task<Fixture> StartAsync(string? failure = null)
        {
            var methods = new List<string>();
            var authorizations = new List<string>();
            var mcpBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            mcpBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            var mcp = mcpBuilder.Build();
            mcp.MapPost("/mcp", async (HttpContext context) =>
            {
                using var request = await JsonDocument.ParseAsync(context.Request.Body);
                var root = request.RootElement;
                var method = root.GetProperty("method").GetString()!;
                methods.Add(method);
                authorizations.Add(context.Request.Headers.Authorization.ToString());
                if (failure == "mcp-denied") return Results.Text(SyntheticToken, statusCode: 403);
                if (!root.TryGetProperty("id", out var id)) return Results.Accepted();
                object result = method switch
                {
                    "initialize" => new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "loopback-test-only", version = "1" } },
                    "tools/list" when failure == "empty-tools" => new { tools = Array.Empty<object>() },
                    "tools/list" => new { tools = new[] {
                        new { name = "mcp_W365ComputerUse_StartSession", inputSchema = new { type = "object" } },
                        new { name = "mcp_W365ComputerUse_EndSession", inputSchema = new { type = "object" } } } },
                    _ => throw new InvalidOperationException("Unexpected MCP method: " + method)
                };
                return Results.Json(new { jsonrpc = "2.0", id = id.Clone(), result });
            });
            await mcp.StartAsync();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["Screenshare:AzureAd:TenantId"] = Tenant,
                ["Frontend:AgentDisplayName"] = "Fixture research agent",
                ["Frontend:AllowedPresenterOids:0"] = Presenter });
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
            var tokens = new Tokens(failure);
            builder.Services.AddSingleton<IAgentUserMcpTokenProvider>(tokens);
            builder.Services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => new RedirectToLoopback(Address(mcp)));
            var app = builder.Build();
            app.UseAuthentication();
            app.MapGet("/test/login/{kind}", async (HttpContext context, string kind) => {
                var oid = kind == "allowed" ? Presenter : "33333333-3333-3333-3333-333333333333";
                var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("tid", kind == "wrong-tenant" ? "44444444-4444-4444-4444-444444444444" : Tenant), new Claim("oid", kind == "wrong-tenant" ? Presenter : oid) }, "Cookies"));
                await context.SignInAsync("Cookies", principal);
                return Results.Ok();
            });
            FrontendEndpoints.Map(app);
            await app.StartAsync();
            return new Fixture(app, mcp, new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = Address(app) }, tokens, methods, authorizations);
        }

        private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        public async ValueTask DisposeAsync()
        {
            Browser.Dispose();
            await app.DisposeAsync();
            await mcp.DisposeAsync();
        }
    }
}
