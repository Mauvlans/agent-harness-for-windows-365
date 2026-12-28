using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;
public sealed class FrontendSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogoutClearsRealCookieAndUsesOnlyConfiguredEntraLogout(bool entra)
    {
        await using var f = await Fixture.Start(entra);
        var csrf = await f.Login();
        using var response = await f.Post("/ui/logout", csrf);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(entra ? "https://identity.invalid/end-session" : "/signed-out", response.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/me")).StatusCode);
    }
    [Fact]
    public async Task SwitchAccountClearsCookieAndChallengesWithAccountPicker()
    {
        await using var f = await Fixture.Start(); var csrf = await f.Login();
        using var response = await f.Post("/ui/switch-account", csrf);
        Assert.Equal("https://identity.invalid/authorize?prompt=select_account", response.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/me")).StatusCode);
    }
    [Theory]
    [InlineData("/ui/logout", false, true)]
    [InlineData("/ui/logout", true, false)]
    [InlineData("/ui/switch-account", false, true)]
    [InlineData("/ui/switch-account", true, false)]
    public async Task MissingCsrfOrWrongOriginCannotClearCookie(string path, bool token, bool origin)
    {
        await using var f = await Fixture.Start(); var csrf = await f.Login();
        using var response = await f.Post(path, token ? csrf : "", origin);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Http.GetAsync("/ui/me")).StatusCode);
    }
    [Theory]
    [InlineData(false, "/ui/logout")]
    [InlineData(false, "/ui/switch-account")]
    [InlineData(true, "/ui/logout")]
    [InlineData(true, "/ui/switch-account")]
    public async Task DeniedAccountCanLeaveButCannotAccessPresenterData(bool chat, string action)
    {
        await using var f = await Fixture.Start(denied: true, chat: chat);
        await f.Http.GetAsync("/ui/test/login");
        using var response = await f.Http.GetAsync("/ui/me");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        var me = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(me.GetProperty("authenticated").GetBoolean());
        Assert.False(me.GetProperty("authorized").GetBoolean());
        Assert.Equal("denied@example.invalid", me.GetProperty("displayName").GetString());
        Assert.False(me.TryGetProperty("conversationId", out _));
        Assert.False(me.GetProperty("capabilities").GetProperty("chat").GetBoolean());
        var csrf = me.GetProperty("csrfToken").GetString()!;
        Assert.False(string.IsNullOrEmpty(csrf));
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Post(action, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Post(action, csrf, false)).StatusCode);
        if (chat)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Http.GetAsync("/ui/conversations/any")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Post("/ui/conversations", csrf)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Http.GetAsync("/ui/mcp/tools")).StatusCode);
        using var leave = await f.Post(action, csrf);
        Assert.Equal(HttpStatusCode.Redirect, leave.StatusCode);
        Assert.Equal(action == "/ui/logout" ? "/signed-out" : "https://identity.invalid/authorize?prompt=select_account", leave.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/me")).StatusCode);
    }
    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/studio.js")]
    public async Task SignedOutBrowserIsSentToMicrosoftSignInBeforeAnyPageOrScript(string path)
    {
        await using var f = await Fixture.Start();
        using var response = await f.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("https://identity.invalid/authorize", response.Headers.Location!.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task SignedInBrowserGetsTheWorkspaceAndApisStillAnswerForThemselves()
    {
        await using var f = await Fixture.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/me")).StatusCode); // API: 401, not a redirect
        Assert.Equal(HttpStatusCode.OK, (await f.Http.GetAsync("/signed-out")).StatusCode);       // sign-out lands somewhere
        var failed = await f.Http.GetAsync(PageSignInGate.SignInFailedPath);                       // failed sign-in stops, no auto-retry
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        Assert.Contains("Sign-in didn't finish", await failed.Content.ReadAsStringAsync());
        await f.Login();
        var page = await f.Http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("workspace shell", await page.Content.ReadAsStringAsync());
    }

    private sealed class Fixture(WebApplication app, HttpClient http, string path) : IAsyncDisposable
    {
        public HttpClient Http = http;
        public static async Task<Fixture> Start(bool entra = false, bool denied = false, bool chat = false)
        {
            var path = Path.Combine(Path.GetTempPath(), "studio-account-" + Guid.NewGuid());
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); b.WebHost.UseUrls("http://127.0.0.1:0"); b.Logging.ClearProviders();
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Screenshare:AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111", ["Frontend:AllowedPresenterOids:0"] = "22222222-2222-2222-2222-222222222222", ["Frontend:EntraLogoutEnabled"] = entra.ToString() });
            b.Services.AddAuthentication("Cookies").AddCookie().AddScheme<AuthenticationSchemeOptions, OidcFixture>("OpenIdConnect", _ => { });
            FrontendSessions.Add(b.Services);
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:ChatEnabled"] = chat.ToString(), ["Frontend:ChatStatePath"] = path });
            BrowserChat.Add(b.Services, b.Configuration);
            b.Services.AddSingleton<IBrowserTurnRunner>(new BrowserChatEndpointsTests.FakeRunner(null));
            var app = b.Build(); app.UseAuthentication();
            app.MapGet("/ui/test/login", async (HttpContext ctx) => { await ctx.SignInAsync("Cookies", new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("tid", "11111111-1111-1111-1111-111111111111"), new Claim("oid", denied ? "33333333-3333-3333-3333-333333333333" : "22222222-2222-2222-2222-222222222222"), new Claim("preferred_username", "denied@example.invalid") }, "Cookies"))); return Results.Ok(); });
            PageSignInGate.Use(app); app.MapGet("/", () => Results.Content("workspace shell", "text/html")); app.MapGet("/studio.js", () => "js");
            FrontendEndpoints.Map(app); await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return new(app, new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = address }, path);
        }
        public async Task<string> Login() { await Http.GetAsync("/ui/test/login"); return (await Http.GetFromJsonAsync<JsonElement>("/ui/me")).GetProperty("csrfToken").GetString()!; }
        public Task<HttpResponseMessage> Post(string path, string csrf, bool validOrigin = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = csrf }) };
            request.Headers.Add("Origin", validOrigin ? Http.BaseAddress!.GetLeftPart(UriPartial.Authority) : "https://evil.invalid"); return Http.SendAsync(request);
        }
        public async ValueTask DisposeAsync() { Http.Dispose(); await app.DisposeAsync(); if (Directory.Exists(path)) Directory.Delete(path, true); }
    }
    private sealed class OidcFixture(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder), IAuthenticationSignOutHandler
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        { Assert.Equal("/", properties.RedirectUri); Response.Redirect("https://identity.invalid/authorize?prompt=" + (properties.Items.TryGetValue("prompt", out var p) ? p : "")); return Task.CompletedTask; }
        public Task SignOutAsync(AuthenticationProperties? properties) { Assert.Equal("/signed-out", properties?.RedirectUri); Response.Redirect("https://identity.invalid/end-session"); return Task.CompletedTask; }
    }
}
