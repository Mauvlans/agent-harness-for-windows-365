using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class CloudSessionFrameTests
{
    // Explicit offline protocol fixture, based on the pinned sample's CaptureScreenshotAsync.
    // Desktop tools cannot be captured live without an allocated session.
    internal const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5h8AAAAASUVORK5CYII=";
    [Fact]
    public async Task ProductionTransportUsesSessionScopedDiscoveryThenOnlyTheSavedIdScreenshot()
    {
        var rpc = new ScreenshotRpc();
        var services = new ServiceCollection();
        services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
        services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
        using var provider = services.BuildServiceProvider();
        var transport = new CloudSessionMcpTransport(provider);
        var result = await transport.CallAsync("take_screenshot", new Dictionary<string, object?> { ["sessionId"] = "saved-id" }, default);
        Assert.Equal(Png, result.GetProperty("content")[0].GetProperty("data").GetString());
        Assert.Equal(1, rpc.Screenshots);
        Assert.Equal(0, rpc.Starts);
    }
    [Fact]
    public async Task DesktopCatalogToolRequiresADispatchPermit()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
        services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => new ScreenshotRpc());
        using var provider = services.BuildServiceProvider();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new CloudSessionMcpTransport(provider).CallAsync("browser_navigate", new Dictionary<string, object?> { ["sessionId"] = "saved-id", ["url"] = "https://learn.microsoft.com" }, default));
        Assert.Equal("desktop_dispatch_required", ex.Message);
    }
    [Fact]
    public async Task PresenterFrameUsesSavedSessionWhileAllocationOffAndRejectsStaleId()
    {
        var capture = new Frames();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: capture);
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live" });
        var snapshot = await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<JsonElement>(f.Http, $"/ui/conversations/{id}");
        Assert.True(snapshot.GetProperty("viewerReady").GetBoolean());
        Assert.True(snapshot.GetProperty("session").GetProperty("canWatch").GetBoolean());
        Assert.Equal("native", snapshot.GetProperty("session").GetProperty("viewerKind").GetString());
        var path = $"/ui/conversations/{id}/frame";
        var stale = await f.Http.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { sessionId = "other" }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("session_identity_mismatch", await stale.Content.ReadAsStringAsync());
        Assert.Equal(0, capture.Calls);
        var response = await f.Http.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { sessionId = "saved-id" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Convert.FromBase64String(Png), await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.True(response.Headers.Contains("X-Frame-Captured-At"));
        Assert.Equal(1, capture.Calls);
        var burst = await f.Http.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { sessionId = "saved-id" }));
        Assert.Equal(HttpStatusCode.OK, burst.StatusCode); // Reconnect burst must fit the presenter budget.
        for(var n=0;n<28;n++) Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsync(path,System.Net.Http.Json.JsonContent.Create(new{sessionId="saved-id"}))).StatusCode);
        var limited = await f.Http.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { sessionId = "saved-id" }));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(30, capture.Calls);
        Assert.Equal(0, f.Session.Checkouts);
    }
    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("csrf", 403)]
    [InlineData("origin", 403)]
    [InlineData("owner", 404)]
    [InlineData("ending", 409)]
    [InlineData("agent", 409)]
    public async Task FrameRefusalsNeverInvokeAnUpstreamTool(string kind, int expected)
    {
        var capture = new Frames();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: capture);
        var id = "unknown";
        if(kind != "anonymous")
        {
            var me = await f.Login(); id = me.GetProperty("conversationId").GetString()!;
            var journal = f.Services.GetRequiredService<CloudSessionJournal>();
            var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", kind == "agent" ? "old-agent" : "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
            journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live", EndRequested = kind == "ending" });
        }
        if(kind == "csrf") f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        if(kind == "origin") { f.Http.DefaultRequestHeaders.Remove("Origin"); f.Http.DefaultRequestHeaders.Add("Origin", "https://evil.invalid"); }
        if(kind == "owner") id = "other-conversation";
        var response = await f.Http.PostAsync($"/ui/conversations/{id}/frame", System.Net.Http.Json.JsonContent.Create(new {sessionId = "saved-id"}));
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(0, capture.Calls);
    }
    [Fact]
    public async Task SignedInNonPresenterCannotReadPixels()
    {
        var capture = new Frames();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: capture, presenterOid:"44444444-4444-4444-4444-444444444444");
        await f.Http.GetAsync("/test/login");
        var response = await f.Http.PostAsync("/ui/conversations/any/frame", System.Net.Http.Json.JsonContent.Create(new {sessionId="saved-id"}));
        Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
        Assert.Contains("presenter_denied",await response.Content.ReadAsStringAsync());
        Assert.Equal(0,capture.Calls);
    }
    [Fact]
    public async Task EndDuringCaptureDiscardsTheLateImageWithoutBlockingEnd()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new Frames { BeforeReturn = async () => { reached.SetResult(); await resume.Task; } };
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: capture);
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live" });
        var pending = f.Http.PostAsync($"/ui/conversations/{id}/frame", System.Net.Http.Json.JsonContent.Create(new {sessionId="saved-id"}));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { journal.RequestEnd(row.Owner, id, "saved-id"); }
        finally { resume.SetResult(); }
        var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("session_not_viewable", await response.Content.ReadAsStringAsync());
        Assert.NotEqual("image/png", response.Content.Headers.ContentType?.MediaType);
    }
    [Theory]
    [InlineData("{\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"synthetic-secret\"}]}")]
    [InlineData("{\"content\":[{\"type\":\"image\",\"mimeType\":\"image/svg+xml\",\"data\":\"synthetic-secret\"}]}")]
    [InlineData("{\"content\":[{\"type\":\"image\",\"mimeType\":\"image/png\",\"data\":\"bm90IGEgcG5n\"}]}")]
    public void InvalidImagesReturnOnlyASanitizedFailure(string body)
    {
        var error = Assert.Throws<BrowserPolicyException>(() => CloudSessionFrames.Parse(JsonSerializer.Deserialize<JsonElement>(body)));
        Assert.Equal("frame_unavailable", error.Message); Assert.Equal(502, error.Status);
    }
    [Fact]
    public async Task UpstreamFrameExceptionReturnsRedactedFrameUnavailableNot500()
    {
        var capture = new Frames { BeforeReturn = () => throw new CloudSessionOutcomeException(new CloudResponseDiagnostic([], [], [], null, null, null)) };
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: capture);
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live" });
        var response = await f.Http.PostAsync($"/ui/conversations/{id}/frame", System.Net.Http.Json.JsonContent.Create(new { sessionId = "saved-id" }));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("frame_unavailable", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.Equal("Live", journal.Read(row.Owner, id)!.State);
        Assert.False(journal.Read(row.Owner, id)!.DesktopUncertain);
    }
    private sealed class Frames : ICloudSessionMcpTransport
    {
        internal int Calls;
        internal Func<Task>? BeforeReturn;
        public async Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null)
        {
            Assert.Equal("take_screenshot", name); Assert.Equal("saved-id", args["sessionId"]); Calls++;
            if(BeforeReturn is not null) await BeforeReturn();
            return JsonSerializer.SerializeToElement(new { content = new[] { new { type = "image", mimeType = "image/png", data = Png } } });
        }
    }
    private sealed class Tokens : IAgentUserMcpTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult("offline-token");
    }
    private sealed class ScreenshotRpc : HttpMessageHandler
    {
        internal int Screenshots, Starts;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (!root.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            switch (root.GetProperty("method").GetString())
            {
                case "initialize": result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "offline", version = "1" } }; break;
                case "tools/list":
                    Assert.Equal("saved-id", root.GetProperty("params").GetProperty("_meta").GetProperty("sessionId").GetString());
                    result = new { tools = new[] { new { name = "take_screenshot", inputSchema = new { type = "object" } } } }; break;
                default:
                    Assert.Equal("tools/call", root.GetProperty("method").GetString());
                    var args = root.GetProperty("params");
                    if (args.GetProperty("name").GetString() == "mcp_W365ComputerUse_StartSession") Starts++;
                    Assert.Equal("take_screenshot", args.GetProperty("name").GetString());
                    Assert.Single(args.GetProperty("arguments").EnumerateObject());
                    Assert.Equal("saved-id", args.GetProperty("arguments").GetProperty("sessionId").GetString());
                    Screenshots++;
                    result = new { content = new[] { new { type = "image", mimeType = "image/png", data = Png } } }; break;
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), result }), Encoding.UTF8, "application/json") };
        }
    }
}
