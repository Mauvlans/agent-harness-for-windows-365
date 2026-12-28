using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class ActivityTests
{
    [Fact]
    public void ToolFailureActivityPersistsOnlyClosedCategoryToolAndNumericCode()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-tool-activity-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path);
            var id = store.Conversation("presenter");
            store.RecordToolFailure("presenter", id, BrowserToolFailure.From("take_screenshot", new BrowserPolicyException(400, "opaqueCredential")));
            var error = Assert.Single(store.ReadActivity("presenter", id));
            Assert.Equal("DesktopToolFailed", error.Kind);
            Assert.Equal("error", error.Level);
            Assert.Equal("desktop_arguments", error.Category);
            Assert.Equal("take_screenshot", error.Detail);
            Assert.Equal(400, error.ErrorCode);
            Assert.DoesNotContain("opaqueCredential", System.Text.Json.JsonSerializer.Serialize(error));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task ActivityEndpointIsPresenterOnlyAndDoesNotAcceptAnOwnerOverride()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/activity")).StatusCode);
        var me = await f.Login();
        var id = me.GetProperty("conversationId").GetString()!;
        var store = f.Services.GetRequiredService<BrowserTurnStore>();
        store.RecordActivity("22222222-2222-2222-2222-222222222222", id, ActivityKind.SessionRequested);
        var other = store.Conversation("other-presenter");
        store.RecordActivity("other-presenter", other, ActivityKind.ChatFailed, "opaqueCredential");
        var body = await f.Http.GetStringAsync("/ui/activity?owner=other-presenter&conversationId=" + other);
        Assert.Contains("Session requested", body);
        Assert.DoesNotContain("Chat failed", body);
        Assert.DoesNotContain(other, body);
        Assert.Equal("no-store", (await f.Http.GetAsync("/ui/activity")).Headers.CacheControl!.ToString());
        await using var denied = await BrowserChatEndpointsTests.Fixture.Start(presenterOid: "99999999-9999-9999-9999-999999999999");
        await denied.Http.GetAsync("/test/login");
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.Http.GetAsync("/ui/activity")).StatusCode);
    }

    [Fact]
    public async Task ActivityStreamsIndependentlyOfConversationSequenceAndRefusesCrossOrigin()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await f.Http.GetAsync($"/ui/conversations/{id}/events?after=999999", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal("event: activity", await reader.ReadLineAsync(cts.Token));
        await reader.ReadLineAsync(cts.Token); await reader.ReadLineAsync(cts.Token);
        f.Services.GetRequiredService<BrowserTurnStore>().RecordActivity("22222222-2222-2222-2222-222222222222", id, ActivityKind.ChatStarted);
        var received = false;
        for (var i = 0; i < 10; i++)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line?.Contains("Chat turn started") == true) { received = true; break; }
        }
        Assert.True(received);
        f.Http.DefaultRequestHeaders.Remove("Origin");
        f.Http.DefaultRequestHeaders.Add("Origin", "https://fixture.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Http.GetAsync("/ui/activity")).StatusCode);
    }

    [Fact]
    public async Task ChatEventsIncludeAcceptanceRunningCompletionAndSafeFailure()
    {
        foreach (var kind in new[] { "chunks", "error" })
        {
            await using var f = await BrowserChatEndpointsTests.Fixture.Start(kind);
            var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
            await f.Send(id, Guid.NewGuid().ToString(), "fixture-only message");
            for (var i = 0; i < 80; i++)
            {
                var c = f.Services.GetRequiredService<BrowserTurnStore>().Read("22222222-2222-2222-2222-222222222222", id);
                if (c.Turn?.Status is "completed" or "failed") break;
                await Task.Delay(50);
            }
            var activity = await f.Http.GetStringAsync("/ui/activity");
            Assert.Contains("Chat turn accepted", activity);
            Assert.Contains("Chat turn started", activity);
            Assert.Contains(kind == "error" ? "Chat failed" : "Model done", activity);
            Assert.DoesNotContain("synthetic-secret", activity);
            Assert.DoesNotContain("fixture-only message", activity);
        }
    }

    [Fact]
    public async Task JournalChangesFeedActivityIncludingRedactedUnknownAndReleaseReads()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(sessions: true);
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var owner = "22222222-2222-2222-2222-222222222222";
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        // Offline journal only. Never call StartSession or an upstream transport.
        var row = journal.Reserve(owner, id, "pool", "user", Guid.NewGuid().ToString());
        journal.Update(row with { Attempted = true });
        row = journal.Update(row with { Attempted = true, State = "Unknown", Error = "opaque-secret",
            ResponseDiagnostic = new([], [], [], true, -32000, "opaque-secret invalid sessionKind") });
        journal.RequestEnd(owner, id);
        journal.Update(row with { ReleaseReads = 1 });
        var activity = await f.Http.GetStringAsync("/ui/activity");
        Assert.Contains("Session requested", activity);
        Assert.Contains("StartSession sent", activity);
        Assert.Contains("Session result: Unknown", activity);
        Assert.Contains("End requested", activity);
        Assert.Contains("Release verification read", activity);
        Assert.Contains("-32000", activity);
        Assert.DoesNotContain("opaque-secret", activity);
    }

    [Fact]
    public void FailedActivityPersistenceDoesNotSilentlyReportACompleteLog()
    {
        var path = Path.Combine(Path.GetTempPath(), "activity-cap-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path, maxBytes: 1500);
            var id = store.Conversation("presenter");
            BrowserPolicyException? failure = null;
            for (var i = 0; i < 30; i++)
            {
                try { store.RecordActivity("presenter", id, ActivityKind.ChatFailed); }
                catch (BrowserPolicyException ex) { failure = ex; break; }
            }
            Assert.NotNull(failure);
            Assert.Equal(507, failure.Status);
            var read = Assert.Throws<BrowserPolicyException>(() => store.ReadActivity("presenter", id));
            Assert.Equal(503, read.Status);
            Assert.Equal("activity_unavailable", read.Message);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void ActivityIsBoundedRedactedOrderedScopedAndDurable()
    {
        var path = Path.Combine(Path.GetTempPath(), "activity-" + Guid.NewGuid());
        string id;
        try
        {
            using (var store = new BrowserTurnStore(path))
            {
                id = store.Conversation("presenter");
                for (var i = 0; i < 205; i++) store.RecordActivity("presenter", id, ActivityKind.SessionRequested);
                store.RecordActivity("presenter", id, ActivityKind.SessionUnknown,
                    "opaqueCredential https://fixture.invalid/private?secret=x Bearer fixtureToken invalid sessionKind", -32000);
                Assert.Throws<BrowserPolicyException>(() => store.ReadActivity("other", id));
                var entries = store.ReadActivity("presenter", id);
                Assert.Equal(200, entries.Length);
                Assert.True(entries.Zip(entries.Skip(1)).All(p => p.First.Sequence < p.Second.Sequence));
                Assert.All(entries, e => Assert.NotEqual(default, e.OccurredAt));
            }
            using var reopened = new BrowserTurnStore(path);
            var last = reopened.ReadActivity("presenter", id).Last();
            Assert.Equal(206, last.Sequence);
            Assert.Equal(-32000, last.ErrorCode);
            Assert.Equal("error", last.Level);
            Assert.Contains("Do not start", last.NextStep);
            var persisted = File.ReadAllText(Path.Combine(path, "turns.json"));
            Assert.DoesNotContain("opaqueCredential", persisted);
            Assert.DoesNotContain("fixtureToken", persisted);
            Assert.DoesNotContain("fixture.invalid", persisted);
            Assert.Contains("invalid sessionKind", last.Detail);
        }
        finally { Directory.Delete(path, true); }
    }
}
