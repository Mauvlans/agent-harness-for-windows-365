using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;
public sealed class NativeViewerTests
{
    private sealed class Logs : ILoggerProvider
    {
        internal readonly List<string> Lines = new();
        public ILogger CreateLogger(string name) => new Capture(Lines); public void Dispose() {}
        private sealed class Capture(List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level,EventId id,TState state,Exception? ex,Func<TState,Exception?,string> format) { lock(lines) lines.Add(format(state,ex)+(ex?.ToString()??"")); }
        }
    }
    private sealed class Ari : IAriTokenProvider
    {
        internal int Calls; internal bool Fail; internal Func<Task>? Before;
        internal static readonly string Token = "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { aud = AriCredential.Resource, exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), marker = "SYNTHETIC-ARI-ONLY" })).TrimEnd('=').Replace('+','-').Replace('/','_') + ".fixture";
        public async Task<string> GetAriTokenAsync(CancellationToken ct = default) { Calls++; if (Before is not null) await Before(); if (Fail) throw new InvalidOperationException(Token); return Token; }
    }
    private sealed class Details : ICloudSessionMcpTransport
    {
        internal int Calls; internal string Sid = "saved-id";
        public Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null)
        {
            Assert.Equal("mcp_W365ComputerUse_GetSessionDetails", name); Assert.Equal("saved-id", args["sessionId"]); Calls++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { structuredContent = new { sessionId = Sid, screenShareUrl = "https://ari.fixture.invalid/computers/c1/screenshare?api-version=2025-01-01&opaque=a%2Bb" } }));
        }
    }
    private static string Live(BrowserChatEndpointsTests.Fixture f, JsonElement me)
    {
        var id = me.GetProperty("conversationId").GetString()!;
        var journal = f.Services.GetRequiredService<CloudSessionJournal>();
        var row = journal.Reserve("22222222-2222-2222-2222-222222222222", id, "pool", "33333333-3333-3333-3333-333333333333", Guid.NewGuid().ToString());
        journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" }); return id;
    }
    private static async Task<JsonElement> Ticket(BrowserChatEndpointsTests.Fixture f, string id) => await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ticket", new { sessionId = "saved-id" })).Content.ReadFromJsonAsync<JsonElement>();
    private static Task<HttpResponseMessage> Redeem(BrowserChatEndpointsTests.Fixture f, string id, JsonElement ticket) => f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-redeem", new { sessionId = "saved-id", ticket = ticket.GetProperty("ticket").GetString() });
    [Fact]
    public async Task BearerOnlyAppearsInOnceOnlyRedemptionNeverJournalActivityOrOtherRoutes()
    {
        var ari = new Ari(); var details = new Details(); var logs = new Logs();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames: details, ari: ari, logs: logs);
        var me = await f.Login(); var id = Live(f, me); var ticket = await Ticket(f,id);
        Assert.DoesNotContain(Ari.Token, ticket.ToString());
        var response = await Redeem(f,id,ticket); Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        Assert.Contains("no-store",response.Headers.CacheControl!.ToString());
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal(Ari.Token,payload.GetProperty("ariToken").GetString());
        Assert.Equal("https://ari.fixture.invalid/computers/c1?api-version=2025-01-01&opaque=a%2Bb",payload.GetProperty("computerUrl").GetString());
        foreach (var route in new[]{"/ui/me",$"/ui/conversations/{id}",$"/ui/conversations/{id}/session","/ui/activity"}) Assert.DoesNotContain(Ari.Token, await f.Http.GetStringAsync(route));
        Assert.DoesNotContain(Ari.Token,JsonSerializer.Serialize(f.Services.GetRequiredService<CloudSessionJournal>().Read("22222222-2222-2222-2222-222222222222",id)));
        Assert.DoesNotContain(Ari.Token,File.ReadAllText(Path.Combine(f.StatePath,"sessions","sessions.json")));
        Assert.DoesNotContain(Ari.Token,string.Join("\n",logs.Lines));
        var replay=await Redeem(f,id,ticket); Assert.Equal(HttpStatusCode.Conflict,replay.StatusCode); Assert.Contains("viewer_ticket_invalid",await replay.Content.ReadAsStringAsync()); Assert.Equal(1,ari.Calls); Assert.Equal(1,details.Calls);
    }
    [Theory]
    [InlineData("anonymous",401)] [InlineData("csrf",403)] [InlineData("origin",403)] [InlineData("conversation",404)] [InlineData("session",409)]
    public async Task InvalidRedemptionHasNoCredentialEffect(string kind, int status)
    {
        var ari = new Ari(); await using var f = await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:ari);
        var me=await f.Login(); var id=Live(f,me); var ticket=await Ticket(f,id);
        if(kind=="anonymous") { using var http=new HttpClient{BaseAddress=f.Http.BaseAddress}; Assert.Equal(status,(int)(await http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-redeem",new{sessionId="saved-id",ticket=ticket.GetProperty("ticket").GetString()})).StatusCode); return; }
        if(kind=="csrf") f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        if(kind=="origin") { f.Http.DefaultRequestHeaders.Remove("Origin"); f.Http.DefaultRequestHeaders.Add("Origin","https://evil.invalid"); }
        if(kind=="conversation") id=Guid.NewGuid().ToString();
        var response=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-redeem",new{sessionId=kind=="session"?"wrong-id":"saved-id",ticket=ticket.GetProperty("ticket").GetString()});
        Assert.Equal(status,(int)response.StatusCode); Assert.Equal(0,ari.Calls);
    }
    [Fact]
    public async Task CrossPresenterTicketCannotRedeemEvenWithAnAllowedPrincipal()
    {
        var path=Path.Combine(Path.GetTempPath(),"native-owner-"+Guid.NewGuid());
        try {
            using var journal=new CloudSessionJournal(path); var config=new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:AgentUserId"]="agent"}).Build();
            using var services=new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider(); var viewer=new NativeViewer(journal,config,services);
            var row=journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString()); journal.Update(row with{State="Live",SessionId="saved-id",Attempted=true});
            var ticket=JsonSerializer.SerializeToElement(viewer.Ticket("owner","conversation","saved-id")).GetProperty("ticket").GetString()!;
            var ex=await Assert.ThrowsAsync<BrowserPolicyException>(()=>viewer.Redeem("other-allowed-presenter","conversation","saved-id",ticket,default)); Assert.Equal("viewer_ticket_invalid",ex.Message);
        } finally {Directory.Delete(path,true);}
    }
    [Fact]
    public async Task TakeDrainAckReturnAndEpochCannotBeBypassedOrReplayed()
    {
        var ari=new Ari(); await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:ari);
        var me=await f.Login(); var id=Live(f,me); var payload=await (await Redeem(f,id,await Ticket(f,id))).Content.ReadFromJsonAsync<JsonElement>(); var lease=payload.GetProperty("lease").GetString();
        var journal=f.Services.GetRequiredService<CloudSessionJournal>(); var row=journal.Read("22222222-2222-2222-2222-222222222222",id)!;
        var finish=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously); var flight=journal.DispatchDesktop(row,false,null,()=>finish.Task);
        var prepare=f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=0,action="take"});
        for(var n=0;n<100&&!journal.Read(row.Owner,id)!.HumanControl;n++) await Task.Delay(10);
        Assert.True(journal.Read(row.Owner,id)!.HumanControl);
        var early = await prepare.WaitAsync(TimeSpan.FromSeconds(2)); Assert.Equal(HttpStatusCode.Accepted, early.StatusCode);
        var pausing = await early.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal("pausing", pausing.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",new{sessionId="saved-id",lease,controlEpoch=pausing.GetProperty("controlEpoch").GetInt64(),transition=pausing.GetProperty("transition").GetString(),state="controlling"})).StatusCode);
        finish.SetResult(1); await flight; var take=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=pausing.GetProperty("controlEpoch").GetInt64(),action="take"})).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ready",take.GetProperty("state").GetString()); var epoch=take.GetProperty("controlEpoch").GetInt64(); var transition=take.GetProperty("transition").GetString();
        Assert.Equal("desktop_control_changed",(await Assert.ThrowsAsync<BrowserPolicyException>(()=>journal.DispatchDesktop(row,false,null,()=>Task.FromResult(1)))).Message);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/control",new{sessionId="saved-id",controlOwner="agent"})).StatusCode);
        var ackBody=new{sessionId="saved-id",lease,controlEpoch=epoch,transition,state="controlling"};
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",ackBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",ackBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=0,action="release"})).StatusCode);
        var release=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=epoch,action="release"})).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(journal.Read(row.Owner,id)!.HumanControl);
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",new{sessionId="saved-id",lease,controlEpoch=epoch,transition=release.GetProperty("transition").GetString(),state="view-only"})).StatusCode);
        Assert.False(journal.Read(row.Owner,id)!.HumanControl); Assert.Equal(epoch+1,journal.Read(row.Owner,id)!.ControlEpoch);
        Assert.Equal("desktop_control_changed",(await Assert.ThrowsAsync<BrowserPolicyException>(()=>journal.DispatchDesktop(row,false,null,()=>Task.FromResult(1)))).Message);
    }
    private sealed class SlowDesktop : ICloudSessionMcpTransport
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public async Task<JsonElement> CallAsync(string name,IReadOnlyDictionary<string,object?> args,CancellationToken ct,ICloudSessionStartDispatch? dispatch=null)
        {
            if(name=="mcp_W365ComputerUse_GetSessionDetails")return await new Details().CallAsync(name,args,ct);
            return await dispatch!.SendAsync(async()=>{Calls++;Started.SetResult();await Task.Delay(14000,ct);return JsonSerializer.SerializeToElement(new{content=new[]{new{type="text",text="Navigation completed."}}});});
        }
    }
    [Fact]
    public async Task ExactLiveSequenceFourteenSecondToolReturns202ThenReadyWithRealOutcome()
    {
        var transport=new SlowDesktop();await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:transport,ari:new Ari());
        var id=Live(f,await f.Login());var payload=await (await Redeem(f,id,await Ticket(f,id))).Content.ReadFromJsonAsync<JsonElement>();var lease=payload.GetProperty("lease").GetString();
        var journal=f.Services.GetRequiredService<CloudSessionJournal>();var row=journal.Read("22222222-2222-2222-2222-222222222222",id)!;
        var desktop=f.Services.GetRequiredService<CloudDesktop>();var flight=desktop.InvokeAsync(row,"browser_navigate",JsonSerializer.SerializeToElement(new{url="https://learn.microsoft.com"}),default);await transport.Started.Task;
        var response=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=0,action="take"}).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);var prepare=await response.Content.ReadFromJsonAsync<JsonElement>();Assert.Equal("pausing",prepare.GetProperty("state").GetString());
        await Task.Delay(11000);var status=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control-status",new{sessionId="saved-id",lease})).Content.ReadFromJsonAsync<JsonElement>();Assert.Equal("pausing",status.GetProperty("state").GetString());Assert.False(flight.IsCompleted);
        var result=await flight;Assert.Contains("Navigation completed",result.Text);Assert.True(result.Paused);Assert.True(journal.DesktopIdle(row.Key));
        status=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control-status",new{sessionId="saved-id",lease})).Content.ReadFromJsonAsync<JsonElement>();Assert.Equal("ready",status.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",new{sessionId="saved-id",lease,controlEpoch=status.GetProperty("controlEpoch").GetInt64(),transition=status.GetProperty("transition").GetString(),state="controlling"})).StatusCode);
        Assert.Equal(1,transport.Calls);Assert.Equal(0,f.Session.Checkouts);
    }
    [Fact]
    public async Task ReconnectReplacesLeaseButKeepsPauseUntilExplicitSdkReleaseAck()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:new Ari());
        var id=Live(f,await f.Login());var payload=await (await Redeem(f,id,await Ticket(f,id))).Content.ReadFromJsonAsync<JsonElement>();
        var lease=payload.GetProperty("lease").GetString();var journal=f.Services.GetRequiredService<CloudSessionJournal>();
        var take=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease,controlEpoch=0,action="take"})).Content.ReadFromJsonAsync<JsonElement>();
        var epoch=take.GetProperty("controlEpoch").GetInt64();
        var response=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-reconnect",new{sessionId="saved-id"});Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var ticket=await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(journal.Read("22222222-2222-2222-2222-222222222222",id)!.HumanControl);
        Assert.True(journal.Read("22222222-2222-2222-2222-222222222222",id)!.NativeViewerBound);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/control",new{sessionId="saved-id",controlOwner="agent"})).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",new{sessionId="saved-id",lease,controlEpoch=epoch,transition=take.GetProperty("transition").GetString(),state="controlling"})).StatusCode);
        await Task.Delay(3100);var fresh=await (await Redeem(f,id,ticket)).Content.ReadFromJsonAsync<JsonElement>();
        var newLease=fresh.GetProperty("lease").GetString();var newEpoch=fresh.GetProperty("controlEpoch").GetInt64();Assert.True(newEpoch>epoch);Assert.NotEqual(lease,newLease);
        var release=await (await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-control",new{sessionId="saved-id",lease=newLease,controlEpoch=newEpoch,action="release"})).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(journal.Read("22222222-2222-2222-2222-222222222222",id)!.HumanControl);
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ack",new{sessionId="saved-id",lease=newLease,controlEpoch=newEpoch,transition=release.GetProperty("transition").GetString(),state="view-only"})).StatusCode);
        Assert.False(journal.Read("22222222-2222-2222-2222-222222222222",id)!.HumanControl);Assert.Equal(0,f.Session.Checkouts);
    }
    [Theory]
    [InlineData("viewer-control-status")] [InlineData("viewer-reconnect")]
    public async Task RecoveryRoutesRequirePresenterOriginCsrfAndExactSession(string route)
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:new Ari());var id=Live(f,await f.Login());
        var payload=await (await Redeem(f,id,await Ticket(f,id))).Content.ReadFromJsonAsync<JsonElement>();var lease=payload.GetProperty("lease").GetString();
        object Body(string session)=>route=="viewer-reconnect"?new{sessionId=session}:(object)new{sessionId=session,lease};
        using var anonymous=new HttpClient{BaseAddress=f.Http.BaseAddress};Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.PostAsJsonAsync($"/ui/conversations/{id}/{route}",Body("saved-id"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/{route}",Body("wrong-id"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await f.Http.PostAsJsonAsync($"/ui/conversations/{Guid.NewGuid()}/{route}",Body("saved-id"))).StatusCode);
        f.Http.DefaultRequestHeaders.Remove("Origin");f.Http.DefaultRequestHeaders.Add("Origin","https://evil.invalid");Assert.Equal(HttpStatusCode.Forbidden,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/{route}",Body("saved-id"))).StatusCode);
        f.Http.DefaultRequestHeaders.Remove("Origin");f.Http.DefaultRequestHeaders.Add("Origin",f.Http.BaseAddress!.GetLeftPart(UriPartial.Authority));f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");Assert.Equal(HttpStatusCode.Forbidden,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/{route}",Body("saved-id"))).StatusCode);
        Assert.Equal(0,f.Session.Checkouts);
    }
    [Fact]
    public async Task FailedIssuanceBurnsTicketAndRedactsUpstreamException()
    {
        var ari=new Ari{Fail=true}; await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:ari);
        var me=await f.Login();var id=Live(f,me);var ticket=await Ticket(f,id);var response=await Redeem(f,id,ticket);
        Assert.Equal(HttpStatusCode.BadGateway,response.StatusCode); Assert.Contains("native_viewer_issuance_unavailable",await response.Content.ReadAsStringAsync()); Assert.DoesNotContain(Ari.Token,await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict,(await Redeem(f,id,ticket)).StatusCode);Assert.Equal(1,ari.Calls);
    }
    [Fact]
    public async Task EndDuringIssuanceDiscardsBearerAndDoesNotBindViewer()
    {
        var ari=new Ari();await using var f=await BrowserChatEndpointsTests.Fixture.Start(frames:new Details(),ari:ari);
        var me=await f.Login();var id=Live(f,me);var journal=f.Services.GetRequiredService<CloudSessionJournal>();ari.Before=()=>{journal.RequestEnd("22222222-2222-2222-2222-222222222222",id);return Task.CompletedTask;};
        var response=await Redeem(f,id,await Ticket(f,id));Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);Assert.DoesNotContain(Ari.Token,await response.Content.ReadAsStringAsync());Assert.False(journal.Read("22222222-2222-2222-2222-222222222222",id)!.NativeViewerBound);
    }
    [Theory]
    [InlineData("http://ari.invalid/computers/c/screenshare?api-version=1")]
    [InlineData("https://ari.invalid/computers/c?api-version=1")]
    [InlineData("https://ari.invalid/computers/c/screenshare")]
    [InlineData("https://user:secret@ari.invalid/computers/c/screenshare?api-version=1")]
    public void InvalidComputerLinksFailClosed(string link) => Assert.Equal("native_viewer_link_invalid",Assert.Throws<BrowserPolicyException>(()=>NativeViewer.ComputerUrl(link)).Message);
    [Fact]
    public async Task TabViewerEventsRequireLiveSessionAndDeduplicateWrites()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();var me=await f.Login();var id=Live(f,me);
        var body=new{sessionId="saved-id",state="fallback",reason="sdk_load_failed"};
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-event",body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-event",body)).StatusCode);
        Assert.Single(f.Services.GetRequiredService<BrowserTurnStore>().ReadActivity("22222222-2222-2222-2222-222222222222",id),a=>a.Kind=="ViewerFallback");
        Assert.Equal("sdk_load_failed",f.Services.GetRequiredService<BrowserTurnStore>().ReadActivity("22222222-2222-2222-2222-222222222222",id).Single(a=>a.Kind=="ViewerFallback").Detail);
        var unsafeEvent=await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-event",new{sessionId="saved-id",state="fallback",reason="https://credential.invalid/?token=secret"});
        Assert.Equal(HttpStatusCode.BadRequest,unsafeEvent.StatusCode);Assert.DoesNotContain("credential.invalid",await f.Http.GetStringAsync("/ui/activity"));
        Assert.Equal(HttpStatusCode.Conflict,(await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-event",new{sessionId="wrong",state="fallback"})).StatusCode);
    }
    [Fact]
    public async Task ViewOnlyBindingRecoversAfterLeaseExpiryOrProcessRestart()
    {
        var path=Path.Combine(Path.GetTempPath(),"native-expiry-"+Guid.NewGuid());
        try {
            using var journal=new CloudSessionJournal(path);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:AgentUserId"]="agent"}).Build();
            using var provider=new ServiceCollection().AddSingleton<ICloudSessionMcpTransport>(new Details()).AddSingleton<IAriTokenProvider>(new Ari()).BuildServiceProvider();
            var now=DateTimeOffset.UtcNow;var viewer=new NativeViewer(journal,config,provider,()=>now);
            var row=journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString());journal.Update(row with{State="Live",SessionId="saved-id",Attempted=true});
            var ticket=JsonSerializer.SerializeToElement(viewer.Ticket("owner","conversation","saved-id")).GetProperty("ticket").GetString()!;
            var payload=JsonSerializer.SerializeToElement(await viewer.Redeem("owner","conversation","saved-id",ticket,default));
            now=now.AddMinutes(16);viewer.Close("owner","conversation","saved-id",payload.GetProperty("lease").GetString()!,0);
            Assert.False(journal.Read("owner","conversation")!.NativeViewerBound);
            journal.BindNative("owner","conversation","saved-id",0);var restarted=new NativeViewer(journal,config,provider);
            Assert.NotNull(restarted.Ticket("owner","conversation","saved-id"));Assert.False(journal.Read("owner","conversation")!.NativeViewerBound);
        } finally {Directory.Delete(path,true);}
    }
    [Fact]
    public async Task AriOwnerReceiptNeverEmitsCredentialOrExceptionText()
    {
        var config=new ConfigurationBuilder().Build();using var writer=new StringWriter();
        Assert.Equal(0,await AriReadiness.RunAsync(config,writer,new Ari())); Assert.Contains("\"ariReady\":true",writer.ToString());Assert.DoesNotContain(Ari.Token,writer.ToString());
        writer.GetStringBuilder().Clear();Assert.Equal(2,await AriReadiness.RunAsync(config,writer,new Ari{Fail=true}));Assert.Contains("\"ariReady\":false",writer.ToString());Assert.DoesNotContain(Ari.Token,writer.ToString());
    }
    [Fact]
    public async Task LostViewerInHumanModeStaysDurablyBlockedAfterRestart()
    {
        var path=Path.Combine(Path.GetTempPath(),"native-restart-"+Guid.NewGuid());
        try {
            using(var journal=new CloudSessionJournal(path)) {
                var row=journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString());journal.Update(row with{State="Live",SessionId="saved-id",Attempted=true});
                journal.BindNative("owner","conversation","saved-id",0);row=journal.SetControl("owner","conversation","saved-id",true);journal.UnbindNative("owner","conversation","saved-id",row.ControlEpoch);
                Assert.True(journal.Read("owner","conversation")!.NativeViewerBound);
            }
            using var reopened=new CloudSessionJournal(path);Assert.True(reopened.Read("owner","conversation")!.HumanControl);Assert.Equal("native_release_ack_required",Assert.Throws<BrowserPolicyException>(()=>reopened.SetControl("owner","conversation","saved-id",false)).Message);
        } finally{Directory.Delete(path,true);}
    }
    [Fact]
    public async Task WorkspaceCspAllowsOnlyPinnedSdkAndPreservesNoEmbedding()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();
        var response=await f.Http.GetAsync("/ui/me");
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        var csp=Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'self';",csp);
        Assert.Contains("frame-src https://packages.global.cloudinferenceplatform.azure.com",csp);
        Assert.Contains("frame-ancestors 'none'",csp); Assert.Contains("connect-src 'self'",csp);Assert.DoesNotContain("unsafe-inline",csp);Assert.DoesNotContain("*",csp);
    }
    [Fact]
    public async Task TicketSurfaceRequiresSavedLiveSession()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString()!;
        var response = await f.Http.PostAsJsonAsync($"/ui/conversations/{id}/viewer-ticket", new { sessionId = "saved-id" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("session_not_viewable", await response.Content.ReadAsStringAsync());
    }
}
