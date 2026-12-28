using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;

public sealed class CloudSessionRecoveryTests
{
    private sealed class Details : ICloudSessionMcpTransport
    {
        internal int Calls; internal string Variant="valid";
        public Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null)
        {
            Assert.Equal("mcp_W365ComputerUse_GetSessionDetails",name); Assert.Equal("exact-saved-id",args["sessionId"]); Calls++;
            return Task.FromResult(Variant=="error"?JsonSerializer.SerializeToElement(new{isError=true,content=new[]{new{type="text",text="provider-raw-secret"}}})
                :JsonSerializer.SerializeToElement(new { structuredContent = new { sessionId=Variant=="wrong-id"?"other":"exact-saved-id", status=Variant=="live"?"Ready":Variant=="unknown"?"other":"Released" } }));
        }
    }
    private sealed class Pool : IStudioPoolAuthority
    {
        internal int Calls; internal int Active; internal int Available=1;
        public Task<ReleaseObservation?> ReadAsync(CloudSessionReceipt row,CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(StudioPoolAuthority.Parse(row,JsonSerializer.SerializeToElement(new { id=row.Pool,sessionUsage=new { activeSessionsCount=Active,availableSessionsCount=Available } })));
        }
    }
    private static CloudSessionReceipt Unknown(BrowserChatEndpointsTests.Fixture f,string id,bool known=false,string? owner=null)
    {
        var j=f.Services.GetRequiredService<CloudSessionJournal>();
        var r=j.Reserve(owner??"22222222-2222-2222-2222-222222222222",id,"e5e5e5e5-0000-4000-8000-00000000e001","33333333-3333-3333-3333-333333333333",Guid.NewGuid().ToString());
        return j.Update(r with { State="Unknown",Attempted=true,SessionId=known?"exact-saved-id":null,EndRequested=known,EndAttempted=known });
    }
    [Theory]
    [InlineData("valid",200)] [InlineData("csrf",403)] [InlineData("origin",403)] [InlineData("anonymous",401)]
    [InlineData("owner",404)] [InlineData("key",404)] [InlineData("injected-evidence",400)]
    public async Task MissingIdRequiresStudioPoolEvidenceAndOwnerGuardsBeforeAuthority(string kind,int expected)
    {
        var pool=new Pool();var details=new Details();
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:details,poolAuthority:pool);
        var me=await f.Login();var id=me.GetProperty("conversationId").GetString()!;
        var row=Unknown(f,id,owner:kind=="owner"?"other-allowed-presenter":null);
        if(kind=="csrf")f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        if(kind=="origin"){f.Http.DefaultRequestHeaders.Remove("Origin");f.Http.DefaultRequestHeaders.Add("Origin","https://evil.invalid");}
        using var anonymous=new HttpClient { BaseAddress=f.Http.BaseAddress };
        var http=kind=="anonymous"?anonymous:f.Http;
        var response=await http.PostAsJsonAsync($"/ui/conversations/{id}/verify-release",kind=="injected-evidence"?(object)new{sessionKey=row.Key,active=0}:new{sessionKey=kind=="key"?Guid.NewGuid().ToString():row.Key});
        Assert.Equal(expected,(int)response.StatusCode);
        Assert.Equal(expected==200?1:0,pool.Calls);Assert.Equal(0,details.Calls);
        if(expected!=200)return;
        var evidence=await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(evidence.GetProperty("canConfirm").GetBoolean());Assert.Equal("Not allocated",evidence.GetProperty("outcome").GetString());
        var body=new{sessionKey=row.Key,proof=evidence.GetProperty("proof").GetString(),outcome="Not allocated"};
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/confirm-release",body)).StatusCode);
        var j=f.Services.GetRequiredService<CloudSessionJournal>();var saved=j.Read(row.Owner,id)!;
        Assert.Equal("Ended-NotAllocated",saved.State);Assert.NotNull(saved.Reconciliation);
        Assert.Contains("graph-pool-sessionUsage",File.ReadAllText(Path.Combine(f.StatePath,"sessions","sessions.json")));
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/confirm-release",body)).StatusCode);
        Assert.Equal(0,f.Session.Checkouts);Assert.Equal(0,f.Session.Checkins);
    }
    [Theory]
    [InlineData("active")] [InlineData("resetting")] [InlineData("changed")] [InlineData("forged")] [InlineData("mismatched-outcome")]
    public async Task ActiveResettingStaleOrForgedEvidenceCannotRelease(string kind)
    {
        var pool=new Pool { Active=kind=="active"?1:0,Available=kind=="resetting"?0:1 };var details=new Details();
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:details,poolAuthority:pool);
        var me=await f.Login();var id=me.GetProperty("conversationId").GetString()!;var row=Unknown(f,id,true);
        var e=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/verify-release",new{sessionKey=row.Key})).Content.ReadFromJsonAsync<JsonElement>();
        if(kind is "active" or "resetting")Assert.False(e.GetProperty("canConfirm").GetBoolean());
        if(kind=="changed")pool.Active=1;
        var response=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/confirm-release",new { sessionKey=row.Key,proof=kind=="forged"?"forged":e.GetProperty("proof").GetString(),outcome=kind=="mismatched-outcome"?"Not allocated":"Released" });
        Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);Assert.Equal(0,details.Calls);
        Assert.Equal("Unknown",f.Services.GetRequiredService<CloudSessionJournal>().Read(row.Owner,id)!.State);
    }
    [Fact]
    public async Task NoIdWithoutPoolPermissionStaysUnknownAndNamesInstallerRemediation()
    {
        var details=new Details();await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:details);
        var me=await f.Login();var id=me.GetProperty("conversationId").GetString()!;var row=Unknown(f,id);
        var e=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/verify-release",new{sessionKey=row.Key})).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(e.GetProperty("canConfirm").GetBoolean());Assert.Contains("CloudPC.Read.All",e.GetProperty("note").GetString());Assert.Equal(0,details.Calls);
    }
    [Theory]
    [InlineData("error")] [InlineData("wrong-id")] [InlineData("live")] [InlineData("unknown")]
    public async Task McpFailureMismatchedIdOrLiveIsNeverReleaseEvidence(string variant)
    {
        var details=new Details {Variant=variant};await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:details);
        var me=await f.Login();var id=me.GetProperty("conversationId").GetString()!;var row=Unknown(f,id,true);
        var text=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/verify-release",new{sessionKey=row.Key})).Content.ReadAsStringAsync();
        using var e=JsonDocument.Parse(text);Assert.False(e.RootElement.GetProperty("canConfirm").GetBoolean());Assert.DoesNotContain("provider-raw-secret",text);
        Assert.Equal("Unknown",f.Services.GetRequiredService<CloudSessionJournal>().Read(row.Owner,id)!.State);
    }
    private sealed class GraphTokens : IStudioGraphTokenProvider
    {
        public Task<string> GetGraphTokenAsync(CancellationToken ct=default)=>Task.FromResult("synthetic-studio-only-credential");
    }
    private sealed class GraphWire(string variant,string pool) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get,request.Method);
            Assert.Equal("https://graph.microsoft.com/beta/deviceManagement/virtualEndpoint/cloudPcPools/"+pool,request.RequestUri!.AbsoluteUri);
            Assert.Equal("synthetic-studio-only-credential",request.Headers.Authorization!.Parameter);
            // Live 2026-12-15: the Cloud PC App Gateway returned HTML 403 to a scripted default User-Agent.
            Assert.Contains("AgentHarness/",request.Headers.UserAgent.ToString());
            return Task.FromResult(new HttpResponseMessage(variant=="403"?HttpStatusCode.Forbidden:variant=="redirect"?HttpStatusCode.Redirect:HttpStatusCode.OK) {
                Content=variant=="oversize"?new StringContent(new string('x',70000)):JsonContent.Create(new {
                    id=variant=="wrong-pool"?Guid.NewGuid().ToString():pool,
                    sessionUsage=variant=="missing"?(object)new{}:new {activeSessionsCount=variant=="active"?1:0,availableSessionsCount=variant=="resetting"?0:1},
                    arbitrarySecret="provider-raw-secret-never-return"
                }) });
        }
    }
    [Theory]
    [InlineData("valid",true)] [InlineData("403",false)] [InlineData("redirect",false)] [InlineData("wrong-pool",false)]
    [InlineData("missing",false)] [InlineData("oversize",false)] [InlineData("active",true)] [InlineData("resetting",true)]
    public async Task StudioGraphReadsExactPoolWithOwnCredentialAndBoundsEvidence(string variant,bool observed)
    {
        using var services=new ServiceCollection().AddSingleton<IStudioGraphTokenProvider,GraphTokens>().BuildServiceProvider();
        var row=new CloudSessionReceipt("owner","c",Guid.NewGuid().ToString(),"agent",Guid.NewGuid().ToString(),"Unknown",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,Attempted:true);
        var reader=new StudioPoolAuthority(services,new GraphWire(variant,row.Pool));
        var result=await reader.ReadAsync(row,default);Assert.Equal(observed,result is not null);
        if(result is null)return;
        Assert.Equal(variant is "active" or "resetting"?"Unverified":"Not allocated",result.Outcome);
        var text=JsonSerializer.Serialize(result);Assert.DoesNotContain("provider-raw-secret",text);Assert.DoesNotContain("synthetic-studio-only-credential",text);
    }
    [Fact]
    public async Task OwnerVerifiesExactSavedSessionThenConfirmsServerEvidenceWithoutAnyStartOrEnd()
    {
        var details = new Details();
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:details);
        var me=await f.Login(); var id=me.GetProperty("conversationId").GetString()!;
        var journal=f.Services.GetRequiredService<CloudSessionJournal>();
        var row=journal.Reserve("22222222-2222-2222-2222-222222222222",id,"e5e5e5e5-0000-4000-8000-00000000e001","33333333-3333-3333-3333-333333333333",Guid.NewGuid().ToString());
        journal.Update(row with { State="Unknown",Attempted=true,SessionId="exact-saved-id",EndRequested=true,EndAttempted=true });
        var verify=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/verify-release",new { sessionKey=row.Key });
        Assert.Equal(HttpStatusCode.OK,verify.StatusCode);
        var evidence=await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Released",evidence.GetProperty("outcome").GetString());
        Assert.Equal("mcp-exact-session",evidence.GetProperty("source").GetString());
        Assert.Equal("Unknown",journal.Read(row.Owner,id)!.State);
        var confirm=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/confirm-release",new { sessionKey=row.Key, proof=evidence.GetProperty("proof").GetString(), outcome="Released" });
        Assert.Equal(HttpStatusCode.OK,confirm.StatusCode);
        var saved=journal.Read(row.Owner,id)!;
        Assert.Equal("Ended-Released",saved.State);Assert.Equal(row.Owner,saved.Reconciliation!.Operator);
        Assert.Equal("mcp-exact-session",saved.Reconciliation.Source);Assert.Equal("exact-saved-id",saved.SessionId);
        Assert.Equal(2,details.Calls);Assert.Equal(0,f.Session.Checkouts);Assert.Equal(0,f.Session.Checkins);
        Assert.Empty(journal.Outstanding());
    }
    [Theory]
    [InlineData("valid","ok")] [InlineData("403","unavailable")] [InlineData("missing","unavailable")]
    public async Task ReadinessReportsPoolReadWithoutFailingOrLeakingProviderText(string variant,string expected)
    {
        var pool=Guid.NewGuid().ToString();
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Frontend:SessionPoolId"]=pool }).Build();
        using var http=new HttpClient(new GraphWire(variant,pool));
        var result=JsonSerializer.Serialize(await RuntimeReadiness.CheckPoolReadAsync(config,http,()=>Task.FromResult("synthetic-studio-only-credential"),default));
        Assert.Contains($"\"status\":\"{expected}\"",result);
        if(variant=="403") Assert.Contains("http_403",result);
        Assert.DoesNotContain("provider-raw-secret",result);Assert.DoesNotContain("synthetic-studio-only-credential",result);
    }
    [Fact]
    public async Task ReadinessPoolReadIsNotConfiguredWithoutExactPoolId()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>()).Build();
        var result=JsonSerializer.Serialize(await RuntimeReadiness.CheckPoolReadAsync(config,new HttpClient(),()=>throw new InvalidOperationException(),default));
        Assert.Contains("not_configured",result);
    }
}
