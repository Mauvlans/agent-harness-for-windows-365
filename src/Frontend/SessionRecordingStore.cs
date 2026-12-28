using System.Text.Json;
namespace AgentHarness.Frontend;

internal sealed record RecordingEvent(DateTimeOffset At, string Kind, string Caption);
internal sealed record RecordingFrame(DateTimeOffset At, string File);
internal sealed class RecordingManifest
{
    public string Id { get; set; } = "";
    public string Directory { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Conversation { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool On { get; set; } = true;
    public bool Ended { get; set; }
    public int CaptureEpoch { get; set; }
    public int Version { get; set; }
    public int AssembledVersion { get; set; } = -1;
    public List<RecordingEvent> Events { get; set; } = [];
    public List<RecordingFrame> Frames { get; set; } = [];
}

// Host-local, single-replica durable recording state. Only closed-vocabulary captions enter the export.
internal sealed class SessionRecordingStore
{
    private readonly object gate = new();
    private readonly string root;
    private readonly IConfiguration config;
    private readonly Dictionary<string, RecordingManifest> rows = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal string? Warning { get; private set; }
    internal SessionRecordingStore(string root, IConfiguration config)
    {
        this.root = root; this.config = config;
        try
        {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Recording path must be absolute.");
        SafePath(root); Directory.CreateDirectory(root); Protect(root, true);
        foreach (var dir in System.IO.Directory.GetDirectories(root))
        {
            SafePath(dir);
            var file = Path.Combine(dir, "manifest.json"); SafePath(file);
            if (!File.Exists(file)) continue;
            var row = JsonSerializer.Deserialize<RecordingManifest>(File.ReadAllBytes(file), Json) ?? throw new InvalidOperationException("Invalid recording manifest.");
            if (!CloudSessionJournal.ValidKey(row.Id) || row.Directory != Path.GetFileName(dir) || !SafeName(row.Directory) || row.Frames.Any(f => !System.Text.RegularExpressions.Regex.IsMatch(f.File, "^frame-[0-9]{8}\\.png$")))
                throw new InvalidOperationException("Invalid recording manifest.");
            rows.Add(row.Id, row);
            if (!row.Ended)
            {
                var now = DateTimeOffset.UtcNow;
                var from = row.Frames.LastOrDefault()?.At.AddSeconds(4) ?? row.UpdatedAt;
                row.Events.Add(new(from < now ? from : now, "recording_gap", "Server restart - capture gap"));
                row.Version++; Save(row);
            }
        }
        }
        catch { storageFailed = true; Warning = "Recording storage unavailable; capture stopped. Operator must repair unreadable/corrupt recording storage; retention cannot manage unreadable directories."; }
    }
    private static bool SafeName(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z0-9_-]{1,128}$");
    internal static void SafePath(string path)
    {
        for (var p = new FileInfo(path); p is not null; p = p.Directory is {} d ? new FileInfo(d.FullName) : null)
            if (p.LinkTarget is not null) throw new IOException("Recording symlinks forbidden.");
    }
    internal static void Protect(string path, bool directory = false)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | (directory ? UnixFileMode.UserExecute : 0));
    }
    private string Dir(RecordingManifest row) => Path.Combine(root, row.Directory);
    private bool storageFailed;
    private void Save(RecordingManifest row)
    {
        try
        {
            if (storageFailed) throw new IOException("recording_storage_failed");
            var dir = Dir(row); SafePath(dir); Directory.CreateDirectory(dir); Protect(dir, true);
            Write(Path.Combine(dir, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(row, Json));
            Write(Path.Combine(dir, "timeline.json"), JsonSerializer.SerializeToUtf8Bytes(new { format = "studio-screenshot-recording-v1", startedAt = row.StartedAt, ended = row.Ended, events = row.Events, frames = row.Frames.Select(f => new { f.At }) }, Json));
        }
        catch
        {
            storageFailed = true; Warning = "Recording storage unavailable; recording stopped. Session remains active.";
            throw new BrowserPolicyException(503, "recording_storage_unavailable");
        }
    }
    internal static void Write(string file, byte[] bytes)
    {
        SafePath(file); SafePath(file + ".new");
        using (var stream = new FileStream(file + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        { Protect(file + ".new"); stream.Write(bytes); stream.Flush(true); }
        File.Move(file + ".new", file, true);
    }
    internal void Ensure(CloudSessionReceipt session)
    {
        lock (gate)
        {
            if (!CloudSessions.Enabled(config) || !CloudSessionFrames.Watchable(session)) return;
            if (storageFailed) throw new BrowserPolicyException(503, "recording_storage_unavailable");
            if (rows.ContainsKey(session.Key)) return;
            var now = DateTimeOffset.UtcNow;
            var row = new RecordingManifest { Id = session.Key, Directory = SafeName(session.SessionId!) ? session.SessionId! : session.Key, Owner = session.Owner, Conversation = session.Conversation, StartedAt = now, UpdatedAt = now };
            if (Directory.Exists(Dir(row))) { storageFailed = true; Warning = "Recording storage unavailable; recording stopped. Session remains active."; throw new BrowserPolicyException(503, "recording_storage_unavailable"); }
            row.Events.Add(new(now, "recording_on", "Recording started")); Save(row); rows.Add(row.Id, row); Warning = null;
        }
    }
    internal (bool On, bool Ended) Status(string id)
    { lock (gate) return rows.TryGetValue(id, out var row) ? (row.On && !storageFailed, row.Ended) : (false, false); }
    private RecordingManifest Owned(string owner, string id)
    {
        if (!CloudSessionJournal.ValidKey(id) || !rows.TryGetValue(id, out var row) || row.Owner != owner) throw new BrowserPolicyException(404, "recording_not_found");
        return row;
    }
    internal void Toggle(string owner, string id, bool on)
    {
        lock (gate)
        {
            var row = Owned(owner, id);
            if (storageFailed) throw new BrowserPolicyException(503, "recording_storage_unavailable");
            if (on && (!CloudSessions.Enabled(config) || row.Ended)) throw new BrowserPolicyException(409, "recording_not_live");
            if (row.On == on) return;
            row.On = on; row.UpdatedAt = DateTimeOffset.UtcNow; row.Version++; row.CaptureEpoch++;
            row.Events.Add(new(row.UpdatedAt, on ? "recording_on" : "recording_off", on ? "Recording resumed" : "Recording paused - gap")); Save(row);
        }
    }
    internal void End(string id)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(id, out var row) || row.Ended) return;
            row.On = false; row.Ended = true; row.UpdatedAt = DateTimeOffset.UtcNow; row.Version++; row.CaptureEpoch++;
            row.Events.Add(new(row.UpdatedAt, "recording_end", "Session recording ended")); Save(row);
        }
    }
    internal void Observe(string owner, string conversation, ActivityKind kind, DateTimeOffset at)
    {
        lock (gate)
        {
            var row = rows.Values.Where(r => r.Owner == owner && r.Conversation == conversation).OrderBy(r => r.StartedAt).LastOrDefault();
            if (row?.Ended == true && kind is not (ActivityKind.SessionEnded or ActivityKind.EndRequested or ActivityKind.EndSent or ActivityKind.ReleaseRead)) return;
            if (row is null) return;
            // Drop all details, errors, tool arguments, input contents, tokens and URLs.
            var caption = kind == ActivityKind.HumanInput ? "Presenter input: typed text (content omitted)" : ActivityProjection.Create(0, kind).Text;
            row.Events.Add(new(at, kind.ToString(), caption)); if (row.On || row.Ended) row.Version++;
            if (row.Events.Count > 20000) { Warning = "Recording timeline limit reached; recording stopped."; End(row.Id); return; }
            Save(row);
        }
    }
    internal void Gap(string id)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(id, out var row) || !row.On || row.Events.LastOrDefault()?.Kind == "recording_gap") return;
            row.UpdatedAt = DateTimeOffset.UtcNow; row.Version++;
            row.Events.Add(new(row.UpdatedAt, "recording_gap", "Screenshot unavailable or agent busy - gap")); Save(row);
        }
    }
    internal bool AddFrame(string id, byte[] png, DateTimeOffset at, int expectedEpoch)
    {
        lock (gate)
        {
            if (storageFailed || !CloudSessions.Enabled(config) || !rows.TryGetValue(id, out var row) || !row.On || row.Ended || row.CaptureEpoch != expectedEpoch) return false;
            if (row.Frames.LastOrDefault() is {} previous && (at - previous.At).TotalSeconds > 6)
                row.Events.Add(new(previous.At.AddSeconds(4), "recording_gap", "Capture delay - gap"));
            var file = $"frame-{row.Frames.Count:00000000}.png";
            Write(Path.Combine(Dir(row), file), png); row.Frames.Add(new(at, file)); row.UpdatedAt = at; row.Version++; Save(row);
            return true;
        }
    }
    internal RecordingManifest? CaptureState(string id)
    { lock (gate) { if (!rows.TryGetValue(id, out var row)) return null; var copy = Clone(row); copy.On &= !storageFailed; return copy; } }
    private static RecordingManifest Clone(RecordingManifest row) => JsonSerializer.Deserialize<RecordingManifest>(JsonSerializer.SerializeToUtf8Bytes(row, Json), Json)!;
    internal object[] List(string owner)
    {
        (string Id, string Directory, DateTimeOffset Started, DateTimeOffset Updated, bool On, bool Ended, int Version, int Assembled, int Frames)[] snapshot;
        lock (gate) snapshot = rows.Values.Where(r => r.Owner == owner).OrderByDescending(r => r.StartedAt)
            .Select(r => (r.Id, Dir(r), r.StartedAt, r.UpdatedAt, r.On && !storageFailed, r.Ended, r.Version, r.AssembledVersion, r.Frames.Count)).ToArray();
        return snapshot.Select(r => {
            long bytes; try { bytes = Size(r.Directory); } catch (IOException) { bytes = 0; }
            return (object)new { r.Id, startedAt = r.Started, durationSeconds = Math.Max(0, (r.Updated - r.Started).TotalSeconds), sizeBytes = bytes,
                on = r.On, ended = r.Ended, mp4Ready = File.Exists(Path.Combine(r.Directory, "recording.mp4")), assembling = !r.On && r.Assembled != r.Version, frameCount = r.Frames };
        }).ToArray();
    }
    private static long Size(string dir) => System.IO.Directory.EnumerateFiles(dir).Sum(f => { SafePath(f); return new FileInfo(f).Length; });
    internal FileStream Download(string owner, string id, bool mp4)
    {
        lock (gate)
        {
            var row = Owned(owner, id); var path = Path.Combine(Dir(row), mp4 ? "recording.mp4" : "timeline.json"); SafePath(path);
            if (!File.Exists(path)) throw new BrowserPolicyException(409, "recording_not_ready");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
    }
    internal void Delete(string owner, string id)
    {
        lock (gate)
        {
            var row = Owned(owner, id);
            if (!row.Ended) throw new BrowserPolicyException(409, "recording_session_active");
            Remove(row);
        }
    }
    private void Remove(RecordingManifest row)
    { SafePath(Dir(row)); foreach (var file in System.IO.Directory.GetFiles(Dir(row))) SafePath(file); System.IO.Directory.Delete(Dir(row), true); rows.Remove(row.Id); }
    internal void Purge(DateTimeOffset now)
    {
        lock (gate)
        {
            var days = Math.Clamp(config.GetValue("Frontend:RecordingRetentionDays", 7), 1, 365);
            foreach (var row in rows.Values.Where(r => r.Ended && r.UpdatedAt < now.AddDays(-days)).ToArray()) Remove(row);
            var cap = Math.Clamp(config.GetValue<long>("Frontend:RecordingMaxBytes", 2L * 1024 * 1024 * 1024), 1024, 100L * 1024 * 1024 * 1024);
            long Total() => rows.Values.Sum(r => Size(Dir(r)));
            foreach (var row in rows.Values.Where(r => r.Ended).OrderBy(r => r.StartedAt).ToArray())
            { if (Total() <= cap) break; Remove(row); Warning = "Recording disk cap reached; oldest completed recordings were deleted."; }
            if (Total() > cap)
            {
                foreach (var row in rows.Values.Where(r => !r.Ended && (r.On || r.Frames.Count > 0)).ToArray())
                {
                    row.On = false; row.UpdatedAt = now; row.Version++; row.CaptureEpoch++;
                    row.Events.Add(new(now, "recording_off", "Disk cap reached - recording paused"));
                    foreach (var frame in row.Frames) File.Delete(Path.Combine(Dir(row), frame.File));
                    row.Frames.Clear(); File.Delete(Path.Combine(Dir(row), "recording.mp4")); Save(row);
                }
                Warning = "Recording disk cap reached; active recording paused and raw frames removed. Session remains live.";
            }
        }
    }
    internal bool Available => !storageFailed;
    internal string[] UnendedIds()
    { lock (gate) return rows.Values.Where(r => !r.Ended).Select(r => r.Id).ToArray(); }
    internal RecordingManifest[] PendingAssembly()
    { lock (gate) return storageFailed ? [] : rows.Values.Where(r => !r.On && r.AssembledVersion != r.Version).Select(Clone).ToArray(); }
    private readonly SemaphoreSlim encoder = new(1, 1);
    internal async Task AssembleAsync(RecordingManifest snapshot, CancellationToken ct)
    {
        await encoder.WaitAsync(ct);
        try
        {
            lock (gate) { if (!rows.TryGetValue(snapshot.Id, out var current) || current.AssembledVersion == snapshot.Version) return; }
            var dir = Dir(snapshot);
            await RecordingAssembler.AssembleAsync(dir, snapshot, ct, publish: false);
            lock (gate)
            {
                var temp = Path.Combine(dir, "recording.new.mp4");
                if (!rows.TryGetValue(snapshot.Id, out var row) || row.CaptureEpoch != snapshot.CaptureEpoch || row.Version != snapshot.Version) { File.Delete(temp); return; }
                SafePath(temp); SafePath(Path.Combine(dir, "recording.mp4"));
                File.Move(temp, Path.Combine(dir, "recording.mp4"), true);
                row.AssembledVersion = snapshot.Version; Save(row);
            }
        }
        finally { encoder.Release(); }
    }
}
