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
using Microsoft.Extensions.Logging;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserChatEndpointsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckoutFlagIsAcceptedWithDurableConfiguration(bool chat)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:ChatEnabled"] = chat.ToString(), ["Frontend:SessionCheckoutEnabled"] = "true", ["Frontend:ChatStatePath"] = Path.Combine(Path.GetTempPath(), "studio-compose"), ["Frontend:SessionPoolId"] = "e5e5e5e5-0000-4000-8000-00000000e001", ["AgentUser:UserId"] = Guid.NewGuid().ToString() }).Build();
        var services = new ServiceCollection();
        BrowserChat.Add(services, config);
        Assert.Contains(services, s => s.ServiceType == typeof(CloudSessionLifecycle));
    }

    [Fact]
    public async Task FlaggedCheckoutIsOwnerBoundAndRefreshReadsSavedSessionWithoutAnotherStart()
    {
        await using var f = await Fixture.Start(sessions: true);
        var me = await f.Login();
        Assert.True(me.GetProperty("capabilities").GetProperty("sessionCheckout").GetBoolean());
        var id = me.GetProperty("conversationId").GetString()!;
        var key = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Accepted, (await f.Send(id, key, "", "/checkout")).StatusCode);
        JsonElement snapshot = default;
        for (var i = 0; i < 80; i++)
        {
            snapshot = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}/session");
            if (snapshot.GetProperty("session").GetProperty("status").GetString() == "ready") break;
            await Task.Delay(100);
        }
        Assert.Equal("ready", snapshot.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await f.Send(id, key, "", "/checkout")).StatusCode);
        Assert.Equal(1, f.Session.Checkouts);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Send(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "", "/checkout")).StatusCode);
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Send(id, key, "", "/end")).StatusCode);
        Assert.Equal(0, f.Session.Checkins);
        f.Http.DefaultRequestHeaders.Add("X-CSRF-Token", me.GetProperty("csrfToken").GetString());
        var wrong = await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/end", new { sessionId = "stale-session" });
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Contains("session_identity_mismatch", await wrong.Content.ReadAsStringAsync());
        var end = await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/end", new { sessionId = snapshot.GetProperty("session").GetProperty("id").GetString() });
        Assert.Equal(HttpStatusCode.Accepted, end.StatusCode);
        for (var i = 0; i < 80; i++)
        {
            snapshot = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}/session");
            if (snapshot.GetProperty("session").GetProperty("status").GetString() == "ended") break;
            await Task.Delay(100);
        }
        Assert.Equal("ended", snapshot.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal(1, f.Session.Checkins);
    }

    [Fact]
    public async Task CookiePresenterGetsDurableAcceptanceAndSseReplyWithoutCheckout()
    {
        await using var f = await Fixture.Start();
        var me = await f.Login();
        Assert.True(me.GetProperty("chatReady").GetBoolean());
        Assert.Equal("Research Desk Agent", me.GetProperty("agent").GetString());
        Assert.False(me.GetProperty("capabilities").GetProperty("stream").GetBoolean()); // desktop pixels remain unavailable
        var id = me.GetProperty("conversationId").GetString()!;
        using var sse = await f.Http.GetAsync($"/ui/conversations/{id}/events?after=0", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", sse.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await sse.Content.ReadAsStreamAsync());
        var key = Guid.NewGuid().ToString();
        var response = await f.Send(id, key, "hello");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var first = await response.Content.ReadAsStringAsync();
        Assert.Equal(first, await (await f.Send(id, key, "hello")).Content.ReadAsStringAsync());
        using var timeout = new CancellationTokenSource(5000);
        var observed = "";
        while (!observed.Contains("completed", StringComparison.Ordinal)) observed += await reader.ReadLineAsync(timeout.Token);
        Assert.Contains("Fixture streamed reply", observed);
        Assert.Contains("event: state", observed);
        Assert.Equal(1, f.Runner.Calls);
        var snapshot = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}");
        Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("session").ValueKind);
        Assert.Contains("accepted", snapshot.GetProperty("submissions").ToString());
        Assert.Equal(HttpStatusCode.Locked, (await f.Send(id, Guid.NewGuid().ToString(), "", "/checkout")).StatusCode);
    }
    [Theory]
    [InlineData("missing-csrf", 403)]
    [InlineData("wrong-origin", 403)]
    [InlineData("same-site", 403)]
    [InlineData("wrong-owner", 404)]
    [InlineData("mismatched-key", 400)]
    [InlineData("array", 400)]
    public async Task InvalidWritesHaveNoModelOrMcpEffect(string kind, int expected)
    {
        await using var f = await Fixture.Start();
        var me = await f.Login();
        var id = me.GetProperty("conversationId").GetString()!;
        if (kind == "missing-csrf") f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        if (kind == "wrong-origin") { f.Http.DefaultRequestHeaders.Remove("Origin"); f.Http.DefaultRequestHeaders.Add("Origin", "https://evil.invalid"); }
        if (kind == "same-site") f.Http.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-site");
        if (kind == "wrong-owner") id = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/ui/conversations/{id}/turns");
        request.Headers.Add("Idempotency-Key", key);
        request.Content = kind == "array" ? JsonContent.Create(Array.Empty<object>()) : JsonContent.Create(new { text = "hi", clientRequestId = kind == "mismatched-key" ? Guid.NewGuid().ToString() : key });
        using var response = await f.Http.SendAsync(request);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(0, f.Runner.Calls);
    }
    [Fact]
    public async Task PresenterPollingBudgetAllowsThreeSecondFramesSseAndChatButBoundsFloods()
    {
        await using var f = await Fixture.Start();var me = await f.Login();var id=me.GetProperty("conversationId").GetString()!;
        // A minute needs 20 state reads + 20 frames + one SSE + chat/control bursts.
        for(var n=0;n<120;n++) Assert.Equal(HttpStatusCode.OK,(await f.Http.GetAsync($"/ui/conversations/{id}")).StatusCode);
        var limited=await f.Http.GetAsync($"/ui/conversations/{id}");
        Assert.Equal(HttpStatusCode.TooManyRequests,limited.StatusCode);Assert.Contains("presenter_rate_limited",await limited.Content.ReadAsStringAsync());
        Assert.NotEqual(HttpStatusCode.TooManyRequests,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/end",new{sessionId="saved-id"})).StatusCode);
    }
    [Fact]
    public async Task AnonymousReadsAndWritesCannotReachStoreOrRunner()
    {
        await using var f = await Fixture.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/conversations/x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Send("x", Guid.NewGuid().ToString(), "hello")).StatusCode);
        Assert.Equal(0, f.Runner.Calls);
    }
    [Fact]
    public async Task RapidDeltasAreCoalescedBeforeDurableWrites()
    {
        await using var f = await Fixture.Start("chunks");
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        await f.Send(id, Guid.NewGuid().ToString(), "hello");
        JsonElement snapshot = default;
        for (var i = 0; i < 80; i++)
        {
            snapshot = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}");
            if (snapshot.GetProperty("turn").GetProperty("status").GetString() == "completed") break;
            await Task.Delay(50);
        }
        Assert.Equal("completed", snapshot.GetProperty("turn").GetProperty("status").GetString());
        Assert.Equal(new string('x', 100), snapshot.GetProperty("messages")[1].GetProperty("text").GetString());
        Assert.InRange(snapshot.GetProperty("sequence").GetInt64(), 4, 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrSlowRunnerProducesFailedReceiptNotCompleted(bool slow)
    {
        await using var f = await Fixture.Start(slow ? "slow" : "error");
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        await f.Send(id, Guid.NewGuid().ToString(), "hello");
        var result = "";
        for (var i = 0; i < 80; i++)
        {
            result = await f.Http.GetStringAsync($"/ui/conversations/{id}");
            if (result.Contains("\"status\":\"failed\"")) break;
            await Task.Delay(50);
        }
        Assert.Contains("\"status\":\"failed\"", result);
        Assert.DoesNotContain("synthetic-secret", result);
        Assert.DoesNotContain("\"status\":\"completed\"", result);
    }
    internal sealed class FakeRunner(string? kind) : IBrowserTurnRunner
    {
        public int Calls;
        public async Task RunAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (kind == "slow") await Task.Delay(Timeout.Infinite, ct);
            if (kind == "error") throw new InvalidOperationException("synthetic-secret");
            if (kind == "chunks") { for (var i = 0; i < 100; i++) await emit("x", ct); return; }
            await emit("Fixture streamed reply", ct);
        }
    }
    internal sealed class Fixture(WebApplication app, HttpClient http, string path, FakeRunner runner) : IAsyncDisposable
    {
        internal IServiceProvider Services => app.Services;
        internal string StatePath => path;
        public HttpClient Http = http;
        public FakeRunner Runner = runner;
        public CloudSessionTests.SessionFixture Session = new() { Ready = true };
        public static async Task<Fixture> Start(string? kind = null, bool sessions = false, ICloudSessionMcpTransport? frames = null, string presenterOid = "22222222-2222-2222-2222-222222222222", IAriTokenProvider? ari = null, ILoggerProvider? logs = null, string? recordingPath = null, IStudioPoolAuthority? poolAuthority = null, Action<IServiceCollection>? services = null)
        {
            var path = Path.Combine(Path.GetTempPath(), "studio-endpoint-" + Guid.NewGuid());
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            b.WebHost.UseUrls("http://127.0.0.1:0"); b.Logging.ClearProviders();
            if (logs is not null) b.Logging.AddProvider(logs);
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["Screenshare:AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111", ["Frontend:AllowedPresenterOids:0"] = "22222222-2222-2222-2222-222222222222",
                ["Frontend:AgentDisplayName"] = "Research Desk Agent",
                ["Frontend:ChatEnabled"] = "true", ["Frontend:SessionCheckoutEnabled"] = sessions.ToString(), ["Frontend:SessionPoolId"] = "e5e5e5e5-0000-4000-8000-00000000e001", ["Frontend:AgentUserId"] = "33333333-3333-3333-3333-333333333333", ["Frontend:ChatStatePath"] = path, ["Frontend:TurnTimeoutSeconds"] = "1" });
            if (recordingPath is not null) b.Configuration["Frontend:RecordingPath"] = recordingPath;
            b.Services.AddAuthentication("Cookies").AddCookie();
            StudioPerformance.Add(b.Services);
            BrowserChat.Add(b.Services, b.Configuration);
            if (poolAuthority is not null) b.Services.AddSingleton(poolAuthority);
            if (frames is not null) b.Services.AddSingleton(frames);
            if (ari is not null) b.Services.AddSingleton(ari);
            var session = new CloudSessionTests.SessionFixture { Ready = true };
            b.Services.AddSingleton<ICloudSessionGateway>(p => { session.Journal = p.GetRequiredService<CloudSessionJournal>(); return session; });
            var runner = new FakeRunner(kind); b.Services.AddSingleton<IBrowserTurnRunner>(runner);
            services?.Invoke(b.Services);
            var app = b.Build(); StudioHeaders.Use(app); StudioPerformance.UseTiming(app); app.UseResponseCompression(); app.UseAuthentication();
            app.MapGet("/test/login", async (HttpContext ctx) => { await ctx.SignInAsync("Cookies", new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("tid", "11111111-1111-1111-1111-111111111111"), new Claim("oid", ctx.Request.Query["oid"].FirstOrDefault() ?? presenterOid) }, "Cookies"))); return Results.Ok(); });
            FrontendEndpoints.Map(app); await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return new(app, new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = address }, path, runner) { Session = session };
        }
        public async Task<JsonElement> Login()
        {
            await Http.GetAsync("/test/login"); var me = await Http.GetFromJsonAsync<JsonElement>("/ui/me");
            Http.DefaultRequestHeaders.Add("X-CSRF-Token", me.GetProperty("csrfToken").GetString());
            Http.DefaultRequestHeaders.Add("Origin", Http.BaseAddress!.GetLeftPart(UriPartial.Authority)); return me;
        }
        public Task<HttpResponseMessage> Send(string id, string key, string text, string suffix = "/turns")
        {
            var r = new HttpRequestMessage(HttpMethod.Post, $"/ui/conversations/{id}" + suffix) { Content = JsonContent.Create(new { text, clientRequestId = key }) };
            r.Headers.Add("Idempotency-Key", key); return Http.SendAsync(r);
        }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose(); await app.DisposeAsync();
            // A turn that finishes while the host stops can still write a state file; retry the cleanup briefly.
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(path, true); return; }
                catch (IOException) when (attempt < 10) { await Task.Delay(100); }
            }
        }
    }
}
