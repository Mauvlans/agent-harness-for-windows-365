using System.Text.Json;
namespace AgentHarness.Frontend;

internal sealed record CloudSessionReceipt(string Owner, string Conversation, string Pool, string AgentUser, string Key,
    string State, DateTimeOffset RequestedAt, DateTimeOffset LastActivityAt, string? SessionId = null,
    bool Attempted = false, bool EndRequested = false, string? Error = null, int? Available = null,
    bool EndAttempted = false, int ReleaseReads = 0, DateTimeOffset? NextReleaseReadAt = null,
    int StatusReads = 0, DateTimeOffset? NextStatusReadAt = null, CloudResponseDiagnostic? ResponseDiagnostic = null, CloudReconcileEvidence? Reconciliation = null, string? RemoteStatus = null, DateTimeOffset? EndAttemptedAt = null, bool HumanControl = false, long ControlEpoch = 0, string[]? HumanCommandKeys = null, bool DesktopUncertain = false, bool NativeViewerBound = false);

/// <summary>Single-replica journal. An exclusive OS lease and flush-before-rename precede every effect.
/// No bearer tokens, connection URLs, or arbitrary upstream payloads are persisted.</summary>
internal sealed class CloudSessionJournal : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly FileStream lease;
    private readonly string file;
    private List<CloudSessionReceipt> rows;
    private bool poisoned;
    private readonly Action<CloudSessionReceipt?, CloudSessionReceipt>? activity;
    internal CloudSessionJournal(string directory, Action<CloudSessionReceipt?, CloudSessionReceipt>? activity = null)
    {
        this.activity = activity;
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Session journal needs an absolute path.");
        for (var p = new DirectoryInfo(directory); p is not null; p = p.Parent)
            if (p.LinkTarget is not null) throw new InvalidOperationException("Session journal symlinks are forbidden.");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        file = Path.Combine(directory, "sessions.json");
        if (new FileInfo(file).LinkTarget is not null || new FileInfo(Path.Combine(directory, "owner.lock")).LinkTarget is not null)
            throw new InvalidOperationException("Session journal symlinks are forbidden.");
        lease = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidOperationException("Session journal capacity exceeded.");
            rows = File.Exists(file) ? JsonSerializer.Deserialize<List<CloudSessionReceipt>>(File.ReadAllBytes(file), Json) ?? throw new InvalidOperationException("Invalid session journal.") : [];
            if (rows.Count > 1000 || rows.Select(r => r.Key).Distinct().Count() != rows.Count || rows.Any(r => !ValidKey(r.Key) || !States.Contains(r.State)))
                throw new InvalidOperationException("Invalid session journal.");
            Save(rows);
        }
        catch { lease.Dispose(); throw; }
    }
    internal static bool Terminal(string state) => state is "Ended" or "Ended-NotAllocated" or "Ended-Released";
    private static readonly string[] States = ["Requesting", "Starting", "Live", "Ending", "Ended", "Ended-NotAllocated", "Ended-Released", "Unknown"];
    internal static bool ValidSessionId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 512 && !id.Any(char.IsControl);
    internal static bool ValidKey(string key) => Guid.TryParseExact(key, "D", out _) && key[14] == '4' && "89abAB".Contains(key[19]);
    private void Save(List<CloudSessionReceipt> next)
    {
        var temp = file + ".new";
        if (new FileInfo(temp).LinkTarget is not null) throw new IOException("Journal temporary symlink.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (bytes.Length > 4 * 1024 * 1024) throw new IOException("Session journal full.");
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(bytes); stream.Flush(true);
        }
        File.Move(temp, file, true);
    }
    private T Change<T>(Func<List<CloudSessionReceipt>, T> action)
    {
        lock (gate)
        {
            Check(); var next = rows.ToList(); var result = action(next);
            if (next.SequenceEqual(rows)) return result;
            var previous = rows;
            try { Save(next); rows = next; } catch { poisoned = true; throw new BrowserPolicyException(503, "session_storage_unavailable"); }
            // Observability must not change dispatch/release decisions after journal commit.
            foreach (var row in next)
            {
                var old = previous.SingleOrDefault(r => r.Key == row.Key);
                if (old == row) continue;
                try { activity?.Invoke(old, row); } catch { /* Activity reads report storage unavailability. */ }
            }
            return result;
        }
    }
    private void Check() { if (poisoned) throw new BrowserPolicyException(503, "session_storage_unavailable"); }
    internal CloudSessionReceipt Reserve(string owner, string conversation, string pool, string agentUser, string key) => Change(next =>
    {
        if (!ValidKey(key)) throw new BrowserPolicyException(400, "invalid_session_key");
        var old = next.SingleOrDefault(r => r.Key == key);
        if (old is not null)
        {
            if (old.Owner != owner || old.Conversation != conversation || old.Pool != pool || old.AgentUser != agentUser)
                throw new BrowserPolicyException(409, "idempotency_mismatch");
            return old;
        }
        if (next.Any(r => !Terminal(r.State))) throw new BrowserPolicyException(409, "session_busy");
        if (next.Count >= 1000) throw new BrowserPolicyException(429, "session_journal_full");
        var now = DateTimeOffset.UtcNow;
        var row = new CloudSessionReceipt(owner, conversation, pool, agentUser, key, "Requesting", now, now);
        next.Add(row); return row;
    });
    internal CloudSessionReceipt? Read(string owner, string conversation)
    { lock (gate) { Check(); return rows.LastOrDefault(r => r.Owner == owner && r.Conversation == conversation); } }
    internal void Touch(string owner, string conversation, DateTimeOffset? at = null) => Change(next =>
    {
        var index = next.FindLastIndex(r => r.Owner == owner && r.Conversation == conversation && !Terminal(r.State));
        if (index >= 0) next[index] = next[index] with { LastActivityAt = at ?? DateTimeOffset.UtcNow };
        return true;
    });
    internal CloudSessionReceipt RequestEnd(string owner, string conversation, string? expectedId = null) => Change(next =>
    {
        var index = next.FindLastIndex(r => r.Owner == owner && r.Conversation == conversation);
        if (index < 0) throw new BrowserPolicyException(409, "no_browser_session");
        var row = next[index];
        if (expectedId is not null && expectedId != row.Key && expectedId != row.SessionId) throw new BrowserPolicyException(409, "session_identity_mismatch");
        if (!Terminal(row.State)) next[index] = row = row with { EndRequested = true };
        return row;
    });
    internal CloudSessionReceipt[] Outstanding()
    { lock (gate) { Check(); return rows.Where(r => !Terminal(r.State)).ToArray(); } }
    // Serialize the final cancellation decision, durable claim and synchronous send initiation.
    // Preparation (tokens/MCP discovery) runs outside this lock; provider I/O is never awaited here.
    internal Task<T> DispatchStart<T>(string key, Func<bool> enabled, Func<Task<T>> send)
    {
        lock (gate)
        {
            Check();
            var allowed = enabled();
            var row = rows.Single(r => r.Key == key);
            if (row.Attempted) throw new InvalidOperationException("session_start_already_attempted");
            if (row.EndRequested || !allowed || Terminal(row.State))
            {
                if (!Terminal(row.State)) Update(row with { State = "Ended", Error = "cancelled_before_dispatch" });
                throw new CloudSessionStartCancelledException();
            }
            Update(row with { Attempted = true, State = "Requesting", Available = null });
            return send();
        }
    }
    internal CloudSessionReceipt Update(CloudSessionReceipt receipt) => Change(next =>
    {
        var index = next.FindIndex(r => r.Key == receipt.Key);
        if (index < 0) throw new BrowserPolicyException(404, "session_not_found");
        var old = next[index];
        if (old.Owner != receipt.Owner || old.Conversation != receipt.Conversation || old.Pool != receipt.Pool || old.AgentUser != receipt.AgentUser || old.RequestedAt != receipt.RequestedAt ||
            !States.Contains(receipt.State) || (old.SessionId is not null && old.SessionId != receipt.SessionId) || Terminal(old.State) || receipt.State is "Ended-NotAllocated" or "Ended-Released")
            throw new BrowserPolicyException(409, "invalid_session_transition");
        // A provider reply must not overwrite an End/activity decision made during its await.
        receipt = receipt with { EndRequested = old.EndRequested || receipt.EndRequested,
            Attempted = old.Attempted || receipt.Attempted,
            EndAttempted = old.EndAttempted || receipt.EndAttempted,
            EndAttemptedAt = old.EndAttemptedAt ?? (receipt.EndAttempted && !old.EndAttempted ? DateTimeOffset.UtcNow : receipt.EndAttemptedAt),
            LastActivityAt = old.LastActivityAt > receipt.LastActivityAt ? old.LastActivityAt : receipt.LastActivityAt,
            NativeViewerBound = old.NativeViewerBound, HumanControl = old.HumanControl, ControlEpoch = old.ControlEpoch, HumanCommandKeys = old.HumanCommandKeys, DesktopUncertain = old.DesktopUncertain,
            ResponseDiagnostic = old.ResponseDiagnostic ?? receipt.ResponseDiagnostic };
        next[index] = receipt; return receipt;
    });
    internal CloudSessionReceipt ReconcileNotAllocated(string key, CloudReconcileEvidence evidence) => Change(next =>
    {
        var index = next.FindIndex(r => r.Key == key);
        if (index < 0) throw new InvalidOperationException("reconcile_refused");
        var row = next[index];
        if (row.State != "Unknown" || row.SessionId is not null || !row.Attempted ||
            evidence.Source != "graph-pool-sessionUsage" || evidence.Pool != row.Pool || evidence.ActiveSessionsCount != 0 || evidence.AvailableSessionsCount < 0 ||
            evidence.ObservedAt < row.RequestedAt || evidence.ObservedAt > evidence.RecordedAt || evidence.RecordedAt > DateTimeOffset.UtcNow ||
            string.IsNullOrWhiteSpace(evidence.Operator)) throw new InvalidOperationException("reconcile_refused");
        // Only this operator path may create this terminal state. Preserve the attempt/error/ID/key.
        next[index] = row with { State = "Ended-NotAllocated", Reconciliation = evidence };
        return next[index];
    });
    internal CloudSessionReceipt ReconcileReleased(string key, CloudReconcileEvidence evidence) => Change(next =>
    {
        var index = next.FindIndex(r => r.Key == key);
        if (index < 0) throw new InvalidOperationException("reconcile_refused");
        var row = next[index];
        // Old receipts have no timestamp. The operator supplies the exact EndSent activity
        // observation; keep it in evidence, never manufacture a historical dispatch time.
        var endAt = row.EndAttemptedAt ?? evidence.EndAttemptObservedAt;
        if (row.State != "Unknown" || !ValidSessionId(row.SessionId) || !row.Attempted || !row.EndRequested || !row.EndAttempted ||
            endAt is null || endAt < row.RequestedAt || evidence.ObservedAt <= endAt ||
            (row.EndAttemptedAt is not null && evidence.EndAttemptObservedAt != row.EndAttemptedAt) ||
            evidence.Source != "graph-pool-sessionUsage" || evidence.Pool != row.Pool || evidence.ActiveSessionsCount != 0 || evidence.AvailableSessionsCount <= 0 ||
            evidence.ObservedAt > evidence.RecordedAt || evidence.RecordedAt > DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(evidence.Operator))
            throw new InvalidOperationException("reconcile_refused");
        // Authority-backed release, NOT a fictional successful EndSession/readback reply.
        next[index] = row with { State = "Ended-Released", Reconciliation = evidence };
        return next[index];
    });
    internal CloudSessionReceipt ReconcileOwner(CloudSessionReceipt expected,CloudReconcileEvidence evidence,string outcome) => Change(next =>
    {
        var index=next.FindIndex(r=>r.Key==expected.Key);
        if(index<0 || next[index]!=expected || expected.State!="Unknown" || evidence.Operator!=expected.Owner || evidence.Pool!=expected.Pool
            || evidence.SessionId!=expected.SessionId || evidence.ObservedAt<expected.RequestedAt || evidence.ObservedAt>evidence.RecordedAt || evidence.RecordedAt>DateTimeOffset.UtcNow
            || DateTimeOffset.UtcNow-evidence.ObservedAt>TimeSpan.FromMinutes(1)) throw new BrowserPolicyException(409,"recovery_evidence_invalid");
        var graph=evidence.Source=="graph-pool-sessionUsage" && evidence.ActiveSessionsCount==0 && evidence.AvailableSessionsCount>0;
        var mcp=evidence.Source=="mcp-exact-session" && evidence.RemoteStatus is "Released" or "Ended";
        if(!CloudSessionRecovery.Eligible(expected,new(evidence.Source,outcome,evidence.ObservedAt)) || !(graph || mcp)) throw new BrowserPolicyException(409,"recovery_evidence_invalid");
        next[index]=expected with { State=outcome=="Released"?"Ended-Released":"Ended-NotAllocated",Reconciliation=evidence };
        return next[index];
    });
    private readonly Dictionary<string, Task> desktopFlights = new();
    internal bool DesktopIdle(string key) { lock (gate) { return !desktopFlights.ContainsKey(key) && !rows.Single(r => r.Key == key).DesktopUncertain; } }
    internal Task DesktopFlight(string key) { lock (gate) { return desktopFlights.GetValueOrDefault(key) ?? Task.CompletedTask; } }
    internal CloudSessionReceipt SetControl(string owner, string conversation, string expected, bool human) => Change(next =>
    {
        var index = next.FindLastIndex(r => r.Owner == owner && r.Conversation == conversation);
        if (index < 0) throw new BrowserPolicyException(409, "no_browser_session");
        var row = next[index];
        if (row.SessionId != expected) throw new BrowserPolicyException(409, "session_identity_mismatch");
        if (!CloudSessionFrames.Watchable(row)) throw new BrowserPolicyException(409, "session_not_live");
        if (!human && row.NativeViewerBound) throw new BrowserPolicyException(409, "native_release_ack_required");
        if (!human && (desktopFlights.ContainsKey(row.Key) || row.DesktopUncertain)) throw new BrowserPolicyException(409, "control_draining");
        if (row.HumanControl != human) next[index] = row = row with { HumanControl = human, ControlEpoch = checked(row.ControlEpoch + 1) };
        return row;
    });
    internal CloudSessionReceipt BindNative(string owner, string conversation, string session, long epoch, bool recovery = false) => NativeChange(owner, conversation, session, epoch, recovery ? "recover-bind" : "bind");
    internal CloudSessionReceipt ReconnectNative(string owner, string conversation, string session, long epoch) => NativeChange(owner, conversation, session, epoch, "reconnect");
    internal CloudSessionReceipt ReturnNative(string owner, string conversation, string session, long epoch) => NativeChange(owner, conversation, session, epoch, "return");
    internal CloudSessionReceipt UnbindNative(string owner, string conversation, string session, long epoch) => NativeChange(owner, conversation, session, epoch, "unbind");
    private CloudSessionReceipt NativeChange(string owner, string conversation, string session, long epoch, string action) => Change(next =>
    {
        var index = next.FindLastIndex(r => r.Owner == owner && r.Conversation == conversation);
        if (index < 0) throw new BrowserPolicyException(409, "no_browser_session");
        var row = next[index];
        if (!CloudSessionFrames.Watchable(row) || row.SessionId != session || row.ControlEpoch != epoch) throw new BrowserPolicyException(409, "viewer_epoch_changed");
        if (action is "bind" or "recover-bind")
        {
            if (action == "bind" && (row.HumanControl || row.NativeViewerBound) || action == "recover-bind" && !row.HumanControl) throw new BrowserPolicyException(409, "viewer_already_bound_or_human_end_session");
            row = row with { NativeViewerBound = true };
        }
        else if (action == "reconnect")
        {
            // Replace only the owned saved viewer, never allocate. All old ACKs/turns
            // lose their epoch; even a view-only replacement stays paused until release.
            row = row with { HumanControl = true, NativeViewerBound = true, ControlEpoch = checked(row.ControlEpoch + 1) };
        }
        else if (action == "return")
        {
            if (!row.NativeViewerBound || !row.HumanControl || desktopFlights.ContainsKey(row.Key) || row.DesktopUncertain) throw new BrowserPolicyException(409, "native_release_ack_required");
            row = row with { HumanControl = false, ControlEpoch = checked(row.ControlEpoch + 1) };
        }
        else if (!row.HumanControl) row = row with { NativeViewerBound = false };
        // Stop/expiry in human mode keeps the durable pause until acknowledged native recovery or End.
        next[index] = row; return row;
    });
    internal Task<T> DispatchDesktop<T>(CloudSessionReceipt bound, bool human, string? commandKey, Func<Task<T>> send, bool observationOnly = false)
    {
        lock (gate)
        {
            Check(); var row = rows.Single(r => r.Key == bound.Key);
            if ((row.DesktopUncertain && !observationOnly) || !CloudSessionFrames.Watchable(row) || row.SessionId != bound.SessionId || row.ControlEpoch != bound.ControlEpoch || row.HumanControl != human)
                throw new BrowserPolicyException(409, "desktop_control_changed");
            if (desktopFlights.ContainsKey(row.Key)) throw new BrowserPolicyException(409, "desktop_busy");
            if (human)
            {
                if (commandKey is null || !ValidKey(commandKey)) throw new BrowserPolicyException(400, "invalid_command_key");
                var keys = row.HumanCommandKeys ?? [];
                if (keys.Contains(commandKey)) throw new BrowserPolicyException(409, "command_already_attempted");
                if (keys.Length >= 200) throw new BrowserPolicyException(429, "command_capacity");
                Change(next => { var i = next.FindIndex(r => r.Key == row.Key); next[i] = next[i] with { HumanCommandKeys = [..keys, commandKey] }; return true; });
            }
            if (!observationOnly) Change(next => { var i = next.FindIndex(r => r.Key == row.Key); next[i] = next[i] with { DesktopUncertain = true }; return true; });
            // Register before initiating I/O; Take cannot acknowledge until this exact task settles.
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            desktopFlights[row.Key] = completion.Task;
            async Task<T> Finish()
            {
                try { var result = await send(); if (!observationOnly) Change(next => { var i = next.FindIndex(r => r.Key == row.Key); next[i] = next[i] with { DesktopUncertain = false }; return true; }); return result; }
                finally { lock (gate) { desktopFlights.Remove(row.Key); completion.SetResult(); } }
            }
            return Finish();
        }
    }
    public void Dispose() => lease.Dispose();
}
