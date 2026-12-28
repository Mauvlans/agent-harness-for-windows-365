using System.Text.Json;

namespace AgentHarness.Frontend;

internal sealed class BrowserPolicyException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
}
internal sealed record BrowserMessage(string Id, string Role, string Text);
internal sealed record BrowserReceipt(string TurnId, string ClientRequestId);
internal sealed class BrowserTurn
{
    public string Id { get; set; } = "";
    public string ClientRequestId { get; set; } = "";
    public string Text { get; set; } = "";
    public string Status { get; set; } = "accepted";
    public string? SessionKey { get; set; }
    public long ControlEpoch { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
}
internal sealed class BrowserConversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Owner { get; set; } = "";
    public long Sequence { get; set; } = 1;
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public List<BrowserMessage> Messages { get; set; } = [];
    public List<BrowserTurn> Turns { get; set; } = [];
    public long ActivitySequence { get; set; }
    public List<StudioActivity> Activity { get; set; } = [];
    public BrowserTurn? Turn => Turns.LastOrDefault();
}
internal sealed class BrowserState
{
    public int Version { get; set; } = 1;
    public List<BrowserConversation> Conversations { get; set; } = [];
}

/// <summary>Single-replica local-disk pilot store. Exclusive process lease, flush-before-rename,
/// acceptance before effects, bounded retention (refuse at cap, never forget an idempotency key).
/// No tokens, tool payloads, screenshots or session allocation state are written here.</summary>
internal sealed class BrowserTurnStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly FileStream lease;
    private readonly string file;
    private BrowserState state;
    private bool poisoned;
    private bool activityUnavailable;
    private readonly int maxBytes;
    private const int TurnReservationBytes = 320000; // worst-case JSON escaping of 8K input (twice) + 32K reply + metadata
    private const int RecoveryReserveBytes = 65536;

    public BrowserTurnStore(string directory, int maxBytes = 64 * 1024 * 1024)
    {
        this.maxBytes = maxBytes;
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Chat state requires an absolute path.");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        lease = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        file = Path.Combine(directory, "turns.json");
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length > 64 * 1024 * 1024) throw new InvalidOperationException("Chat state cap exceeded.");
            state = File.Exists(file) ? JsonSerializer.Deserialize<BrowserState>(File.ReadAllText(file), Json) ?? throw new InvalidOperationException("Invalid chat state.") : new();
            if (state.Version != 1) throw new InvalidOperationException("Unsupported chat state.");
            // Never replay accepted/running model or tool work after a crash.
            foreach (var c in state.Conversations)
                foreach (var turn in c.Turns.Where(t => t.Status is "accepted" or "running"))
                {
                    turn.Status = "failed";
                    c.Messages.Add(new(Guid.NewGuid().ToString(), "service", "The previous turn was interrupted. It was not replayed. Desktop effects may have occurred; inspect the saved session before giving a new instruction."));
                    Touch(c);
                }
            Persist(state);
        }
        catch { lease.Dispose(); throw; }
    }
    private static void Touch(BrowserConversation c) { c.Sequence++; c.OccurredAt = DateTimeOffset.UtcNow; }
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Json), Json)!;
    private static BrowserConversation Owned(BrowserState s, string owner, string id) =>
        s.Conversations.SingleOrDefault(c => c.Owner == owner && c.Id == id) ?? throw new BrowserPolicyException(404, "conversation_not_found");
    private T Change<T>(Func<BrowserState, T> action)
    {
        lock (gate)
        {
            if (poisoned) throw new BrowserPolicyException(503, "chat_storage_unavailable");
            var next = Copy(state);
            var result = action(next);
            try { Persist(next); state = next; }
            catch (BrowserPolicyException) { throw; }
            catch { poisoned = true; throw new BrowserPolicyException(503, "chat_storage_unavailable"); }
            return result;
        }
    }
    private void Persist(BrowserState next)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (bytes.Length > maxBytes) throw new BrowserPolicyException(507, "storage_capacity");
        var temp = file + ".new";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(bytes); stream.Flush(flushToDisk: true);
        }
        File.Move(temp, file, overwrite: true);
    }
    internal string Conversation(string owner)
    {
        lock (gate)
        {
            if (poisoned) throw new BrowserPolicyException(503, "chat_storage_unavailable");
            var existing = state.Conversations.SingleOrDefault(c => c.Owner == owner);
            if (existing is not null) return existing.Id;
            // Retain the same write transaction for creation; never duplicate an owner.
            return Change(s =>
            {
                if (s.Conversations.Count >= 100) throw new BrowserPolicyException(429, "conversation_capacity");
                var c = new BrowserConversation { Owner = owner }; s.Conversations.Add(c); return c.Id;
            });
        }
    }
    internal BrowserConversation Read(string owner, string id)
    {
        lock (gate)
        {
            if (poisoned) throw new BrowserPolicyException(503, "chat_storage_unavailable");
            return Copy(Owned(state, owner, id));
        }
    }
    // A rolling append-only suffix; existing entries are never edited. Sequence survives eviction/restart.
    internal Action<string, string, ActivityKind, DateTimeOffset>? RecordingActivity { get; set; }
    private void AppendActivity(BrowserConversation c, ActivityKind kind, string? detail = null, int? code = null)
    {
        c.Activity.Add(ActivityProjection.Create(++c.ActivitySequence, kind, detail, code));
        try { RecordingActivity?.Invoke(c.Owner, c.Id, kind, c.Activity[^1].OccurredAt); } catch { /* Recording is not chat authority. */ }
        if (c.Activity.Count > 200) c.Activity.RemoveRange(0, c.Activity.Count - 200);
    }
    internal void RecordActivity(string owner, string id, ActivityKind kind, string? detail = null, int? code = null)
    {
        lock (gate)
        {
            try { Change(s => { AppendActivity(Owned(s, owner, id), kind, detail, code); return true; }); }
            catch (BrowserPolicyException ex) when (ex.Status is 503 or 507) { activityUnavailable = true; throw; }
        }
    }
    internal void RecordToolFailure(string owner, string id, BrowserToolFailure failure)
    {
        lock (gate)
        {
            Change(s => {
                var c = Owned(s, owner, id);
                var entry = ActivityProjection.Create(++c.ActivitySequence, ActivityKind.DesktopToolFailed) with {
                    Level = "error", Detail = failure.Tool == "list_w365_tools" || CloudDesktop.Allowed.Contains(failure.Tool) ? failure.Tool : "unadvertised_tool",
                    Category = "desktop_" + (Enum.IsDefined(failure.Category) ? failure.Category.ToString().ToLowerInvariant() : "unknown"),
                    ErrorCode = failure.Code,
                    NextStep = "Do not replay an uncertain action. Review the saved session and control state." };
                c.Activity.Add(entry);
                try { RecordingActivity?.Invoke(c.Owner, c.Id, ActivityKind.DesktopToolFailed, entry.OccurredAt); } catch { /* Recording cannot change tool outcome. */ }
                if (c.Activity.Count > 200) c.Activity.RemoveRange(0, c.Activity.Count - 200);
                return true;
            });
        }
    }
    internal StudioActivity[] ReadActivity(string owner, string id)
    {
        lock (gate)
        {
            if (activityUnavailable) throw new BrowserPolicyException(503, "activity_unavailable");
            if (poisoned) throw new BrowserPolicyException(503, "chat_storage_unavailable");
            // Entries are immutable records; do not clone every historical turn just to read activity.
            return Owned(state, owner, id).Activity.ToArray();
        }
    }
    internal object Snapshot(string owner, string id, object? session = null)
    {
        var c = Read(owner, id);
        return new
        {
            c.Id, c.Sequence, c.OccurredAt, transportReady = true,
            canSend = c.Turn?.Status is not ("accepted" or "running"), viewerReady = session is not null,
            session, c.Messages,
            turn = c.Turn is null ? null : new { c.Turn.Id, c.Turn.Status },
            submissions = c.Turns.Select(t => new { t.ClientRequestId, status = "accepted" }),
            activity = c.Activity
        };
    }
    internal BrowserReceipt Accept(string owner, string id, string key, string text, CloudSessionReceipt? session = null) => Change(s =>
    {
        if (!Guid.TryParseExact(key, "D", out _) || string.IsNullOrWhiteSpace(text) || text.Length > 8000)
            throw new BrowserPolicyException(400, "invalid_turn");
        var c = Owned(s, owner, id);
        var old = c.Turns.SingleOrDefault(t => t.ClientRequestId == key);
        if (old is not null)
        {
            if (old.Text != text) throw new BrowserPolicyException(409, "idempotency_mismatch");
            return new BrowserReceipt(old.Id, key);
        }
        if (session is not null && (session.Owner != owner || session.Conversation != id)) throw new BrowserPolicyException(409, "session_owner_mismatch");
        if (c.Turn?.Status is "accepted" or "running") throw new BrowserPolicyException(409, "turn_in_progress");
        var outstanding = s.Conversations.Count(x => x.Turn?.Status is "accepted" or "running");
        if ((long)JsonSerializer.SerializeToUtf8Bytes(s, Json).Length + (outstanding + 1L) * TurnReservationBytes > maxBytes - RecoveryReserveBytes)
            throw new BrowserPolicyException(429, "storage_capacity");
        var now = DateTimeOffset.UtcNow;
        if (c.Turns.Count >= 1000 || c.Turns.Count(t => t.AcceptedAt > now.AddDays(-1)) >= 100 || c.Turns.Count(t => t.AcceptedAt > now.AddMinutes(-10)) >= 20)
            throw new BrowserPolicyException(429, "turn_rate_limit");
        var turn = new BrowserTurn { Id = Guid.NewGuid().ToString(), ClientRequestId = key, Text = text, AcceptedAt = now, SessionKey = session?.Key, ControlEpoch = session?.ControlEpoch ?? 0 };
        c.Turns.Add(turn); c.Messages.Add(new(turn.Id, "user", text)); Touch(c);
        AppendActivity(c, ActivityKind.ChatAccepted);
        return new BrowserReceipt(turn.Id, key);
    });
    internal (string Owner, string Id, BrowserTurn Turn)[] Pending()
    {
        lock (gate) return state.Conversations.Where(c => c.Turn?.Status == "accepted").Select(c => (c.Owner, c.Id, Copy(c.Turn!))).ToArray();
    }
    internal void Update(string owner, string id, string turnId, string status, string? delta = null, string? failureCategory = null) => Change(s =>
    {
        var c = Owned(s, owner, id);
        if (c.Turn?.Id != turnId || c.Turn.Status is not ("accepted" or "running")) throw new BrowserPolicyException(409, "stale_turn");
        if (c.Turn.Status != status)
            AppendActivity(c, status switch { "running" => ActivityKind.ChatStarted, "completed" => ActivityKind.ModelDone, _ => ActivityKind.ChatFailed }, status == "failed" ? failureCategory : null);
        c.Turn.Status = status;
        if (delta is not null)
        {
            var messageId = turnId + "-reply";
            var old = c.Messages.SingleOrDefault(m => m.Id == messageId);
            var output = (old?.Text ?? "") + delta;
            if (output.Length > 32000) throw new BrowserPolicyException(502, "reply_too_large");
            if (old is not null) c.Messages.Remove(old);
            c.Messages.Add(new(messageId, "assistant", output));
        }
        if (status == "failed") c.Messages.Add(new(turnId + "-error", "service", "Turn failed or timed out. Any partial reply is incomplete. Desktop effects may have occurred; inspect the saved session. Reconnect reads the receipt; it does not replay the turn."));
        Touch(c); return true;
    });
    public void Dispose() => lease.Dispose();
}
