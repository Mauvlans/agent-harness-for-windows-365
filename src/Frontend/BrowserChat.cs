using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using AgentHarness.ComputerUse;

namespace AgentHarness.Frontend;

internal interface IBrowserTurnRunner
{
    Task RunAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, CancellationToken ct);
    Task RunObservedAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit,
        Action<ActivityKind> activity, CancellationToken ct) => RunAsync(text, previous, emit, ct);
    Task RunOwnedAsync(string owner, string conversation, BrowserTurn turn, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, Action<ActivityKind> activity, CancellationToken ct) => RunObservedAsync(turn.Text, previous, emit, activity, ct);
}
internal sealed class BrowserTurnRunner(ResponsesOrchestrator orchestrator, IAgentUserMcpTokenProvider tokens, IHttpClientFactory clients, CloudDesktop desktop, BrowserTurnStore store) : IBrowserTurnRunner
{
    public Task RunAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, CancellationToken ct)
        => RunObservedAsync(text, previous, emit, _ => { }, ct);
    public async Task RunObservedAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, Action<ActivityKind> activity, CancellationToken ct)
    {
        await RunBoundAsync(text, previous, emit, activity, ct, null);
    }
    public Task RunOwnedAsync(string owner, string conversation, BrowserTurn turn, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, Action<ActivityKind> activity, CancellationToken ct)
    {
        var bound = desktop.Bind(owner, conversation);
        if (turn.SessionKey is not null && (bound?.Key != turn.SessionKey || bound.ControlEpoch != turn.ControlEpoch)) throw new BrowserPolicyException(409, "desktop_control_changed");
        return RunBoundAsync(turn.Text, previous, emit, activity, ct, turn.SessionKey is null ? null : bound, desktop.State(owner, conversation), failure => store.RecordToolFailure(owner, conversation, failure));
    }
    private async Task RunBoundAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, Action<ActivityKind> activity, CancellationToken ct, CloudSessionReceipt? bound, string sessionState = "None", Action<BrowserToolFailure>? toolFailure = null)
    {
        activity(ActivityKind.ChatMcpConnecting);
        using var http = clients.CreateClient("BrowserMcp");
        await using var lease = await BrowserMcpLease.OpenAsync(tokens, http, ct);
        // Fail closed on identity/discovery failure, even for an ordinary text-only question.
        await lease.ListAsync(ct);
        activity(ActivityKind.ChatMcpConnected);
        await orchestrator.RunBrowserTurnAsync(text, previous, lease.ListAsync, emit, ct, activity, desktop, bound, sessionState, toolFailure);
    }
}
internal sealed class BrowserTurnWorker(BrowserTurnStore store, IBrowserTurnRunner runner, IConfiguration config, ILogger<BrowserTurnWorker>? logger = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var work in store.Pending())
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Frontend:TurnTimeoutSeconds", 90), 1, 120)));
                try
                {
                    var previous = store.Read(work.Owner, work.Id).Messages.Where(m => m.Id != work.Turn.Id).ToArray();
                    store.Update(work.Owner, work.Id, work.Turn.Id, "running");
                    var buffer = new System.Text.StringBuilder();
                    var sinceFlush = System.Diagnostics.Stopwatch.StartNew();
                    var outputLength = 0;
                    void Flush()
                    {
                        if (buffer.Length == 0) return;
                        store.Update(work.Owner, work.Id, work.Turn.Id, "running", buffer.ToString());
                        buffer.Clear(); sinceFlush.Restart();
                    }
                    await runner.RunOwnedAsync(work.Owner, work.Id, work.Turn, previous, (delta, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        outputLength += delta.Length;
                        if (outputLength > 32000) throw new InvalidOperationException("Reply cap exceeded.");
                        buffer.Append(delta);
                        if (buffer.Length >= 1024 || sinceFlush.ElapsedMilliseconds >= 250) Flush();
                        return Task.CompletedTask;
                    }, kind => store.RecordActivity(work.Owner, work.Id, kind), deadline.Token);
                    Flush();
                    store.Update(work.Owner, work.Id, work.Turn.Id, "completed");
                }
                catch (Exception ex)
                {
                    // Classify exception types only; never persist provider messages, bodies or URLs.
                    logger?.LogWarning("Studio chat failed: category={Category} types={Types}", BrowserTurnFailure.Category(ex), BrowserTurnFailure.ExceptionShape(ex));
                    try { store.Update(work.Owner, work.Id, work.Turn.Id, "failed", failureCategory: BrowserTurnFailure.Category(ex)); } catch (Exception) { /* Poisoned storage remains unavailable. */ }
                }
            }
            await Task.Delay(100, stoppingToken);
        }
    }
}
internal static class BrowserChat
{
    internal static bool Enabled(IConfiguration c) => c.GetValue("Frontend:ChatEnabled", false);
    internal static void Add(IServiceCollection services, IConfiguration config)
    {
        FrontendSessions.Add(services);
        PresenterProfiles.Add(services, config);
        PresenterDirectory.Add(services, config);
        StudioConnections.Add(services);
        CloudSessions.Add(services, config);
        if (!Enabled(config)) return;
        var path = config["Frontend:ChatStatePath"] ?? throw new InvalidOperationException("Frontend:ChatStatePath is required for chat.");
        services.AddSingleton(p => new BrowserTurnStore(path) { RecordingActivity = p.GetRequiredService<SessionRecordingStore>().Observe });
        services.AddSingleton<IBrowserTurnRunner, BrowserTurnRunner>();
        services.AddHostedService<BrowserTurnWorker>();
    }
    internal static async Task<string> Authorize(HttpContext ctx, IConfiguration config, bool write)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var auth = await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!auth.Succeeded || auth.Principal is null) throw new BrowserPolicyException(401, "sign_in_required");
        if (!PresenterAuthorization.IsAllowed(ctx, auth.Principal, config)) throw new BrowserPolicyException(403, "presenter_denied");
        ctx.User = auth.Principal;
        var origin = ctx.Request.Headers.Origin;
        var expected = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        var site = ctx.Request.Headers["Sec-Fetch-Site"];
        if ((write && origin.Count != 1) || (origin.Count > 0 && (origin.Count != 1 || !string.Equals(origin[0], expected, StringComparison.Ordinal))) || (site.Count > 0 && site != "same-origin" && site != "none"))
            throw new BrowserPolicyException(403, "origin_denied");
        if (!Enabled(config)) throw new BrowserPolicyException(503, "chat_disabled");
        if (write)
        {
            try { await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx); }
            catch (AntiforgeryValidationException) { throw new BrowserPolicyException(403, "csrf_denied"); }
        }
        return auth.Principal.FindFirst("oid")?.Value ?? auth.Principal.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")!.Value;
    }
    internal static async Task<IResult> Me(HttpContext ctx, IConfiguration config)
    {
        var owner = await Authorize(ctx, config, false);
        var token = ctx.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(ctx).RequestToken;
        return Results.Json(new { authenticated = true, authorized = true, displayName = ctx.User.Identity?.Name ?? "Presenter", agent = config["Frontend:AgentDisplayName"] ?? "Harness agent", csrfToken = token,
            chatReady = true, conversationId = ctx.RequestServices.GetRequiredService<BrowserTurnStore>().Conversation(owner), capabilities = new { chat = true, stream = false, chatEvents = true, sessionCheckout = CloudSessions.Enabled(config) }, note = "Native video is available for saved Live sessions with automatic snapshot fallback. Presenter control requires pause/drain and SDK acknowledgement. Unknown allocation/release outcomes block another start." });
    }
    internal static void Map(WebApplication app)
    {
        if (!Enabled(app.Configuration)) return;
        app.MapGet("/ui/activity", async (HttpContext ctx, BrowserTurnStore store) =>
        {
            try
            {
                var owner = await Authorize(ctx, app.Configuration, false);
                var id = store.Conversation(owner); // Never trust a query owner/conversation selector.
                return Results.Json(new { entries = store.ReadActivity(owner, id) });
            }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            catch (Exception) { return Results.Json(new { error = "activity_unavailable" }, statusCode: 503); }
        });
        var group = app.MapGroup("/ui/conversations");
        var budget = new PresenterRequestBudget(120); // 40/min polling + SSE + bounded chat/control bursts.
        group.AddEndpointFilter(async (invocation, next) =>
        {
            try
            {
                var ctx = invocation.HttpContext;
                var owner = await Authorize(ctx, app.Configuration, ctx.Request.Method != "GET");
                ctx.Items["chatOwner"] = owner;
                if (!ctx.Request.Path.Value!.EndsWith("/end", StringComparison.Ordinal) && !ctx.Request.Path.Value.EndsWith("/viewer-close", StringComparison.Ordinal)) budget.Consume(owner);
                return await next(invocation);
            }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            catch (JsonException) { return Results.Json(new { error = "invalid_json" }, statusCode: 400); }
            catch (BadHttpRequestException) { return Results.Json(new { error = "invalid_request" }, statusCode: 400); }
            catch (Exception) when (!invocation.HttpContext.RequestAborted.IsCancellationRequested)
            { return Results.Json(new { error = "chat_unavailable" }, statusCode: 503); }
        });
        NativeViewer.Map(group);
        CloudSessionRecovery.Map(group);
        group.MapPost("", (HttpContext ctx, BrowserTurnStore store) => Results.Json(new { id = store.Conversation((string)ctx.Items["chatOwner"]!) }));
        group.MapGet("/{id}", (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!;
            return Results.Json(store.Snapshot(owner, id, CloudSessions.Snapshot(ctx.RequestServices, owner, id)));
        });
        group.MapPost("/{id}/turns", async (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 40000), cancellationToken: ctx.RequestAborted);
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String || !body.TryGetProperty("clientRequestId", out var key) || key.ValueKind != JsonValueKind.String ||
                ctx.Request.Headers["Idempotency-Key"].Count != 1 || ctx.Request.Headers["Idempotency-Key"] != key.GetString()) throw new BrowserPolicyException(400, "invalid_turn");
            var owner = (string)ctx.Items["chatOwner"]!;
            var bound = ctx.RequestServices.GetRequiredService<CloudDesktop>().Bind(owner, id);
            var receipt = store.Accept(owner, id, key.GetString()!, text.GetString()!, bound);
            ctx.RequestServices.GetService<CloudSessionJournal>()?.Touch(owner, id);
            return Results.Json(receipt, statusCode: 202);
        });
        group.MapGet("/{id}/session", (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            return Results.Json(new { session = CloudSessions.Snapshot(ctx.RequestServices, owner, id) });
        });
        group.MapPost("/{id}/frame", async (HttpContext ctx, string id, BrowserTurnStore store, CloudSessionFrames frames) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 4096), cancellationToken: ctx.RequestAborted);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String || !CloudSessionJournal.ValidSessionId(sid.GetString()))
                throw new BrowserPolicyException(400, "session_identity_required");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var bytes = await frames.ReadAsync(owner, id, sid.GetString()!, timeout.Token);
            ctx.Response.Headers["X-Frame-Captured-At"] = DateTimeOffset.UtcNow.ToString("O");
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Bytes(bytes, "image/png");
        });
        group.MapPost("/{id}/viewer-activity", async (HttpContext ctx, string id, BrowserTurnStore store, CloudSessionJournal journal) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 4096), cancellationToken: ctx.RequestAborted);
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 || !json.RootElement.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String) throw new BrowserPolicyException(400, "invalid_viewer_activity");
            var row = journal.Read(owner, id);
            if (row is null || row.State != "Live" || row.EndRequested || sid.GetString() != row.SessionId) throw new BrowserPolicyException(409, "session_changed");
            journal.Touch(owner, id); return Results.NoContent();
        });
        group.MapPost("/{id}/input", async (HttpContext ctx, string id, BrowserTurnStore store, CloudDesktop desktop) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            var keys = ctx.Request.Headers["Idempotency-Key"];
            if (keys.Count != 1 || !CloudSessionJournal.ValidKey(keys[0]!)) throw new BrowserPolicyException(400, "invalid_command_key");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 16000), cancellationToken: ctx.RequestAborted);
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 3 || !body.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String ||
                !body.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String || !body.TryGetProperty("arguments", out var args)) throw new BrowserPolicyException(400, "invalid_input");
            var bound = desktop.Bind(owner, id);
            if (bound?.NativeViewerBound == true) throw new BrowserPolicyException(409, "native_input_sdk_required");
            if (bound is null || bound.SessionId != sid.GetString() || !bound.HumanControl) throw new BrowserPolicyException(409, "human_control_required");
            await desktop.InvokeAsync(bound, tool.GetString()!, args, ctx.RequestAborted, human: true, commandKey: keys[0]);
            store.RecordActivity(owner, id, ActivityKind.HumanInput);
            return Results.Json(new { accepted = true });
        });
        group.MapPost("/{id}/control", async (HttpContext ctx, string id, BrowserTurnStore store, CloudSessionJournal journal) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 4096), cancellationToken: ctx.RequestAborted);
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 2 ||
                !body.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String ||
                !body.TryGetProperty("controlOwner", out var control) || control.ValueKind != JsonValueKind.String || control.GetString() is not ("human" or "agent"))
                throw new BrowserPolicyException(400, "invalid_control");
            var current = journal.Read(owner, id);
            if (current?.AgentUser != app.Configuration["Frontend:AgentUserId"]) throw new BrowserPolicyException(409, "session_identity_mismatch");
            if (current!.NativeViewerBound) throw new BrowserPolicyException(409, "native_control_protocol_required");
            var row = journal.SetControl(owner, id, sid.GetString()!, control.GetString() == "human");
            await journal.DesktopFlight(row.Key).WaitAsync(TimeSpan.FromSeconds(20), ctx.RequestAborted);
            if (!journal.DesktopIdle(row.Key)) throw new BrowserPolicyException(409, "desktop_outcome_unknown_end_session");
            store.RecordActivity(owner, id, control.GetString() == "human" ? ActivityKind.ControlTaken : ActivityKind.ControlReturned);
            return Results.Json(new { accepted = true, session = CloudSessions.Snapshot(ctx.RequestServices, owner, id) });
        });
        group.MapPost("/{id}/checkout", async (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (!CloudSessions.Enabled(app.Configuration)) return Results.Json(new { error = "session_checkout_disabled" }, statusCode: 423);
            var keys = ctx.Request.Headers["Idempotency-Key"];
            if (keys.Count != 1 || !CloudSessionJournal.ValidKey(keys[0]!)) throw new BrowserPolicyException(400, "invalid_session_key");
            // Pool is an operator-verified assignment label, NOT a selector passed to MCP.
            var pool = app.Configuration["Frontend:SessionPoolId"];
            var user = app.Configuration["Frontend:AgentUserId"];
            if (!Guid.TryParseExact(pool, "D", out _) || !Guid.TryParseExact(user, "D", out _)) throw new BrowserPolicyException(503, "session_assignment_not_configured");
            await ctx.RequestServices.GetRequiredService<CloudSessionLifecycle>().StartAsync(owner, id, pool!, user!, keys[0]!);
            return Results.Json(new { accepted = true, session = CloudSessions.Snapshot(ctx.RequestServices, owner, id) }, statusCode: 202);
        });
        group.MapPost("/{id}/end", async (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id);
            if (ctx.RequestServices.GetService<CloudSessionLifecycle>() is not { } lifecycle) throw new BrowserPolicyException(409, "no_browser_session");
            using var json = await JsonDocument.ParseAsync(new LimitedReadStream(ctx.Request.Body, 4096), cancellationToken: ctx.RequestAborted);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(sid.GetString())) throw new BrowserPolicyException(400, "session_identity_required");
            await lifecycle.EndAsync(owner, id, sid.GetString());
            return Results.Json(new { accepted = true, session = CloudSessions.Snapshot(ctx.RequestServices, owner, id) }, statusCode: 202);
        });
        group.MapGet("/{id}/events", async (HttpContext ctx, string id, BrowserTurnStore store) =>
        {
            var owner = (string)ctx.Items["chatOwner"]!;
            store.Read(owner, id); // owner gate BEFORE starting response
            var raw = ctx.Request.Query["after"].ToString();
            if (!long.TryParse(raw == "" ? "0" : raw, out var after) || after < 0) throw new BrowserPolicyException(400, "invalid_sequence");
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers.CacheControl = "no-store, no-transform";
            await ctx.Response.StartAsync(ctx.RequestAborted);
            var heartbeat = DateTimeOffset.MinValue;
            long activityAfter = -1;
            // Reconnect at 5 minutes to reauthenticate cookie expiry/allowlist; never replay effects.
            var until = DateTimeOffset.UtcNow.AddMinutes(5);
            while (!ctx.RequestAborted.IsCancellationRequested && DateTimeOffset.UtcNow < until)
            {
                var current = store.Read(owner, id);
                if (current.ActivitySequence > activityAfter)
                {
                    var activity = JsonSerializer.Serialize(new { entries = current.Activity }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    await ctx.Response.WriteAsync($"event: activity\ndata: {activity}\n\n", ctx.RequestAborted);
                    activityAfter = current.ActivitySequence;
                }
                if (current.Sequence > after)
                {
                    var payload = JsonSerializer.Serialize(new { conversationId = id, sequence = current.Sequence, sessionId = (string?)null, snapshot = store.Snapshot(owner, id, CloudSessions.Snapshot(ctx.RequestServices, owner, id)) }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    // A concurrent update can advance Snapshot: send one internally-consistent snapshot.
                    using var parsed = JsonDocument.Parse(payload);
                    var sequence = parsed.RootElement.GetProperty("snapshot").GetProperty("sequence").GetInt64();
                    var session = parsed.RootElement.GetProperty("snapshot").GetProperty("session");
                    var sessionId = session.ValueKind == JsonValueKind.Null ? null : session.GetProperty("id").GetString();
                    var envelope = JsonSerializer.Serialize(new { conversationId = id, sequence, sessionId, snapshot = parsed.RootElement.GetProperty("snapshot") });
                    await ctx.Response.WriteAsync($"id: {sequence}\nevent: state\ndata: {envelope}\n\n", ctx.RequestAborted); after = sequence;
                }
                if (DateTimeOffset.UtcNow - heartbeat > TimeSpan.FromSeconds(10))
                {
                    // Session/control/idle/recording changes do not necessarily advance chat
                    // sequence. Push last-known local state; never call MCP/Graph from SSE.
                    var snapshot = JsonSerializer.Serialize(store.Snapshot(owner, id, CloudSessions.Snapshot(ctx.RequestServices, owner, id)), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    await ctx.Response.WriteAsync($"event: session\ndata: {snapshot}\n\n", ctx.RequestAborted);
                    await ctx.Response.WriteAsync("event: heartbeat\ndata: {}\n\n", ctx.RequestAborted);
                    heartbeat = DateTimeOffset.UtcNow;
                }
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(150, ctx.RequestAborted);
            }
        });
    }
    internal sealed class LimitedReadStream(Stream inner, int limit) : Stream
    {
        private int read;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { var n = await inner.ReadAsync(buffer, ct); read += n; if (read > limit) throw new BrowserPolicyException(413, "body_too_large"); return n; }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); read += n; if (read > limit) throw new BrowserPolicyException(413, "body_too_large"); return n; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
