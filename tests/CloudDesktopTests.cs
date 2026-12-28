using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;
public sealed class CloudDesktopTests
{
    internal sealed class DesktopTransport : ICloudSessionMcpTransport
    {
        public int Calls;
        public string? FailureTool;
        public bool FailAfterDispatch;
        public Func<Task>? BeforeResult;
        public Task<ModelContextProtocol.Protocol.Tool[]> ListDesktopAsync(string sessionId, CancellationToken ct)
        {
            Assert.Equal("saved-id", sessionId);
            return Task.FromResult(new[] {
                new ModelContextProtocol.Protocol.Tool { Name = "browser_navigate", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { sessionId = new { type = "string" }, url = new { type = "string" } }, required = new[] { "sessionId", "url" } }) },
                new ModelContextProtocol.Protocol.Tool { Name = "take_screenshot", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, required = Array.Empty<string>() }) },
                new ModelContextProtocol.Protocol.Tool { Name = "mcp_W365ComputerUse_StartSession", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) }
            });
        }
        public async Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null)
        {
            Assert.Equal("saved-id", args["sessionId"]);
            if (name == FailureTool && !FailAfterDispatch) throw new InvalidOperationException("opaqueCredential");
            return await dispatch!.SendAsync(async () => {
                Calls++;
                if (BeforeResult is not null) await BeforeResult();
                if (name == FailureTool) return JsonSerializer.SerializeToElement(new { isError = true, content = new[] { new { type = "text", text = "opaqueCredential" } } });
                return name == "take_screenshot" ? JsonSerializer.SerializeToElement(new { content = new[] { new { type = "image", mimeType = "image/png", data = CloudSessionFrameTests.Png } } }) : JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "Navigation completed." } } });
            });
        }
    }
    [Fact]
    public async Task CompletedActionAfterPauseKeepsRealOutcomeAndRejectsNextDispatch()
    {
        var path = Path.Combine(Path.GetTempPath(), "m8-completed-" + Guid.NewGuid());
        try {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new DesktopTransport { BeforeResult = async () => { reached.SetResult(); await finish.Task; } };
            var desktop = new CloudDesktop(journal, transport, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Frontend:AgentUserId"] = "agent" }).Build());
            var args = JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" });
            var flight = desktop.InvokeAsync(row, "browser_navigate", args, default);
            await reached.Task; journal.SetControl("owner", "conversation", "saved-id", true);
            finish.SetResult(); var result = await flight;
            Assert.Contains("Navigation completed.", result.Text);
            Assert.Contains("paused by presenter after this action completed", result.Text);
            Assert.True(journal.DesktopIdle(row.Key));
            await Assert.ThrowsAsync<BrowserPolicyException>(() => desktop.InvokeAsync(row, "browser_navigate", args, default));
            Assert.Equal(1, transport.Calls);
        } finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task FailedScreenshotCannotPoisonMutationOutcomeOrRequireEnd()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-readonly-error-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var transport = new DesktopTransport { FailureTool = "take_screenshot", FailAfterDispatch = true };
            var desktop = new CloudDesktop(journal, transport, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build());
            await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.InvokeAsync(row, "take_screenshot", JsonSerializer.SerializeToElement(new { }), default));
            Assert.True(journal.DesktopIdle(row.Key));
            Assert.False(journal.Read("owner", "conversation")!.DesktopUncertain);
            transport.FailureTool = null;
            await desktop.InvokeAsync(row, "browser_navigate", JsonSerializer.SerializeToElement(new { url = "https://learn.microsoft.com" }), default);
            Assert.Equal(2, transport.Calls);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task AcceptedTurnKeepsOriginalSessionBindingAndReopenNeverReplaysDesktopEffects()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-turn-bind-" + Guid.NewGuid());
        try
        {
            var session = new CloudSessionReceipt("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString(), "Live", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "saved-id", true, ControlEpoch: 7);
            string id; BrowserReceipt receipt;
            using (var store = new BrowserTurnStore(path))
            {
                id = store.Conversation("owner");
                Assert.Equal("session_owner_mismatch", Assert.Throws<BrowserPolicyException>(() => store.Accept("owner", id, Guid.NewGuid().ToString(), "open Edge", session)).Message);
                session = session with { Conversation = id };
                receipt = store.Accept("owner", id, Guid.NewGuid().ToString(), "open Edge", session);
                var work = Assert.Single(store.Pending());
                Assert.Equal("owner", work.Owner);
                Assert.Equal(session.Key, work.Turn.SessionKey);
                Assert.Equal(7, work.Turn.ControlEpoch);
                store.Update("owner", id, receipt.TurnId, "running");
                Assert.Equal(receipt, store.Accept("owner", id, receipt.ClientRequestId, "open Edge", session with { Key = Guid.NewGuid().ToString(), ControlEpoch = 8 }));
                Assert.Equal(session.Key, store.Read("owner", id).Turn!.SessionKey);
            }
            using var reopened = new BrowserTurnStore(path);
            Assert.Empty(reopened.Pending());
            Assert.Equal("failed", reopened.Read("owner", id).Turn!.Status);
            Assert.DoesNotContain(reopened.Read("owner", id).Messages, m => m.Text.Contains("No Cloud PC was allocated"));
            Assert.Equal(receipt, reopened.Accept("owner", id, receipt.ClientRequestId, "open Edge"));
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task LostDesktopReplyBlocksHumanInputAndReturnEvenAfterReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-uncertain-" + Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        try
        {
            using (var journal = new CloudSessionJournal(path))
            {
                var row = journal.Reserve("owner", "conversation", "pool", "agent", key);
                row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
                await Assert.ThrowsAsync<IOException>(() => journal.DispatchDesktop(row, false, null, () => Task.FromException<int>(new IOException("lost reply"))));
                journal.SetControl("owner", "conversation", "saved-id", true);
                Assert.False(journal.DesktopIdle(key));
                Assert.Equal("control_draining", Assert.Throws<BrowserPolicyException>(() => journal.SetControl("owner", "conversation", "saved-id", false)).Message);
            }
            using var reopened = new CloudSessionJournal(path);
            Assert.True(reopened.Read("owner", "conversation")!.HumanControl);
            Assert.False(reopened.DesktopIdle(key));
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task TakeDuringPreparationRejectsLateDispatchAndReturnCannotReviveAnOldTurn()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-epoch-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = journal.DispatchDesktop(row, false, null, async () => { reached.SetResult(); await release.Task; return 1; });
            await reached.Task;
            var human = journal.SetControl("owner", "conversation", "saved-id", true);
            Assert.False(journal.DesktopIdle(row.Key));
            Assert.Throws<BrowserPolicyException>(() => journal.SetControl("owner", "conversation", "saved-id", false));
            release.SetResult(); await pending;
            journal.Update(row with { State = "Live" }); // Stale status polling must preserve takeover.
            Assert.True(journal.Read("owner", "conversation")!.HumanControl);
            journal.SetControl("owner", "conversation", "saved-id", false);
            var effects = 0;
            await Assert.ThrowsAsync<BrowserPolicyException>(() => journal.DispatchDesktop(row, false, null, () => { effects++; return Task.FromResult(1); }));
            Assert.Equal(0, effects);
            Assert.Equal(2, journal.Read("owner", "conversation")!.ControlEpoch);
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData("sessionId")]
    [InlineData("SessionId")]
    public async Task SuppliedSessionIdsNeverReachTransport(string property)
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-inject-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var transport = new DesktopTransport();
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:AgentUserId"] = "agent" }).Build();
            var desktop = new CloudDesktop(journal, transport, config);
            await Assert.ThrowsAsync<BrowserPolicyException>(() => desktop.InvokeAsync(row, "take_screenshot", JsonSerializer.SerializeToElement(new Dictionary<string, string> { [property] = "other" }), default));
            Assert.Equal(0, transport.Calls);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task HumanInputIsOnceOnlyRequiresTakeoverAndRejectsModelSessionSelector()
    {
        var transport = new DesktopTransport();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: transport);
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live" });
        var path = $"/ui/conversations/{id}/input";
        var key = Guid.NewGuid().ToString(); f.Http.DefaultRequestHeaders.Add("Idempotency-Key", key);
        var body = new { sessionId = "saved-id", tool = "type_text", arguments = new { text = "human edit" } };
        var refusal = await f.Http.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
        Assert.Equal(0, transport.Calls);
        await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/control", new { sessionId = "saved-id", controlOwner = "human" });
        var accepted = await f.Http.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var repeat = await f.Http.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.Contains("command_already_attempted", await repeat.Content.ReadAsStringAsync());
        Assert.Equal(1, transport.Calls);
        Assert.Equal(0, f.Session.Checkouts);
    }
    [Fact]
    public async Task TakeAndReturnControlAreOwnerBoundAndDurable()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true, SessionId = "saved-id", State = "Live" });
        var path = $"/ui/conversations/{id}/control";
        var wrong = await f.Http.PostAsJsonAsync(path, new { sessionId = "wrong-id", controlOwner = "human" });
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        var take = await f.Http.PostAsJsonAsync(path, new { sessionId = "saved-id", controlOwner = "human" });
        Assert.Equal(HttpStatusCode.OK, take.StatusCode);
        var snap = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}");
        Assert.Equal("human", snap.GetProperty("session").GetProperty("controlOwner").GetString());
        Assert.True(snap.GetProperty("session").GetProperty("controlReady").GetBoolean());
        var back = await f.Http.PostAsJsonAsync(path, new { sessionId = "saved-id", controlOwner = "agent" });
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        snap = await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}");
        Assert.Equal("agent", snap.GetProperty("session").GetProperty("controlOwner").GetString());
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        var csrf = await f.Http.PostAsJsonAsync(path, new { sessionId = "saved-id", controlOwner = "human" });
        Assert.Equal(HttpStatusCode.Forbidden, csrf.StatusCode);
        Assert.Equal(0, f.Session.Checkouts);
    }
}
