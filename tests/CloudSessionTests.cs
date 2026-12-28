using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;
public sealed class CloudSessionTests
{
    [Fact]
    public async Task ConfiguredIdleEndCallsEndOnceAndBusyTurnKeepsSessionAlive()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-idle-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, ReleaseCompletes = false };
            var busy = false;
            var service = new CloudSessionLifecycle(journal, upstream, () => true, idleTimeout: _ => TimeSpan.FromMinutes(3), isBusy: _ => busy);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await service.TickAsync(false, default);
            var row = journal.Read("owner", "conversation")!;
            var future = row.LastActivityAt.AddMinutes(4);
            busy = true;
            await service.TickAsync(false, default, future);
            Assert.Equal(0, upstream.Checkins);
            busy = false;
            await service.TickAsync(false, default, future.AddMinutes(4));
            await service.TickAsync(false, default, future.AddMinutes(5));
            Assert.Equal(1, upstream.Checkins);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task ReusingADispatchPermitCannotSendTwiceOrMarkAnAttemptedStartCancelled()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            var dispatch = new CloudSessionStartDispatch(journal, row.Key, () => true);
            var sends = 0;
            await dispatch.SendAsync(() => { sends++; return Task.FromResult("id"); });
            await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.SendAsync(() => { sends++; return Task.FromResult("duplicate"); }));
            journal.RequestEnd("owner", "conversation");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.SendAsync(() => { sends++; return Task.FromResult("duplicate"); }));
            Assert.Equal("session_start_already_attempted", error.Message);
            Assert.Equal(1, sends);
            Assert.NotEqual("Ended", journal.Read("owner", "conversation")!.State);
            Assert.True(journal.Read("owner", "conversation")!.Attempted);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task CancelAtLastPreDispatchCheckNeverSendsStart()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var checks = 0;
            var service = new CloudSessionLifecycle(journal, upstream, () =>
            {
                if (++checks == 2) journal.RequestEnd("owner", "conversation");
                return true;
            });
            var key = Guid.NewGuid().ToString();
            await service.StartAsync("owner", "conversation", "pool", "agent", key);
            await service.TickAsync(false, default);
            Assert.Equal(0, upstream.Checkouts);
            var row = journal.Read("owner", "conversation")!;
            Assert.Equal("Ended", row.State);
            Assert.False(row.Attempted);
            await service.StartAsync("owner", "conversation", "pool", "agent", key);
            await service.TickAsync(false, default);
            Assert.Equal(0, upstream.Checkouts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task EndIsRecordedWhileStartIsWaitingOnTheProvider()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, CheckoutWait = wait.Task };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            var ticking = service.TickAsync(false, default);
            var ending = service.EndAsync("owner", "conversation");
            try
            {
                Assert.True(await Task.WhenAny(ending, Task.Delay(500)) == ending, "End must not wait behind provider I/O");
                Assert.True(journal.Read("owner", "conversation")!.EndRequested);
            }
            finally { wait.TrySetResult(Guid.NewGuid().ToString()); await ticking; await ending; }
            Assert.True(journal.Read("owner", "conversation")!.EndRequested);
            Assert.Equal(1, upstream.Checkins); // Same tick: no timer or browser retry needed.
            Assert.Equal(journal.Read("owner", "conversation")!.SessionId, upstream.EndedId);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task CancelledTickStillEndsALateKnownStartId()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var journal = new CloudSessionJournal(path);
            using var cancellation = new CancellationTokenSource();
            var upstream = new SessionFixture { Journal = journal, CheckoutWait = wait.Task };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            var tick = service.TickAsync(false, cancellation.Token);
            await service.EndAsync("owner", "conversation");
            cancellation.Cancel();
            wait.SetResult("late-known-id");
            await tick;
            Assert.Equal(1, upstream.Checkins);
            Assert.Equal("late-known-id", upstream.EndedId);
            Assert.Equal(1, upstream.Checkouts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatusPollingBacksOffOnSuccessAndErrorButEndBypassesTheDelay(bool readFails)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, ReadFails = readFails };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var at = (await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).RequestedAt;
            await service.TickAsync(false, default, at);
            await service.TickAsync(false, default, at);
            Assert.Equal(1, upstream.Reads);
            foreach (var seconds in new[] { 1, 3, 4 }) await service.TickAsync(false, default, at.AddSeconds(seconds));
            Assert.Equal(1, upstream.Reads);
            await service.TickAsync(false, default, at.AddSeconds(5));
            Assert.Equal(2, upstream.Reads);
            await service.TickAsync(false, default, at.AddSeconds(10));
            Assert.Equal(2, upstream.Reads);
            foreach (var seconds in new[] { 15, 35, 75, 135 }) await service.TickAsync(false, default, at.AddSeconds(seconds));
            Assert.Equal(6, upstream.Reads);
            await service.TickAsync(false, default, at.AddSeconds(190));
            Assert.Equal(6, upstream.Reads);
            await service.EndAsync("owner", "conversation");
            await service.TickAsync(false, default, at.AddSeconds(191));
            Assert.Equal(1, upstream.Checkins);
            Assert.Equal(1, upstream.Checkouts);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task ExhaustedReleaseIsQuiescentAndStillBlocksNewStarts()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, ReleaseCompletes = false };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var at = (await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).RequestedAt;
            await service.TickAsync(false, default);
            await service.EndAsync("owner", "conversation");
            for (var i = 1; i <= 11; i++) await service.TickAsync(false, default, at.AddMinutes(i));
            var file = Path.Combine(path, "sessions.json");
            var sentinel = DateTime.UtcNow.AddDays(-1);
            File.SetLastWriteTimeUtc(file, sentinel);
            var stamp = File.GetLastWriteTimeUtc(file);
            var reads = upstream.Reads;
            for (var i = 12; i <= 25; i++) await service.TickAsync(false, default, at.AddMinutes(i));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
            Assert.Equal(reads, upstream.Reads);
            Assert.Equal("session_busy", (await Assert.ThrowsAsync<BrowserPolicyException>(() => service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString()))).Message);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task EndIsAttemptedOnceAndReleasePollingIsBounded()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, ReleaseCompletes = false };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var at = (await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).RequestedAt;
            await service.TickAsync(false, default);
            await service.EndAsync("owner", "conversation");
            for (var i = 1; i <= 30; i++) await service.TickAsync(false, default, at.AddMinutes(i));
            Assert.Equal(1, upstream.Checkins);
            Assert.InRange(upstream.Reads, 1, 10);
            Assert.Equal("Unknown", journal.Read("owner", "conversation")!.State);
            Assert.Equal("release_readback_unverified", journal.Read("owner", "conversation")!.Error);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task OriginalReservationKeyCanCancelAfterTheStartIdArrives()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var key = Guid.NewGuid().ToString();
            await service.StartAsync("owner", "conversation", "pool", "agent", key);
            await service.TickAsync(false, default);
            await service.EndAsync("owner", "conversation", key);
            await service.TickAsync(false, default);
            Assert.Equal(1, upstream.Checkins);
            Assert.Equal(journal.Read("owner", "conversation")!.SessionId, upstream.EndedId);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task EndRejectsAStaleSessionIdInsteadOfEndingAnotherSession()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await service.TickAsync(false, default);
            var row = journal.Read("owner", "conversation")!;
            var error = await Assert.ThrowsAsync<BrowserPolicyException>(() => service.EndAsync("owner", "conversation", Guid.NewGuid().ToString()));
            Assert.Equal("session_identity_mismatch", error.Message);
            Assert.False(journal.Read("owner", "conversation")!.EndRequested);
            await service.EndAsync("owner", "conversation", row.SessionId);
            Assert.True(journal.Read("owner", "conversation")!.EndRequested);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task RecentActivityDefersIdleCheckin()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var at = (await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).RequestedAt;
            await service.TickAsync(false, default);
            journal.Touch("owner", "conversation", at.AddMinutes(14));
            await service.TickAsync(false, default, at.AddMinutes(16));
            Assert.Equal(0, upstream.Checkins);
            await service.TickAsync(false, default, at.AddMinutes(30));
            Assert.Equal(1, upstream.Checkins);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task SlowStartIsNotLiveAndLostResponseNeverDispatchesTwice()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var row = await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            Assert.Equal("Requesting", row.State);
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Starting", journal.Read("owner", "conversation")!.State);
            Assert.True(upstream.SawDurableAttempt);
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Starting", journal.Read("owner", "conversation")!.State);
            upstream.Ready = true;
            await service.TickAsync(false, CancellationToken.None, row.RequestedAt.AddSeconds(10));
            Assert.Equal("Live", journal.Read("owner", "conversation")!.State);
            upstream.Journal = journal;
            await service.EndAsync("owner", "conversation");
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Ended", journal.Read("owner", "conversation")!.State);
            upstream.LoseResponse = true;
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Unknown", journal.Read("owner", "conversation")!.State);
            await service.TickAsync(false, CancellationToken.None);
            await service.TickAsync(true, CancellationToken.None);
            Assert.Equal(2, upstream.Checkouts);
            Assert.Equal("Unknown", journal.Read("owner", "conversation")!.State);
            Assert.Null(journal.Read("owner", "conversation")!.SessionId);
            Assert.Equal("session_busy", (await Assert.ThrowsAsync<BrowserPolicyException>(() => service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString()))).Message);
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CapacityIsNotAnMcpAllocationGate(int capacity)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Available = capacity };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal(1, upstream.Checkouts);
            Assert.Equal("Starting", journal.Read("owner", "conversation")!.State);
        }
        finally { Directory.Delete(path, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutOrRestartChecksInKnownSessionEvenWithCheckoutDisabled(bool restart)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        var upstream = new SessionFixture();
        try
        {
            DateTimeOffset started;
            using (var journal = new CloudSessionJournal(path))
            {
                upstream.Journal = journal;
                var service = new CloudSessionLifecycle(journal, upstream, () => true);
                started = (await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).RequestedAt;
                await service.TickAsync(false, CancellationToken.None);
                if (!restart)
                {
                    await service.TickAsync(false, CancellationToken.None, started.AddMinutes(16));
                    Assert.Equal("Ended", journal.Read("owner", "conversation")!.State);
                }
            }
            if (restart)
            {
                using var reopened = new CloudSessionJournal(path); upstream.Journal = reopened;
                var service = new CloudSessionLifecycle(reopened, upstream, () => false);
                await service.TickAsync(true, CancellationToken.None);
                Assert.Equal("Ended", reopened.Read("owner", "conversation")!.State);
            }
            Assert.Equal(1, upstream.Checkouts); Assert.Equal(1, upstream.Checkins);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task ReleaseAcceptanceWithoutSessionAndCapacityReadbackIsNotEnded()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal, ReleaseCompletes = false };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await service.TickAsync(false, CancellationToken.None);
            await service.EndAsync("owner", "conversation");
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Ending", journal.Read("owner", "conversation")!.State);
            Assert.Equal(0, journal.Read("owner", "conversation")!.Available);
            Assert.Equal("session_busy", (await Assert.ThrowsAsync<BrowserPolicyException>(() => service.StartAsync("other", "other", "pool", "agent", Guid.NewGuid().ToString()))).Message);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task AuthoritativeReleaseDoesNotRequireCapacityReadback()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var lifecycle = new CloudSessionLifecycle(journal, upstream, () => true);
            await lifecycle.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString());
            await lifecycle.TickAsync(false, default);
            upstream.CapacityReadable = false;
            await lifecycle.EndAsync("owner", "conversation");
            await lifecycle.TickAsync(false, default);
            Assert.Equal("Ended", journal.Read("owner", "conversation")!.State);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task DisabledFlagHasNoReceiptAndNoUpstreamEffects()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture();
            var service = new CloudSessionLifecycle(journal, upstream, () => false);
            Assert.Equal("session_checkout_disabled", (await Assert.ThrowsAsync<BrowserPolicyException>(() => service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString()))).Message);
            Assert.Empty(journal.Outstanding()); Assert.Equal(0, upstream.Checkouts);
        }
        finally { Directory.Delete(path, true); }
    }
    internal sealed class SessionFixture : ICloudSessionGateway
    {
        internal int Checkouts, Checkins;
        internal bool Ready, LoseResponse, SawDurableAttempt;
        internal bool ReleaseCompletes = true;
        internal int Available = 1;
        internal bool Gone;
        internal CloudSessionJournal? Journal;
        internal bool CapacityReadable = true;
        public Task<int?> CapacityAsync(string pool, CancellationToken ct) => Task.FromResult<int?>(CapacityReadable ? Available : null);
        internal Task<string>? CheckoutWait;
        public Task<string> CheckoutAsync(CloudSessionReceipt receipt, ICloudSessionStartDispatch dispatch, CancellationToken ct) => dispatch.SendAsync(() =>
        {
            Checkouts++; SawDurableAttempt = Journal?.Read(receipt.Owner, receipt.Conversation)?.Attempted ?? true;
            Available = 0; Gone = false;
            if (LoseResponse) throw new HttpRequestException("Lost checkout response");
            return CheckoutWait ?? Task.FromResult(Guid.NewGuid().ToString());
        });
        internal bool ReadFails;
        internal int Reads;
        public Task<string> ReadAsync(CloudSessionReceipt receipt, CancellationToken ct)
        {
            Reads++; if (ReadFails) throw new HttpRequestException("synthetic read failure");
            return Task.FromResult(Gone ? "Ended" : Ready ? "Live" : "Starting");
        }
        internal string? EndedId;
        public Task CheckinAsync(CloudSessionReceipt receipt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EndedId = receipt.SessionId;
            Assert.Equal("Ending", Journal!.Read(receipt.Owner, receipt.Conversation)!.State);
            Checkins++; if (ReleaseCompletes) { Gone = true; Available = 1; } return Task.CompletedTask;
        }
    }
    [Fact]
    public async Task ConcurrentDistinctStartsReserveOnlyOneAndStorageFailureDispatchesNothing()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture();
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
            {
                try { await service.StartAsync("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString()); return true; }
                catch (BrowserPolicyException ex) { Assert.Equal("session_busy", ex.Message); return false; }
            }));
            Assert.Single(outcomes, x => x);
            Directory.CreateDirectory(Path.Combine(path, "sessions.json.new"));
            await Assert.ThrowsAsync<BrowserPolicyException>(() => service.TickAsync(false, CancellationToken.None));
            Assert.Equal(0, upstream.Checkouts);
            Assert.Equal("session_storage_unavailable", Assert.Throws<BrowserPolicyException>(() => journal.Outstanding()).Message);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task EndedKeyIsNeverReusedForAnotherAllocationAndOtherOwnerCannotEnd()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        try
        {
            using var journal = new CloudSessionJournal(path);
            var upstream = new SessionFixture { Journal = journal };
            var service = new CloudSessionLifecycle(journal, upstream, () => true);
            var key = Guid.NewGuid().ToString();
            await service.StartAsync("owner", "conversation", "pool", "agent", key);
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("no_browser_session", (await Assert.ThrowsAsync<BrowserPolicyException>(() => service.EndAsync("other", "conversation"))).Message);
            Assert.Equal(0, upstream.Checkins);
            await service.EndAsync("owner", "conversation");
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal("Ended", (await service.StartAsync("owner", "conversation", "pool", "agent", key)).State);
            await service.TickAsync(false, CancellationToken.None);
            Assert.Equal(1, upstream.Checkouts);
            Assert.Equal(1, upstream.Checkins);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(path, "sessions.json")));
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public void ReservationSurvivesRestartAndOtherKeysCannotAllocate()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-session-" + Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        try
        {
            using (var journal = new CloudSessionJournal(path))
            {
                var receipt = journal.Reserve("owner", "conversation", "pool", "agent", key);
                Assert.Equal("Requesting", receipt.State);
                Assert.Equal(key, journal.Reserve("owner", "conversation", "pool", "agent", key).Key);
                Assert.Equal("session_busy", Assert.Throws<BrowserPolicyException>(() => journal.Reserve("other", "other", "pool", "agent", Guid.NewGuid().ToString())).Message);
                Assert.Throws<BrowserPolicyException>(() => journal.Reserve("owner", "different", "pool", "agent", key));
                Assert.Throws<IOException>(() => new CloudSessionJournal(path));
            }
            using var reopened = new CloudSessionJournal(path);
            Assert.Equal(key, reopened.Read("owner", "conversation")!.Key);
            Assert.Equal("Requesting", reopened.Read("owner", "conversation")!.State);
            Assert.Equal("session_busy", Assert.Throws<BrowserPolicyException>(() => reopened.Reserve("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString())).Message);
        }
        finally { Directory.Delete(path, true); }
    }
}
