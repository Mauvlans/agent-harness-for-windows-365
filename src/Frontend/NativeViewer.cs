using System.Security.Cryptography;
using System.Text.Json;
namespace AgentHarness.Frontend;

// All tickets and leases are process-local, short lived and bound to the authenticated owner.
// The upstream ARI bearer is audience-scoped, NOT restricted/revoked by a Studio ticket or epoch.
internal sealed class NativeViewer(CloudSessionJournal journal, IConfiguration config, IServiceProvider services, Func<DateTimeOffset>? clock = null)
{
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    internal const string ViewerUrl = "https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0";
    private sealed record Grant(string Owner, string Conversation, string Session, long Epoch, DateTimeOffset Expires, bool Recovery = false);
    private sealed record Lease(Grant Grant, string Phase, string? Transition = null);
    private readonly object gate = new();
    private readonly Dictionary<string, Grant> tickets = new();
    private readonly Dictionary<string, Lease> leases = new();
    private readonly SemaphoreSlim issuance = new(1, 1);
    private DateTimeOffset nextIssue;
    private CloudSessionReceipt Owned(string owner, string conversation, string session, long? epoch = null)
    {
        var row = journal.Read(owner, conversation);
        if (!CloudSessionFrames.Watchable(row) || row!.SessionId != session || row.AgentUser != config["Frontend:AgentUserId"])
            throw new BrowserPolicyException(409, "session_not_viewable");
        if (epoch is not null && row.ControlEpoch != epoch) throw new BrowserPolicyException(409, "viewer_epoch_changed");
        return row;
    }
    private static string Key() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal object Ticket(string owner, string conversation, string session, bool reconnect = false)
    {
        var row = Owned(owner, conversation, session);
        lock (gate)
        {
            foreach (var expiredKey in tickets.Where(x => x.Value.Expires <= Now).Select(x => x.Key).ToArray()) tickets.Remove(expiredKey);
            if (tickets.Count >= 32) throw new BrowserPolicyException(429, "viewer_ticket_capacity");
            row = Owned(owner, conversation, session);
            if (reconnect) { row = journal.ReconnectNative(owner, conversation, session, row.ControlEpoch); leases.Clear(); tickets.Clear(); }
            if (row.NativeViewerBound && !row.HumanControl && !leases.Values.Any(l => l.Grant.Session == session && l.Grant.Expires > Now))
                row = journal.UnbindNative(owner, conversation, session, row.ControlEpoch);
            if (!reconnect && (row.HumanControl || row.NativeViewerBound)) throw new BrowserPolicyException(409, "viewer_already_bound_or_human_end_session");
            var key = Key(); var expires = Now.AddSeconds(30);
            tickets.Add(key, new(owner, conversation, session, row.ControlEpoch, expires, reconnect));
            return new { ticket = key, sessionId = session, expiresAt = expires };
        }
    }
    internal async Task<object> Redeem(string owner, string conversation, string session, string ticket, CancellationToken ct)
    {
        Grant grant;
        lock (gate)
        {
            if (!tickets.TryGetValue(ticket, out var found) || found.Owner != owner || found.Conversation != conversation || found.Session != session || found.Expires <= Now)
                throw new BrowserPolicyException(409, "viewer_ticket_invalid");
            tickets.Remove(ticket); grant = found; // burn before I/O, including failed issuance
        }
        var row = Owned(owner, conversation, session, grant.Epoch);
        if (!grant.Recovery && (row.HumanControl || row.NativeViewerBound)) throw new BrowserPolicyException(409, "viewer_already_bound_or_human_end_session");
        if (!await issuance.WaitAsync(0, ct)) throw new BrowserPolicyException(429, "viewer_issuance_busy");
        try
        {
            if (Now < nextIssue) throw new BrowserPolicyException(429, "viewer_issuance_rate_limited");
            nextIssue = Now.AddSeconds(3);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var details = await services.GetRequiredService<ICloudSessionMcpTransport>().CallAsync("mcp_W365ComputerUse_GetSessionDetails", new Dictionary<string, object?> { ["sessionId"] = session }, deadline.Token);
            if (McpCloudSessionGateway.Property(details, "sessionId") != session) throw new BrowserPolicyException(409, "session_identity_mismatch");
            var computer = ComputerUrl(McpCloudSessionGateway.Property(details, "screenShareUrl"));
            var bearer = await services.GetRequiredService<IAriTokenProvider>().GetAriTokenAsync(deadline.Token).WaitAsync(deadline.Token);
            var expires = AriCredential.Expires(bearer);
            Owned(owner, conversation, session, grant.Epoch);
            var lease = Key();
            lock (gate)
            {
                journal.BindNative(owner, conversation, session, grant.Epoch, grant.Recovery);
                leases.Clear(); // single active session/single tab; never retain a bearer in this service
                leases.Add(lease, new(grant with { Expires = expires }, grant.Recovery ? "recovery" : "view-only"));
            }
            return new { sessionId = session, ariToken = bearer, computerUrl = computer, viewerUrl = ViewerUrl, mode = "interactive", expiresAt = expires, lease, controlEpoch = grant.Epoch, recovery = grant.Recovery };
        }
        catch (BrowserPolicyException) { throw; }
        catch (Exception) { throw new BrowserPolicyException(502, "native_viewer_issuance_unavailable"); }
        finally { issuance.Release(); }
    }
    internal static string ComputerUrl(string? screenShare)
    {
        if (screenShare is null || screenShare.Length > 8192 || !Uri.TryCreate(screenShare, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new BrowserPolicyException(502, "native_viewer_link_invalid");
        var query = screenShare.IndexOf('?'); var end = query < 0 ? screenShare.Length : query;
        if (!screenShare[..end].EndsWith("/screenshare", StringComparison.OrdinalIgnoreCase) || !Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("api-version", out var api) || api.Count != 1 || string.IsNullOrWhiteSpace(api[0]))
            throw new BrowserPolicyException(502, "native_viewer_link_invalid");
        return screenShare[..(end - "/screenshare".Length)] + screenShare[end..]; // preserve query bytes, do not reserialize
    }
    private Lease Bound(string owner, string conversation, string session, string lease, long epoch, bool allowExpired = false)
    {
        if (!leases.TryGetValue(lease, out var value) || value.Grant.Owner != owner || value.Grant.Conversation != conversation || value.Grant.Session != session || value.Grant.Epoch != epoch || (!allowExpired && value.Grant.Expires <= Now))
            throw new BrowserPolicyException(409, "viewer_lease_invalid");
        Owned(owner, conversation, session, epoch); return value;
    }
    // A lost HTTP response never loses the durable human pause. Poll/retry reads the
    // same pending transition; no request waits behind provider I/O.
    internal Task<object> Prepare(string owner, string conversation, string session, string lease, long epoch, string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var value = Bound(owner, conversation, session, lease, epoch);
            var row = Owned(owner, conversation, session, epoch);
            if (action is not ("take" or "release") || action == "release" && !row.HumanControl)
                throw new BrowserPolicyException(409, "viewer_control_phase_invalid");
            if (action == "take") row = journal.SetControl(owner, conversation, session, true);
            leases[lease] = value with { Grant = value.Grant with { Epoch = row.ControlEpoch }, Phase = action,
                Transition = value.Phase == action && value.Transition is not null ? value.Transition : Key() };
            return Task.FromResult(ControlStatus(owner, conversation, session, lease));
        }
    }
    internal object ControlStatus(string owner, string conversation, string session, string lease)
    {
        lock (gate)
        {
            if (!leases.TryGetValue(lease, out var value)) throw new BrowserPolicyException(409, "viewer_lease_invalid");
            Bound(owner, conversation, session, lease, value.Grant.Epoch);
            var row = Owned(owner, conversation, session, value.Grant.Epoch);
            var state = !journal.DesktopFlight(row.Key).IsCompleted ? "pausing" : !journal.DesktopIdle(row.Key) ? "outcome-unknown" : "ready";
            return new { state, phase = value.Phase, transition = value.Transition, controlEpoch = row.ControlEpoch };
        }
    }
    internal object Ack(string owner, string conversation, string session, string lease, long epoch, string transition, string state)
    {
        lock (gate)
        {
            var value = Bound(owner, conversation, session, lease, epoch);
            if (value.Transition != transition || (value.Phase != "take" || state != "controlling") && (value.Phase != "release" || state != "view-only"))
                throw new BrowserPolicyException(409, "viewer_control_ack_invalid");
            if (!journal.DesktopIdle(Owned(owner, conversation, session, epoch).Key)) throw new BrowserPolicyException(409, "control_draining");
            var row = state == "view-only" ? journal.ReturnNative(owner, conversation, session, epoch) : Owned(owner, conversation, session, epoch);
            leases[lease] = value with { Grant = value.Grant with { Epoch = row.ControlEpoch }, Phase = state, Transition = null };
            services.GetRequiredService<BrowserTurnStore>().RecordActivity(owner, conversation, state == "controlling" ? ActivityKind.ViewerControlling : ActivityKind.ViewerViewOnly);
            return new { accepted = true, controlEpoch = row.ControlEpoch };
        }
    }
    internal void Close(string owner, string conversation, string session, string lease, long epoch)
    {
        lock (gate)
        {
            Bound(owner, conversation, session, lease, epoch, allowExpired: true);
            journal.UnbindNative(owner, conversation, session, epoch);
            leases.Remove(lease);
        }
    }
    internal static bool SafeReason(string? reason) => reason is "native_unavailable" or "native_module_failed" or "viewer_ticket_invalid" or "sdk_load_failed" or "sdk_load_timeout" or "csp_blocked" or "sdk_connect_timeout" or "sdk_error" or "sdk_disconnected" or "sdk_expired" or "sdk_iframe_load_failed" or "sdk_start_failed" or "sdk_join_failed" or "sdk_reconnect_failed" or "sdk_credentials_invalid" or "sdk_connect_failed" or "viewer_ticket_network" or "viewer_redeem_network" || reason is not null && System.Text.RegularExpressions.Regex.IsMatch(reason, @"^viewer_(ticket|redeem)_[45][0-9]{2}$");
    private readonly Dictionary<string, DateTimeOffset> tabEvents = new();
    internal void Event(string owner, string conversation, string session, string state, string? reason = null)
    {
        Owned(owner, conversation, session);
        var kind = state switch { "connected" => ActivityKind.ViewerSdkConnected, "fallback" => ActivityKind.ViewerFallback, _ => throw new BrowserPolicyException(400, "viewer_event_invalid") };
        if (reason is not null && (state != "fallback" || !SafeReason(reason))) throw new BrowserPolicyException(400, "viewer_reason_invalid");
        lock (gate)
        {
            foreach (var expiredEvent in tabEvents.Where(e => e.Value <= Now.AddMinutes(-1)).Select(e => e.Key).ToArray()) tabEvents.Remove(expiredEvent);
            var key = owner + ":" + conversation + ":" + state + ":" + reason;
            if (tabEvents.TryGetValue(key, out var last) && last > Now.AddSeconds(-3)) return;
            if (tabEvents.Count >= 256) throw new BrowserPolicyException(429, "viewer_event_capacity");
            tabEvents[key] = Now;
            services.GetRequiredService<BrowserTurnStore>().RecordActivity(owner, conversation, kind, reason);
        }
    }
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/{id}/viewer-ticket", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId"]);
            return Results.Json(viewer.Ticket(owner, id, b.GetProperty("sessionId").GetString()!));
        });
        group.MapPost("/{id}/viewer-reconnect", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId"]);
            return Results.Json(viewer.Ticket(owner, id, b.GetProperty("sessionId").GetString()!, reconnect: true));
        });
        group.MapPost("/{id}/viewer-redeem", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "ticket"]);
            var result = await viewer.Redeem(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("ticket").GetString()!, ctx.RequestAborted);
            try { store.RecordActivity(owner, id, ActivityKind.ViewerConnected); } catch (Exception) { /* Activity cannot turn committed issuance into a lost response. */ }
            return Results.Json(result);
        });
        group.MapPost("/{id}/viewer-control", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "lease", "controlEpoch", "action"]);
            var result = await viewer.Prepare(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("lease").GetString()!, b.GetProperty("controlEpoch").GetInt64(), b.GetProperty("action").GetString()!, ctx.RequestAborted);
            return Results.Json(result, statusCode: JsonSerializer.SerializeToElement(result).GetProperty("state").GetString() == "pausing" ? 202 : 200);
        });
        group.MapPost("/{id}/viewer-control-status", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "lease"]);
            return Results.Json(viewer.ControlStatus(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("lease").GetString()!));
        });
        group.MapPost("/{id}/viewer-ack", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "lease", "controlEpoch", "transition", "state"]);
            return Results.Json(viewer.Ack(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("lease").GetString()!, b.GetProperty("controlEpoch").GetInt64(), b.GetProperty("transition").GetString()!, b.GetProperty("state").GetString()!));
        });
        group.MapPost("/{id}/viewer-close", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "lease", "controlEpoch"]);
            viewer.Close(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("lease").GetString()!, b.GetProperty("controlEpoch").GetInt64()); return Results.Json(new { closed = true });
        });
        group.MapPost("/{id}/viewer-event", async (HttpContext ctx, string id, BrowserTurnStore store, NativeViewer viewer) => {
            var owner = (string)ctx.Items["chatOwner"]!; store.Read(owner, id); var b = await Body(ctx, ["sessionId", "state"], ["reason"]);
            viewer.Event(owner, id, b.GetProperty("sessionId").GetString()!, b.GetProperty("state").GetString()!, b.TryGetProperty("reason", out var reason) ? reason.GetString() : null); return Results.Json(new { accepted = true });
        });
    }
    private static async Task<JsonElement> Body(HttpContext ctx, string[] fields, string[]? optional = null)
    {
        if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
        using var json = await JsonDocument.ParseAsync(new BrowserChat.LimitedReadStream(ctx.Request.Body, 12000), cancellationToken: ctx.RequestAborted);
        var b = json.RootElement;
        if (b.ValueKind != JsonValueKind.Object || b.EnumerateObject().Any(p => !fields.Contains(p.Name) && !(optional ?? []).Contains(p.Name)) || (optional ?? []).Any(f => b.TryGetProperty(f, out var p) && (p.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(p.GetString()))) || fields.Any(f => !b.TryGetProperty(f, out var p) || (f == "controlEpoch" ? p.ValueKind != JsonValueKind.Number || !p.TryGetInt64(out _) : p.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(p.GetString()))))
            throw new BrowserPolicyException(400, "viewer_request_invalid");
        return b.Clone();
    }
}
internal interface IAriTokenProvider { Task<string> GetAriTokenAsync(CancellationToken ct = default); }
internal static class AriCredential
{
    internal const string Resource = "90ecec28-f5a6-42b3-9bde-dae1ca98f8b5";
    internal static DateTimeOffset Expires(string bearer)
    {
        try
        {
            if (bearer.Length > 32000) throw new FormatException();
            var parts = bearer.Split('.'); if (parts.Length != 3) throw new FormatException();
            var payload = parts[1].Replace('-', '+').Replace('_', '/'); payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload));
            var b = json.RootElement;
            if (b.GetProperty("aud").GetString() != Resource) throw new FormatException();
            var expires = DateTimeOffset.FromUnixTimeSeconds(b.GetProperty("exp").GetInt64());
            if (expires <= DateTimeOffset.UtcNow.AddSeconds(30)) throw new FormatException();
            // Local disposal deadline may be shorter; this does NOT revoke/shorten the Entra bearer.
            return expires < DateTimeOffset.UtcNow.AddMinutes(15) ? expires : DateTimeOffset.UtcNow.AddMinutes(15);
        }
        catch (Exception) { throw new BrowserPolicyException(502, "ari_credential_invalid"); }
    }
}
