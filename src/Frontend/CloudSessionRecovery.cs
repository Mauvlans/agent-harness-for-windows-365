using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentHarness.Frontend;

internal sealed record ReleaseObservation(string Source, string Outcome, DateTimeOffset ObservedAt,
    int? Active = null, int? Available = null, string? RemoteStatus = null, string? Note = null);
internal interface IStudioPoolAuthority
{
    Task<ReleaseObservation?> ReadAsync(CloudSessionReceipt row, CancellationToken ct);
}
internal interface IStudioGraphTokenProvider { Task<string> GetGraphTokenAsync(CancellationToken ct = default); }

// Only Studio's configured agent identity may supply the Graph token. No CLI/default
// credentials, operator account, browser authority fields, or configurable Graph URL.
internal sealed class StudioPoolAuthority(IServiceProvider services) : IStudioPoolAuthority
{
    private readonly HttpMessageHandler? fixtureHandler;
    internal StudioPoolAuthority(IServiceProvider services, HttpMessageHandler handler) : this(services) { fixtureHandler=handler; }
    public async Task<ReleaseObservation?> ReadAsync(CloudSessionReceipt row, CancellationToken ct)
    {
        var tokens=services.GetService<IStudioGraphTokenProvider>();
        if(tokens is null || !Guid.TryParseExact(row.Pool,"D",out _)) return null;
        try
        {
            var token=await tokens.GetGraphTokenAsync(ct).WaitAsync(ct);
            using var http=new HttpClient(fixtureHandler ?? new HttpClientHandler { AllowAutoRedirect=false });
            return (await GetAsync(http,token,row,ct)).Observation;
        }
        catch(Exception) when(!ct.IsCancellationRequested) { return null; } // Never log provider text/token.
    }
    /// <summary>One GET of the exact configured pool. Returns the HTTP status for operator readiness output only.
    /// The Cloud PC App Gateway rejects some default/scripted User-Agents with an HTML 403, so send a fixed product UA.</summary>
    internal static async Task<(int Status,ReleaseObservation? Observation)> GetAsync(HttpClient http,string token,CloudSessionReceipt row,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://graph.microsoft.com/beta/deviceManagement/virtualEndpoint/cloudPcPools/"+Uri.EscapeDataString(row.Pool));
        request.Headers.Authorization=new("Bearer",token);
        request.Headers.TryAddWithoutValidation("User-Agent","Mozilla/5.0 (compatible; AgentHarness/1.0)");
        request.Headers.Accept.Add(new("application/json"));
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!response.IsSuccessStatusCode) return ((int)response.StatusCode,null);
        using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var doc=await JsonDocument.ParseAsync(new BrowserChat.LimitedReadStream(stream,65536),new JsonDocumentOptions { MaxDepth=16 },ct);
        return ((int)response.StatusCode,Parse(row,doc.RootElement));
    }
    internal static ReleaseObservation? Parse(CloudSessionReceipt row, JsonElement pool)
    {
        if(pool.GetProperty("id").GetString()!=row.Pool || !pool.TryGetProperty("sessionUsage",out var usage)
            || !usage.TryGetProperty("activeSessionsCount",out var a) || !a.TryGetInt32(out var active) || active<0
            || !usage.TryGetProperty("availableSessionsCount",out var v) || !v.TryGetInt32(out var available) || available<0) return null;
        return new("graph-pool-sessionUsage",active==0 && available>0 ? row.SessionId is null ? "Not allocated" : "Released" : "Unverified",DateTimeOffset.UtcNow,active,available,
            Note: "Studio identity GET of the exact configured pool. Pool-level capacity, not a session listing.");
    }
}

internal sealed class CloudSessionRecovery(CloudSessionJournal journal, IStudioPoolAuthority pool, ICloudSessionMcpTransport mcp, IConfiguration config)
{
    private sealed record Proof(CloudSessionReceipt Row, ReleaseObservation Observation, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<string,Proof> proofs=new();
    private CloudSessionReceipt Owned(string owner,string conversation,string key)
    {
        var row=journal.Read(owner,conversation);
        if(row is null || row.Key!=key) throw new BrowserPolicyException(404,"session_not_found");
        if(row.State!="Unknown" || !row.Attempted) throw new BrowserPolicyException(409,"unknown_session_required");
        if(row.AgentUser!=config["Frontend:AgentUserId"] || row.Pool!=config["Frontend:SessionPoolId"]) throw new BrowserPolicyException(409,"session_identity_mismatch");
        return row;
    }
    private async Task<ReleaseObservation> Read(CloudSessionReceipt row,CancellationToken ct)
    {
        var graph=await pool.ReadAsync(row,ct);
        if(graph is not null) return graph; // Active/resetting evidence must not be bypassed with MCP.
        if(row.SessionId is null) return new("unavailable","Unverified",DateTimeOffset.UtcNow,Note:"Studio cannot read pool sessionUsage. Enable the approval-gated CloudPC.Read.All installer choice. No saved sessionId exists for an MCP exact-session read; keep CLI as fallback.");
        try
        {
            var result=await mcp.CallAsync("mcp_W365ComputerUse_GetSessionDetails",new Dictionary<string,object?> { ["sessionId"]=row.SessionId },ct);
            var id=McpCloudSessionGateway.Property(result,"sessionId");
            var status=McpCloudSessionGateway.Property(result,"status");
            // Errors, missing IDs and metadata-only ready payloads never prove release.
            if(id!=row.SessionId) return new("mcp-exact-session","Unverified",DateTimeOffset.UtcNow,Note:"Exact-session response did not confirm the saved identity.");
            var terminal=status is "Released" or "Ended";
            return new("mcp-exact-session",terminal ? "Released" : "Unverified",DateTimeOffset.UtcNow,
                RemoteStatus:terminal ? status : status is "Ready" or "Live" or "Waiting" ? status : "unrecognized",
                Note:"GetSessionDetails for the exact saved sessionId. A generic tool error is not release evidence.");
        }
        catch(Exception) when(!ct.IsCancellationRequested) { return new("mcp-exact-session","Unverified",DateTimeOffset.UtcNow,Note:"Exact-session read unavailable, refused or ambiguous. Nothing was released or reallocated."); }
    }
    internal async Task<object> Verify(string owner,string conversation,string key,CancellationToken ct)
    {
        var row=Owned(owner,conversation,key);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var observation=await Read(row,deadline.Token);
        foreach(var old in proofs.Where(p=>p.Value.Expires<DateTimeOffset.UtcNow).ToArray()) proofs.TryRemove(old.Key,out _);
        if(proofs.Count>=100) throw new BrowserPolicyException(429,"recovery_busy");
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        proofs[token]=new(row,observation,DateTimeOffset.UtcNow.AddMinutes(2));
        return new { proof=token,observation.Source,observation.Outcome,observation.ObservedAt,observation.Active,observation.Available,observation.RemoteStatus,observation.Note,
            canConfirm=Eligible(row,observation) };
    }
    internal static bool Eligible(CloudSessionReceipt row,ReleaseObservation o) => o.Outcome=="Not allocated" && row.SessionId is null && o.Source=="graph-pool-sessionUsage"
        || o.Outcome=="Released" && row.SessionId is not null && row.EndRequested && row.EndAttempted && row.EndAttemptedAt is not null && o.ObservedAt>row.EndAttemptedAt;
    internal async Task Confirm(string owner,string conversation,string key,string token,string outcome,CancellationToken ct)
    {
        var row=Owned(owner,conversation,key);
        if(!proofs.TryGetValue(token,out var proof) || proof.Row!=row || proof.Expires<DateTimeOffset.UtcNow || proof.Observation.Outcome!=outcome || !Eligible(row,proof.Observation))
            throw new BrowserPolicyException(409,"recovery_evidence_invalid");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var fresh=await Read(row,deadline.Token); // Never release from a stale browser preview.
        if(fresh.Source!=proof.Observation.Source || fresh.Outcome!=outcome || !Eligible(row,fresh)) throw new BrowserPolicyException(409,"recovery_authority_changed");
        journal.ReconcileOwner(row,new(owner,fresh.ObservedAt,fresh.Source,row.Pool,fresh.Active??-1,fresh.Available??-1,DateTimeOffset.UtcNow,row.EndAttemptedAt,row.SessionId,fresh.RemoteStatus),outcome);
        proofs.TryRemove(token,out _);
    }
    internal static void Map(RouteGroupBuilder group)
    {
        foreach(var confirm in new[] { false,true })
            group.MapPost("/{id}/"+(confirm?"confirm-release":"verify-release"),async (HttpContext ctx,string id,BrowserTurnStore store,CloudSessionRecovery recovery) =>
            {
                var owner=(string)ctx.Items["chatOwner"]!;store.Read(owner,id);
                if(ctx.Request.ContentType?.Split(';')[0].Trim()!="application/json") throw new BrowserPolicyException(415,"json_required");
                using var doc=await JsonDocument.ParseAsync(new BrowserChat.LimitedReadStream(ctx.Request.Body,4096),cancellationToken:ctx.RequestAborted);
                var body=doc.RootElement;
                if(body.ValueKind!=JsonValueKind.Object || body.EnumerateObject().Count()!=(confirm?3:1) || !body.TryGetProperty("sessionKey",out var k) || k.ValueKind!=JsonValueKind.String || !CloudSessionJournal.ValidKey(k.GetString()!)) throw new BrowserPolicyException(400,"invalid_recovery");
                if(!confirm) return Results.Json(await recovery.Verify(owner,id,k.GetString()!,ctx.RequestAborted));
                if(!body.TryGetProperty("proof",out var proof) || proof.ValueKind!=JsonValueKind.String || !body.TryGetProperty("outcome",out var outcome) || outcome.ValueKind!=JsonValueKind.String) throw new BrowserPolicyException(400,"invalid_recovery");
                await recovery.Confirm(owner,id,k.GetString()!,proof.GetString()!,outcome.GetString()!,ctx.RequestAborted);
                return Results.Json(new { accepted=true,session=CloudSessions.Snapshot(ctx.RequestServices,owner,id) });
            });
    }
}
