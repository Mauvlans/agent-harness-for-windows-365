using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AgentHarness.ComputerUse;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry.AgentEnrichment;
using Moq;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserResponsesTests
{
    [Fact]
    public async Task BrowserTurnStreamsBeforeCompletionAndAnswersARealReadOnlyToolCall()
    {
        var calls = 0;
        var handler = new ModelHandler(() => ++calls == 1 ? Events(new { type = "response.completed", response = new { status = "completed", output = new object[] { new { type = "function_call", call_id = "call_fixture", name = "list_w365_tools", arguments = "{}" } } } }) :
            Events(new { type = "response.output_text.delta", delta = "Three tools. Checkout disabled." }, new { type = "response.completed", response = new { status = "completed", output = new object[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Three tools. Checkout disabled." } } } } } }));
        var orchestrator = Create(handler);
        var listCalls = 0;
        var deltas = new List<string>();
        var activity = new List<AgentHarness.Frontend.ActivityKind>();
        await orchestrator.RunBrowserTurnAsync("List tools", [], async ct => { listCalls++; await Task.Yield(); return ["mcp_W365ComputerUse_StartSession"]; }, (text, ct) => { deltas.Add(text); return Task.CompletedTask; }, CancellationToken.None, activity.Add);
        Assert.Equal(new[] { AgentHarness.Frontend.ActivityKind.ChatToolCall, AgentHarness.Frontend.ActivityKind.ChatToolDone }, activity);
        Assert.Equal(1, listCalls);
        Assert.Equal(2, calls);
        Assert.Equal("Three tools. Checkout disabled.", string.Concat(deltas));
        Assert.Contains("function_call_output", handler.Requests[1]);
        using var requestJson = JsonDocument.Parse(handler.Requests[0]);
        Assert.DoesNotContain("checkout is disabled", requestJson.RootElement.GetProperty("instructions").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Start Cloud PC session", requestJson.RootElement.GetProperty("instructions").GetString());
        Assert.Contains("reasoning.encrypted_content", requestJson.RootElement.GetProperty("include").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(requestJson.RootElement.GetProperty("tools")[0].GetProperty("parameters").GetProperty("required").EnumerateArray());
        Assert.DoesNotContain("\"name\":\"mcp_W365ComputerUse_StartSession\"", handler.Requests[0]);
        Assert.All(handler.Requests, r => { Assert.Contains("\"store\":false", r); Assert.Contains("\"stream\":true", r); });
    }
    [Theory]
    [InlineData("mcp_W365ComputerUse_StartSession")]
    [InlineData("execute_shell_command")]
    public async Task ModelCannotInvokeAnythingExceptHarmlessDiscovery(string name)
    {
        var handler = new ModelHandler(() => Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "x", name, arguments = "{}" } } } }));
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(handler).RunBrowserTurnAsync("start a PC", [], ct => { calls++; return Task.FromResult(Array.Empty<string>()); }, (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Equal(0, calls);
    }
    [Fact]
    public async Task SlowModelHonorsTurnDeadline()
    {
        using var cts = new CancellationTokenSource(50);
        var handler = new ModelHandler(() => "", slow: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(handler).RunBrowserTurnAsync("hi", [], _ => Task.FromResult(Array.Empty<string>()), (_, _) => Task.CompletedTask, cts.Token));
    }
    [Fact]
    public async Task ToolFailureIsNotReportedAsASuccessfulReply()
    {
        var handler = new ModelHandler(() => Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "x", name = "list_w365_tools", arguments = "{}" } } } }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(handler).RunBrowserTurnAsync("list", [], _ => throw new InvalidOperationException("synthetic secret"), (_, _) => Task.CompletedTask, CancellationToken.None));
    }
    [Fact]
    public async Task ThirteenCallsAreRefusedBeforeAnyToolDispatch()
    {
        var handler = new ModelHandler(() => Events(new { type = "response.completed", response = new { status = "completed", output = Enumerable.Range(0, 13).Select(i => new { type = "function_call", call_id = i.ToString(), name = "list_w365_tools", arguments = "{}" }).ToArray() } }));
        var effects = 0;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(handler).RunBrowserTurnAsync("list", [], _ => { effects++; return Task.FromResult(new[] { "tool" }); }, (_, _) => Task.CompletedTask, default));
        Assert.Equal("Tool call limit.", ex.Message);
        Assert.Equal(0, effects);
    }
    [Fact]
    public async Task LiveTurnExposesOnlySessionToolsInjectsSavedIdAndFeedsScreenshotToModel()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-model-" + Guid.NewGuid());
        try
        {
            using var journal = new AgentHarness.Frontend.CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var fixture = new AgentHarness.Tests.CloudDesktopTests.DesktopTransport();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var desktop = new AgentHarness.Frontend.CloudDesktop(journal, fixture, config);
            var calls = 0;
            var handler = new ModelHandler(() => ++calls == 1 ? Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "navigate", name = "browser_navigate", arguments = "{\"url\":\"https://learn.microsoft.com\"}" }, new { type = "function_call", call_id = "screen", name = "take_screenshot", arguments = "{}" } } } }) : Events(new { type = "response.output_text.delta", delta = "Verified screenshot." }, new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } }));
            await Create(handler).RunBrowserTurnAsync("Open Edge and go to learn.microsoft.com", [], _ => Task.FromResult(new[] { "lifecycle" }), (_, _) => Task.CompletedTask, default, desktop: desktop, bound: row);
            using var payload = JsonDocument.Parse(handler.Requests[0]);
            Assert.Contains("Live", payload.RootElement.GetProperty("instructions").GetString());
            var names = payload.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            Assert.Contains("browser_navigate", names);
            Assert.DoesNotContain("mcp_W365ComputerUse_StartSession", names);
            Assert.DoesNotContain("sessionId", payload.RootElement.GetProperty("tools").GetRawText());
            Assert.All(payload.RootElement.GetProperty("tools").EnumerateArray().Where(t => t.GetProperty("name").GetString() != "list_w365_tools"), t => Assert.False(t.GetProperty("strict").GetBoolean()));
            Assert.Equal(2, fixture.Calls);
            Assert.Contains("input_image", handler.Requests[1]);
            Assert.Equal(2, JsonDocument.Parse(handler.Requests[1]).RootElement.GetProperty("input").EnumerateArray().Count(x => x.TryGetProperty("type", out var type) && type.GetString() == "function_call_output"));
            using var next = JsonDocument.Parse(handler.Requests[1]);
            var image = next.RootElement.GetProperty("input").EnumerateArray().Last().GetProperty("content")[1].GetProperty("image_url").GetString();
            Assert.Equal("data:image/png;base64," + CloudSessionFrameTests.Png, image);
            Assert.DoesNotContain("saved-id", string.Join("", handler.Requests));
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondScreenshotFailureReturnsRedactedToolOutputAndTurnContinues(bool afterDispatch)
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-tool-error-" + Guid.NewGuid());
        try
        {
            using var journal = new AgentHarness.Frontend.CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var fixture = new CloudDesktopTests.DesktopTransport { FailureTool = "take_screenshot", FailAfterDispatch = afterDispatch };
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var desktop = new AgentHarness.Frontend.CloudDesktop(journal, fixture, config);
            var calls = 0;
            var handler = new ModelHandler(() => ++calls == 1 ? Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "navigate", name = "browser_navigate", arguments = "{\"url\":\"https://learn.microsoft.com\"}" }, new { type = "function_call", call_id = "screen", name = "take_screenshot", arguments = "{}" } } } }) : Events(new { type = "response.output_text.delta", delta = "Navigation succeeded; screenshot unavailable." }, new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } }));
            var activity = new List<AgentHarness.Frontend.ActivityKind>();
            var failures = new List<AgentHarness.Frontend.BrowserToolFailure>();
            await Create(handler).RunBrowserTurnAsync("Open Edge then screenshot", [], _ => Task.FromResult(new[] { "lifecycle" }), (_, _) => Task.CompletedTask, default, activity.Add, desktop, row, toolFailure: failures.Add);
            Assert.Equal("take_screenshot", Assert.Single(failures).Tool);
            Assert.Equal(afterDispatch ? AgentHarness.Frontend.ToolErrorCategory.Rejected : AgentHarness.Frontend.ToolErrorCategory.Unknown, failures[0].Category);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Contains("tool_error", handler.Requests[1]);
            Assert.DoesNotContain("opaqueCredential", string.Join("", handler.Requests));
            Assert.DoesNotContain("input_image", handler.Requests[1]);
            Assert.Equal(afterDispatch ? 2 : 1, fixture.Calls);
            Assert.Equal(afterDispatch ? 2 : 1, activity.Count(x => x == AgentHarness.Frontend.ActivityKind.DesktopToolDispatched));
            Assert.True(journal.DesktopIdle(row.Key));
            Assert.Single(activity, x => x == AgentHarness.Frontend.ActivityKind.DesktopToolDone);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task PauseAfterDispatchedActionKeepsCompletionAndDisablesRemainingModelTools()
    {
        var path=Path.Combine(Path.GetTempPath(),"m8-model-pause-"+Guid.NewGuid());
        try {
            using var journal=new AgentHarness.Frontend.CloudSessionJournal(path);
            var row=journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString());row=journal.Update(row with{State="Live",Attempted=true,SessionId="saved-id"});
            var fixture=new CloudDesktopTests.DesktopTransport{BeforeResult=async()=>{await Task.Yield();journal.SetControl("owner","conversation","saved-id",true);}};
            var desktop=new AgentHarness.Frontend.CloudDesktop(journal,fixture,new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:AgentUserId"]="agent"}).Build());
            var calls=0;var handler=new ModelHandler(()=>++calls==1?Events(new{type="response.completed",response=new{status="completed",output=new[]{new{type="function_call",call_id="navigate",name="browser_navigate",arguments="{\"url\":\"https://learn.microsoft.com\"}"},new{type="function_call",call_id="screen",name="take_screenshot",arguments="{}"}}}}):Events(new{type="response.output_text.delta",delta="Navigation completed; paused for presenter."},new{type="response.completed",response=new{status="completed",output=Array.Empty<object>()}}));
            var activity=new List<AgentHarness.Frontend.ActivityKind>();var failures=new List<AgentHarness.Frontend.BrowserToolFailure>();
            await Create(handler).RunBrowserTurnAsync("Open Edge then screenshot",[],_=>Task.FromResult(new[]{"lifecycle"}),(_,_)=>Task.CompletedTask,default,activity.Add,desktop,row,toolFailure:failures.Add);
            Assert.Empty(failures);Assert.Equal(1,fixture.Calls);Assert.Single(activity,x=>x==AgentHarness.Frontend.ActivityKind.DesktopToolDone);
            using var next=JsonDocument.Parse(handler.Requests[1]);Assert.Equal("none",next.RootElement.GetProperty("tool_choice").GetString());
            var results=next.RootElement.GetProperty("input").EnumerateArray().Where(x=>x.TryGetProperty("type",out var type)&&type.GetString()=="function_call_output").ToArray();
            Assert.Contains("Navigation completed",results[0].GetProperty("output").GetString());Assert.Contains("paused by presenter after this action completed",results[0].GetProperty("output").GetString());Assert.Contains("not dispatched",results[1].GetProperty("output").GetString());
        }finally{Directory.Delete(path,true);}
    }
    [Fact]
    public async Task FourteenSecondDesktopToolSurvivesModelConnectionResetWithoutReplayingTool()
    {
        var path = Path.Combine(Path.GetTempPath(), "m9-slow-tool-" + Guid.NewGuid());
        try
        {
            using var journal = new AgentHarness.Frontend.CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var fixture = new CloudDesktopTests.DesktopTransport { BeforeResult = () => Task.Delay(TimeSpan.FromSeconds(14)) };
            var desktop = new AgentHarness.Frontend.CloudDesktop(journal, fixture,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build());
            var handler = new ResetModelHandler();
            var deltas = new List<string>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Create(handler).RunBrowserTurnAsync("Navigate", [], _ => Task.FromResult(new[] { "lifecycle" }),
                (text, _) => { deltas.Add(text); return Task.CompletedTask; }, deadline.Token, desktop: desktop, bound: row);
            Assert.Equal(1, fixture.Calls);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal(handler.Requests[1], handler.Requests[2]);
            Assert.Contains("Navigation completed.", handler.Requests[2]);
            Assert.Equal("Navigation verified.", string.Concat(deltas));
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task RecordingOnFourteenSecondLostNavigateReplyDoesNotPoisonNextChatTurn()
    {
        var path = Path.Combine(Path.GetTempPath(), "recording-chat-recovery-" + Guid.NewGuid());
        try
        {
            using var journal = new AgentHarness.Frontend.CloudSessionJournal(Path.Combine(path, "sessions"));
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent", ["Frontend:SessionCheckoutEnabled"] = "true" }).Build();
            var recordings = new AgentHarness.Frontend.SessionRecordingStore(Path.Combine(path, "recordings"), config);
            recordings.Ensure(row); Assert.True(recordings.Status(row.Key).On);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rpc = new CloudDesktopTransportTests.Rpc { IncludeScreenshot = true, BeforeNavigation = async () => { reached.TrySetResult(); await Task.Delay(TimeSpan.FromSeconds(14)); throw new IOException("opaqueCredential"); } };
            var services = new ServiceCollection(); services.AddSingleton<AgentHarness.Frontend.IAgentUserMcpTokenProvider>(new CloudDesktopTransportTests.Tokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
            using var provider = services.BuildServiceProvider();
            var fixture = new AgentHarness.Frontend.CloudSessionMcpTransport(provider);
            var worker = new AgentHarness.Frontend.SessionRecordingWorker(recordings, journal, new AgentHarness.Frontend.CloudSessionFrames(journal, fixture, config), config);
            var desktop = new AgentHarness.Frontend.CloudDesktop(journal, fixture, config);
            var calls = 0;
            var handler = new ModelHandler(() => ++calls == 1
                ? Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "navigate", name = "browser_navigate", arguments = "{\"url\":\"https://learn.microsoft.com\"}" } } } })
                : Events(new { type = "response.output_text.delta", delta = "Chat remains available; action outcome is unknown." }, new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } }));
            var orchestrator = Create(handler);
            var turn = orchestrator.RunBrowserTurnAsync("Navigate", [], _ => Task.FromResult(new[] { "lifecycle" }), (_, _) => Task.CompletedTask, default, desktop: desktop, bound: row);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await worker.TickAsync(default); // Production periodic capture skips the active navigation.
            Assert.Empty(recordings.CaptureState(row.Key)!.Frames);
            await turn;
            Assert.True(journal.Read("owner", "conversation")!.DesktopUncertain);
            Assert.True(journal.DesktopFlight(row.Key).IsCompleted);
            var deltas = new List<string>();
            await orchestrator.RunBrowserTurnAsync("What happened?", [], _ => Task.FromResult(new[] { "lifecycle" }), (text, _) => { deltas.Add(text); return Task.CompletedTask; }, default, desktop: desktop, bound: desktop.Bind("owner", "conversation"));
            Assert.Equal(3, handler.Requests.Count);
            Assert.Contains("Chat remains available", string.Concat(deltas));
            using var payload = JsonDocument.Parse(handler.Requests.Last());
            Assert.DoesNotContain(payload.RootElement.GetProperty("tools").EnumerateArray(), t => t.GetProperty("name").GetString() == "browser_navigate");
            Assert.Contains("outcome is unknown", payload.RootElement.GetProperty("instructions").GetString());
            Assert.Equal(1, rpc.NavigationAttempts); Assert.Equal(0, rpc.Starts); // Never replay an uncertain effect.
            await worker.TickAsync(default); Assert.Single(recordings.CaptureState(row.Key)!.Frames);
            Assert.DoesNotContain("opaqueCredential", string.Join("", handler.Requests));
        }
        finally { Directory.Delete(path, true); }
    }
    private sealed class ResetModelHandler : HttpMessageHandler
    {
        internal List<string> Requests = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            if (Requests.Count == 2) throw new HttpRequestException("opaqueCredential", new IOException("private transport",
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
            var events = Requests.Count == 1
                ? Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "function_call", call_id = "navigate", name = "browser_navigate", arguments = "{\"url\":\"https://learn.microsoft.com\"}" } } } })
                : Events(new { type = "response.output_text.delta", delta = "Navigation verified." }, new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } });
            return new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
        }
    }
    [Fact]
    public async Task ResetAfterStreamDeltaNeverRetriesOrDuplicatesPartialReply()
    {
        var handler = new PartialStreamHandler();
        var deltas = new List<string>();
        await Assert.ThrowsAsync<IOException>(() => Create(handler).RunBrowserTurnAsync("Offline", [],
            _ => Task.FromResult(Array.Empty<string>()), (text, _) => { deltas.Add(text); return Task.CompletedTask; }, default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal("Partial reply.", string.Concat(deltas));
    }
    private sealed class PartialStreamHandler : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var content = new StreamContent(new PartialStream());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
    private sealed class PartialStream : Stream
    {
        private readonly byte[] delta = Encoding.UTF8.GetBytes(Events(new { type = "response.output_text.delta", delta = "Partial reply." }));
        private bool sent;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (sent) throw new IOException("opaqueCredential", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
            sent = true; Array.Copy(delta, 0, buffer, offset, delta.Length); return delta.Length;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (sent) throw new IOException("opaqueCredential", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
            sent = true; delta.CopyTo(buffer); return ValueTask.FromResult(delta.Length);
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static string Events(params object[] events) => string.Concat(events.Select(e => "data: " + JsonSerializer.Serialize(e) + "\n\n"));
    private static ResponsesOrchestrator Create(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>(); factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AIServices:AzureOpenAI:Endpoint"] = "https://fixture.openai.azure.com", ["AIServices:AzureOpenAI:DeploymentName"] = "fixture-model", ["AIServices:AzureOpenAI:ApiKey"] = "fixture-not-a-credential" }).Build();
        return new(factory.Object, config, NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>());
    }
    private sealed class ModelHandler(Func<string> answer, bool slow = false) : HttpMessageHandler
    {
        public List<string> Requests = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            if (slow) await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.OK) { Content = new StringContent(answer(), Encoding.UTF8, "text/event-stream") };
        }
    }
}
