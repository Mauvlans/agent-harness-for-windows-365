using System.Text.Json;
namespace AgentHarness.Frontend;

internal sealed class SessionRecordingWorker(SessionRecordingStore store, CloudSessionJournal journal, CloudSessionFrames frames, IConfiguration config) : BackgroundService
{
    private readonly Dictionary<string, DateTimeOffset> next = new();
    private readonly Dictionary<string, int> failures = new();
    internal async Task TickAsync(CancellationToken ct)
    {
        try
        {
        var live = journal.Outstanding();
        var outstanding = live.Select(r => r.Key).ToHashSet();
        foreach (var id in store.UnendedIds()) if (!outstanding.Contains(id) && !journal.Outstanding().Any(r => r.Key == id)) store.End(id);
        // Process restart or disabled checkout never silently resumes a previous Live recording.
        foreach (var row in live)
        {
            if (!store.Available) continue;
            if (CloudSessions.Enabled(config) && CloudSessionFrames.Watchable(row)) store.Ensure(row);
            if (!CloudSessions.Enabled(config) || !CloudSessionFrames.Watchable(row)) { store.End(row.Key); continue; }
            var recording = store.CaptureState(row.Key);
            if (recording is null || !recording.On || DateTimeOffset.UtcNow < next.GetValueOrDefault(row.Key) ) continue;
            // An unknown mutation outcome blocks more effects, not read-only evidence.
            if (!journal.DesktopFlight(row.Key).IsCompleted) { store.Gap(row.Key); continue; }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var bytes = await frames.ReadRecordingAsync(row.Owner, row.Conversation, row.SessionId!, timeout.Token);
                // End/toggle/control can happen during I/O: discard late pixels.
                if (CloudSessionFrames.Watchable(journal.Read(row.Owner, row.Conversation))) store.AddFrame(row.Key, bytes, DateTimeOffset.UtcNow, recording.CaptureEpoch);
                failures[row.Key] = 0;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { store.Gap(row.Key); failures[row.Key] = Math.Min(4, failures.GetValueOrDefault(row.Key) + 1); }
            next[row.Key] = DateTimeOffset.UtcNow.AddSeconds(2 * (1 << failures.GetValueOrDefault(row.Key)));
        }
        }
        finally { store.Purge(DateTimeOffset.UtcNow); }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken); }
            catch (Exception) when (!stoppingToken.IsCancellationRequested) { /* Recording errors cannot affect session/control authority. */ }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
internal sealed class RecordingAssemblyWorker(SessionRecordingStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var snapshot in store.PendingAssembly())
            {
                using var encode = CancellationTokenSource.CreateLinkedTokenSource(ct); encode.CancelAfter(TimeSpan.FromMinutes(10));
                try { await store.AssembleAsync(snapshot, encode.Token); }
                catch (Exception) when (!ct.IsCancellationRequested) { /* Preserve source frames and retry; never log provider text. */ }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
    }
}
internal static class SessionRecordings
{
    internal static void Map(WebApplication app)
    {
        if (!BrowserChat.Enabled(app.Configuration)) return;
        var listBudget = new PresenterRequestBudget(60);
        var group = app.MapGroup("/ui/recordings");
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            try { http.Items["recordingOwner"] = await BrowserChat.Authorize(http, app.Configuration, http.Request.Method != "GET"); return await next(ctx); }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            catch (Exception) { return Results.Json(new { error = "recording_unavailable" }, statusCode: 503); }
        });
        group.MapGet("", (HttpContext ctx, SessionRecordingStore store) => { var owner = (string)ctx.Items["recordingOwner"]!; listBudget.Consume(owner); return Results.Json(new { recordings = store.List(owner), warning = store.Warning, retentionDays = Math.Clamp(app.Configuration.GetValue("Frontend:RecordingRetentionDays", 7), 1, 365) }); });
        group.MapPost("/{id}/toggle", async (HttpContext ctx, string id, SessionRecordingStore store, CloudSessionJournal journal) =>
        {
            if (!CloudSessions.Enabled(app.Configuration)) throw new BrowserPolicyException(409, "recording_disabled");
            if (ctx.Request.ContentLength is null or > 1024) throw new BrowserPolicyException(400, "invalid_recording_toggle");
            var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 1 || !body.TryGetProperty("on", out var on) || on.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new BrowserPolicyException(400, "invalid_recording_toggle");
            var owner = (string)ctx.Items["recordingOwner"]!;
            var row = journal.Outstanding().SingleOrDefault(r => r.Owner == owner && r.Key == id);
            if (!CloudSessionFrames.Watchable(row)) throw new BrowserPolicyException(409, "recording_not_live");
            store.Ensure(row!); store.Toggle(owner, id, on.GetBoolean());
            return Results.Json(new { on = store.Status(id).On });
        });
        foreach (var format in new[] { "mp4", "timeline" })
        {
            var mp4 = format == "mp4";
            group.MapPost("/{id}/" + format, (HttpContext ctx, string id, SessionRecordingStore store) =>
                Results.File(store.Download((string)ctx.Items["recordingOwner"]!, id, mp4), mp4 ? "video/mp4" : "application/json", $"studio-recording-{id}.{(mp4 ? "mp4" : "json")}", enableRangeProcessing: false));
        }
        group.MapDelete("/{id}", (HttpContext ctx, string id, SessionRecordingStore store) => { store.Delete((string)ctx.Items["recordingOwner"]!, id); return Results.NoContent(); });
    }
}
