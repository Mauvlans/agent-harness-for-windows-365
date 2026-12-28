namespace AgentHarness.Frontend;

internal interface ICloudSessionStartDispatch
{
    Task<T> SendAsync<T>(Func<Task<T>> send);
    void Connected() { }
}
internal sealed class CloudSessionStartCancelledException : Exception;
internal sealed class CloudSessionStartDispatch(CloudSessionJournal journal, string key, Func<bool> enabled, Action? connected = null) : ICloudSessionStartDispatch
{
    public Task<T> SendAsync<T>(Func<Task<T>> send) => journal.DispatchStart(key, enabled, send);
    public void Connected() => connected?.Invoke();
}

/// <summary>Contract boundary: implementations must pin tenant/pool/user and verify exact session ownership.
/// Capacity null means Unknown. Read Ended must be authoritative release, never EndSession acceptance.</summary>
internal interface ICloudSessionGateway
{
    Task<int?> CapacityAsync(string pool, CancellationToken ct);
    Task<string> CheckoutAsync(CloudSessionReceipt receipt, ICloudSessionStartDispatch dispatch, CancellationToken ct);
    Task<string> ReadAsync(CloudSessionReceipt receipt, CancellationToken ct);
    Task CheckinAsync(CloudSessionReceipt receipt, CancellationToken ct);
    // Live tools/list currently has no list-sessions tool. Null keeps the receipt blocking.
    Task<string?> ReconcileAsync(CloudSessionReceipt receipt, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>Safe pilot lifecycle. No blind checkout replay after an ambiguous response.
/// The MCP provider boundary never guesses recovery/list/release contracts.</summary>
internal sealed class CloudSessionLifecycle(CloudSessionJournal journal, ICloudSessionGateway gateway, Func<bool> enabled, Action<CloudSessionReceipt, ActivityKind>? activity = null, Func<CloudSessionReceipt, TimeSpan>? idleTimeout = null, Func<CloudSessionReceipt, bool>? isBusy = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    // Called while hosted services are constructed, before HTTP starts accepting reservations.
    internal void RecoverExisting()
    {
        foreach (var row in journal.Outstanding()) journal.Update(row with { EndRequested = true });
    }
    internal Task<CloudSessionReceipt> StartAsync(string owner, string conversation, string pool, string agentUser, string key)
    {
        if (!enabled()) throw new BrowserPolicyException(423, "session_checkout_disabled");
        return Task.FromResult(journal.Reserve(owner, conversation, pool, agentUser, key));
    }
    internal Task<CloudSessionReceipt> EndAsync(string owner, string conversation, string? expectedId = null) =>
        Task.FromResult(journal.RequestEnd(owner, conversation, expectedId));
    internal async Task TickAsync(bool recovering, CancellationToken ct, DateTimeOffset? observedAt = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = observedAt ?? DateTimeOffset.UtcNow;
            foreach (var original in journal.Outstanding())
            {
                var row = original;
                if (isBusy?.Invoke(row) == true) { journal.Touch(row.Owner, row.Conversation, now); row = journal.Read(row.Owner, row.Conversation)!; }
                if (recovering || now - row.LastActivityAt >= (idleTimeout?.Invoke(row) ?? TimeSpan.FromMinutes(15)))
                    row = journal.Update(row with { EndRequested = true });
                // A never-dispatched request may be cancelled safely, including restart/flag OFF.
                if (!row.Attempted && (row.EndRequested || !enabled()))
                { journal.Update(row with { State = "Ended", Error = "cancelled_before_dispatch" }); continue; }
                try
                {
                    if (!row.Attempted)
                    {
                        // The transport claims once, immediately at CallToolAsync, after preparation.
                        activity?.Invoke(row, ActivityKind.McpConnecting);
                        var id = await gateway.CheckoutAsync(row, new CloudSessionStartDispatch(journal, row.Key, enabled, () => activity?.Invoke(row, ActivityKind.McpConnected)), ct);
                        if (!CloudSessionJournal.ValidSessionId(id)) throw new InvalidOperationException("Invalid session identity.");
                        row = journal.Update(row with { SessionId = id, State = "Starting", Error = null, Available = null });
                        if (!row.EndRequested) continue;
                    }
                    if (row.SessionId is null)
                    {
                        var reconciled = await gateway.ReconcileAsync(row, ct);
                        if (reconciled is null)
                        {
                            journal.Update(row with { State = "Unknown", Error = "checkout_outcome_unknown", Available = null }); continue;
                        }
                        if (!CloudSessionJournal.ValidSessionId(reconciled)) throw new InvalidOperationException("Invalid reconciled session.");
                        row = journal.Update(row with { SessionId = reconciled, State = "Starting" });
                    }
                    if (row.EndRequested)
                    {
                        if (row.ReleaseReads >= 10)
                        { journal.Update(row with { State = "Unknown", Error = "release_readback_unverified" }); continue; }
                        if (row.NextReleaseReadAt is { } next && now < next) continue;
                        if (!row.EndAttempted)
                        {
                            row = journal.Update(row with { State = "Ending", Error = null, EndAttempted = true });
                            // A late Start reply must still be ended when its tick/host token expired.
                            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                            await gateway.CheckinAsync(row, cleanup.Token);
                        }
                        // Persist a bounded read budget before calling the service, including error paths.
                        var reads = row.ReleaseReads + 1;
                        row = journal.Update(row with { ReleaseReads = reads, NextReleaseReadAt = now.AddSeconds(Math.Min(60, 5 * Math.Pow(2, reads - 1))) });
                    }
                    if (!row.EndRequested)
                    {
                        if (row.NextStatusReadAt is { } nextStatus && now < nextStatus) continue;
                        var reads = Math.Min(5, row.StatusReads + 1);
                        row = journal.Update(row with { StatusReads = reads,
                            NextStatusReadAt = now.AddSeconds(Math.Min(60, 5 * Math.Pow(2, reads - 1))) });
                    }
                    var remote = await gateway.ReadAsync(row, ct);
                    var capacity = await gateway.CapacityAsync(row.Pool, ct);
                    var state = remote == "Ended" ? "Ended" :
                        row.EndRequested ? "Ending" : remote is "Live" or "Starting" ? remote : "Unknown";
                    journal.Update(row with { State = state, Available = capacity, Error = state == "Unknown" ? "session_readback_unknown" : null,
                        RemoteStatus = McpCloudSessionGateway.LastRemoteStatus });
                }
                catch (CloudSessionStartCancelledException) { /* Terminal, provably never sent. */ }
                catch (Exception ex)
                {
                    // Never persist/log upstream text, tool bodies, URLs or identity errors.
                    // Storage failure poisons the journal; no subsequent effect is dispatched.
                    journal.Update(row with { State = "Unknown", Error = "session_upstream_unknown", Available = null,
                        ResponseDiagnostic = (ex as CloudSessionOutcomeException)?.Diagnostic });
                }
            }
        }
        finally { gate.Release(); }
    }
}
