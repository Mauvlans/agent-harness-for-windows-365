using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;
// Offline production-SDK transport fixture: not a captured live desktop catalog.
public sealed class CloudDesktopTransportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSdkUsesSavedSessionMetadataAndTakeoverDuringDiscoveryPreventsDispatch(bool takeover)
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-sdk-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var rpc = new Rpc { BeforeDiscovery = () => { if (takeover) journal.SetControl("owner", "conversation", "saved-id", true); } };
            var services = new ServiceCollection();
            services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var transport = new CloudSessionMcpTransport(provider);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var desktop = new CloudDesktop(journal, transport, config);
            var args = JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" });
            if (takeover)
            {
                await Assert.ThrowsAsync<BrowserPolicyException>(() => desktop.InvokeAsync(row, "browser_navigate", args, default));
                Assert.Equal(0, rpc.Calls);
                Assert.False(journal.Read("owner", "conversation")!.DesktopUncertain);
            }
            else
            {
                var catalog = await desktop.CatalogAsync(row, default);
                Assert.Single(catalog); Assert.Equal("browser_navigate", catalog[0].Name);
                var result = await desktop.InvokeAsync(row, "browser_navigate", args, default);
                Assert.Equal("Navigation completed.", result.Text);
                Assert.Equal(1, rpc.Calls);
                Assert.True(journal.DesktopIdle(row.Key));
            }
            Assert.Equal(0, rpc.Starts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSdkNavigationThenScreenshotCompletesAndFeedsRealImageShape(bool optionalArgument)
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-sdk-image-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var rpc = new Rpc { IncludeScreenshot = true };
            var services = new ServiceCollection();
            services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var desktop = new CloudDesktop(journal, new CloudSessionMcpTransport(provider), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build());
            await desktop.InvokeAsync(row, "browser_navigate", JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" }), default);
            var image = await desktop.InvokeAsync(row, "take_screenshot", JsonSerializer.SerializeToElement(optionalArgument ? new Dictionary<string, object?> { ["fixtureOption"] = true } : new Dictionary<string, object?>()), default);
            Assert.Equal(CloudSessionFrameTests.Png, image.Image);
            Assert.Equal(2, rpc.Calls);
            Assert.True(journal.DesktopIdle(row.Key));
            Assert.Equal(0, rpc.Starts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task AgentPreemptsRecordingCaptureAndNextCaptureStillWorks()
    {
        var path = Path.Combine(Path.GetTempPath(), "recording-preempt-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rpc = new Rpc { IncludeScreenshot = true, CancelScreenshot = true, BeforeScreenshot = () => { reached.TrySetResult(); return Task.CompletedTask; } };
            var services = new ServiceCollection();
            services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var transport = new CloudSessionMcpTransport(provider);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var frames = new CloudSessionFrames(journal, transport, config);
            var capture = frames.ReadRecordingAsync("owner", "conversation", "saved-id", default);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = new CloudDesktop(journal, transport, config).InvokeAsync(row, "browser_navigate", JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" }), default);
            Assert.Equal("Navigation completed.", (await pending.WaitAsync(TimeSpan.FromSeconds(2))).Text);
            Assert.Equal("frame_unavailable", (await Assert.ThrowsAsync<BrowserPolicyException>(() => capture)).Message);
            Assert.True(rpc.ScreenshotCancelled);
            rpc.CancelScreenshot = false;
            Assert.Equal(Convert.FromBase64String(CloudSessionFrameTests.Png), await frames.ReadRecordingAsync("owner", "conversation", "saved-id", default));
            Assert.True(journal.DesktopIdle(row.Key)); Assert.Equal(0, rpc.Starts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task ViewerReturnsRetryableBusyWithoutOpeningAClientDuringDesktopDispatch()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-sdk-busy-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rpc = new Rpc { IncludeScreenshot = true, BeforeNavigation = async () => { reached.SetResult(); await release.Task; } };
            var services = new ServiceCollection();
            services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var transport = new CloudSessionMcpTransport(provider);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var pending = new CloudDesktop(journal, transport, config).InvokeAsync(row, "browser_navigate", JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" }), default);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                using var deadline = new CancellationTokenSource(200);
                var ex = await Assert.ThrowsAsync<BrowserPolicyException>(() => transport.CallAsync("take_screenshot", new Dictionary<string, object?> { ["sessionId"] = "saved-id" }, deadline.Token));
                Assert.Equal(429, ex.Status);
                Assert.Equal("frame_rate_limited", ex.Message);
                Assert.Equal(1, rpc.Initializations);
            }
            finally { release.SetResult(); }
            await pending;
            var frame = await transport.CallAsync("take_screenshot", new Dictionary<string, object?> { ["sessionId"] = "saved-id" }, default);
            Assert.Equal(CloudSessionFrameTests.Png, frame.GetProperty("content")[0].GetProperty("data").GetString());
            Assert.Equal(0, rpc.Starts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task RediscoveryMismatchIsDiagnosedLocallyBeforeScreenshotDispatch()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-sdk-catalog-error-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var rpc = new Rpc();
            var services = new ServiceCollection();
            services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var transport = new CloudSessionMcpTransport(provider);
            var ex = await Assert.ThrowsAsync<BrowserPolicyException>(() => transport.CallAsync("take_screenshot", new Dictionary<string, object?> { ["sessionId"] = "saved-id" }, default, new CloudDesktopDispatch(journal, row, false, null, default, observationOnly: true)));
            var diagnostic = BrowserToolFailure.From("take_screenshot", ex);
            Assert.Equal(ToolErrorCategory.Discovery, diagnostic.Category);
            Assert.Equal(503, diagnostic.Code);
            Assert.Equal(0, rpc.Calls);
            Assert.True(journal.DesktopIdle(row.Key));
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task FailedTransportLogsRedactedExceptionShapeAndReleasesClientGate()
    {
        var path = Path.Combine(Path.GetTempPath(), "recording-transport-failure-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var rpc = new Rpc { IncludeScreenshot = true, BeforeNavigation = () => throw new IOException("opaqueCredential") };
            var logger = new BrowserFailureTests.SafeLogger<CloudSessionMcpTransport>();
            var services = new ServiceCollection(); services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            services.AddSingleton<Microsoft.Extensions.Logging.ILogger<CloudSessionMcpTransport>>(logger);
            using var provider = services.BuildServiceProvider();
            var desktop = new CloudDesktop(journal, new CloudSessionMcpTransport(provider), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build());
            await Assert.ThrowsAsync<CloudSessionOutcomeException>(() => desktop.InvokeAsync(row, "browser_navigate", JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" }), default));
            var line = Assert.Single(logger.Lines); Assert.Contains("IOException", line); Assert.Contains("upstream_io_error", line); Assert.DoesNotContain("opaqueCredential", line);
            Assert.True(journal.DesktopFlight(row.Key).IsCompleted);
            Assert.True(journal.Read("owner", "conversation")!.DesktopUncertain);
            Assert.Single(await desktop.CatalogAsync(row, default));
            Assert.Equal(CloudSessionFrameTests.Png, (await desktop.InvokeAsync(row, "take_screenshot", JsonSerializer.SerializeToElement(new { }), default)).Image);
            Assert.True(journal.Read("owner", "conversation")!.DesktopUncertain); // A screenshot cannot prove a lost mutation completed.
            Assert.Equal(0, rpc.Starts);
        }
        finally { Directory.Delete(path, true); }
    }
    internal sealed class Tokens : IAgentUserMcpTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult("offline-token");
    }
    internal sealed class Rpc : HttpMessageHandler
    {
        internal int Calls, Starts, Initializations, NavigationAttempts;
        internal Func<Task>? BeforeScreenshot, BeforeNavigation;
        internal Action? BeforeDiscovery;
        internal bool IncludeScreenshot, CancelScreenshot, ScreenshotCancelled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            switch (root.GetProperty("method").GetString())
            {
                case "initialize": Initializations++; result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "fixture", version = "1" } }; break;
                case "tools/list":
                    Assert.Equal("saved-id", root.GetProperty("params").GetProperty("_meta").GetProperty("sessionId").GetString());
                    BeforeDiscovery?.Invoke();
                    result = new { tools = new[] {
                        new { name = "browser_navigate", inputSchema = new { type = "object", properties = new { url = new { type = "string" }, sessionId = new { type = "string" } }, required = new[] { "url", "sessionId" } } }
                    } };
                    var catalogNode = JsonSerializer.SerializeToNode(result)!;
                    var fixturePath = Path.Combine(AppContext.BaseDirectory, "../../..", "fixtures", "w365-lifecycle-tools.json");
                    foreach (var tool in System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(fixturePath))!.AsArray()) catalogNode["tools"]!.AsArray().Add(tool!.DeepClone());
                    result = catalogNode;
                    if (IncludeScreenshot) { var node = JsonSerializer.SerializeToNode(result)!; node["tools"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { name = "take_screenshot", inputSchema = new { type = "object", properties = new { sessionId = new { type = "string" }, fixtureOption = new { type = "boolean", description = "Synthetic optional argument to exercise schema-driven forwarding, not a captured vendor field." } }, required = new[] { "sessionId" } } })); result = node; }
                    break;
                default:
                    Assert.Equal("tools/call", root.GetProperty("method").GetString());
                    var p = root.GetProperty("params");
                    if (p.GetProperty("name").GetString() == "mcp_W365ComputerUse_StartSession") Starts++;
                    if (p.GetProperty("name").GetString() == "take_screenshot")
                    {
                        if (BeforeScreenshot is not null) await BeforeScreenshot();
                        if (CancelScreenshot)
                        {
                            try { await Task.Delay(Timeout.Infinite, ct); }
                            catch (OperationCanceledException) { ScreenshotCancelled = true; throw; }
                        }
                        Assert.Equal("saved-id", p.GetProperty("arguments").GetProperty("sessionId").GetString());
                        Calls++;
                        result = new { content = new[] { new { type = "image", mimeType = "image/png", data = CloudSessionFrameTests.Png } } };
                        break;
                    }
                    Assert.Equal("browser_navigate", p.GetProperty("name").GetString());
                    NavigationAttempts++;
                    if (BeforeNavigation is not null) await BeforeNavigation();
                    Assert.Equal("saved-id", p.GetProperty("arguments").GetProperty("sessionId").GetString());
                    Assert.Equal("https://learn.microsoft.com", p.GetProperty("arguments").GetProperty("url").GetString());
                    Calls++;
                    result = new { content = new[] { new { type = "text", text = "Navigation completed." } } }; break;
            }
            // Real SDK parses CRLF SSE; no custom JSON-RPC response invention in production.
            var data = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), result });
            return new(HttpStatusCode.OK) { Content = new StringContent(": fixture\r\nevent: message\r\ndata: " + data + "\r\n\r\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
