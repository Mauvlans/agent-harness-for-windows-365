using AgentHarness.Frontend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
namespace AgentHarness.Tests;
public sealed class SessionRecordingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData("file")]
    [InlineData("corrupt")]
    public async Task InvalidRecordingStorageDoesNotDisableChat(string kind)
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-bad-"+Guid.NewGuid());
        try
        {
            if(kind=="file")File.WriteAllText(root,"offline bad storage fixture");
            else {Directory.CreateDirectory(Path.Combine(root,"bad-session"));File.WriteAllText(Path.Combine(root,"bad-session","manifest.json"),"not-json");}
            await using var f=await BrowserChatEndpointsTests.Fixture.Start(recordingPath:root);
            var me=await f.Login();Assert.True(me.GetProperty("chatReady").GetBoolean());
            var store=f.Services.GetRequiredService<SessionRecordingStore>();Assert.Contains("storage unavailable",store.Warning);Assert.False(store.Status(Guid.NewGuid().ToString()).On);
            var conversation=me.GetProperty("conversationId").GetString()!;
            var reply=await f.Send(conversation,Guid.NewGuid().ToString(),"Hello offline fixture");Assert.Equal(202,(int)reply.StatusCode);
        }
        finally{if(File.Exists(root))File.Delete(root);else Directory.Delete(root,true);}
    }
    [Fact]
    public async Task StaleAssemblyAfterResumeCannotPublish()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:SessionCheckoutEnabled"]="true"}).Build();
            var store=new SessionRecordingStore(root,config);var now=DateTimeOffset.UtcNow;
            var row=new CloudSessionReceipt("owner","conversation","pool","agent",Guid.NewGuid().ToString(),"Live",now,now,"offline-session",true);store.Ensure(row);store.Toggle("owner",row.Key,false);
            var snapshot=store.CaptureState(row.Key)!;store.Toggle("owner",row.Key,true);
            await store.AssembleAsync(snapshot,default);
            Assert.Throws<BrowserPolicyException>(()=>store.Download("owner",row.Key,true));
            Assert.False(File.Exists(Path.Combine(root,"offline-session","recording.new.mp4")));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task RecordingStorageFaultDoesNotSuppressSessionActivity()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();var me=await f.Login();var conversation=me.GetProperty("conversationId").GetString()!;
        var config=f.Services.GetRequiredService<IConfiguration>();config["Frontend:SessionCheckoutEnabled"]="true";
        var journal=f.Services.GetRequiredService<CloudSessionJournal>();var row=journal.Reserve("22222222-2222-2222-2222-222222222222",conversation,"pool","33333333-3333-3333-3333-333333333333",Guid.NewGuid().ToString());
        row=journal.Update(row with{State="Live",Attempted=true,SessionId="offline-session"});
        var store=f.Services.GetRequiredService<SessionRecordingStore>();Directory.CreateDirectory(Path.Combine(f.StatePath,"recordings","offline-session","manifest.json.new"));
        Assert.Throws<BrowserPolicyException>(()=>store.Toggle(row.Owner,row.Key,false));
        journal.RequestEnd(row.Owner,conversation);
        Assert.Contains(f.Services.GetRequiredService<BrowserTurnStore>().ReadActivity(row.Owner,conversation),e=>e.Kind==ActivityKind.EndRequested.ToString());
    }
    [Fact]
    public async Task OrphanedRecordingIsFinalizedAndCapPauseIsNotRepeated()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:SessionCheckoutEnabled"]="true",["Frontend:RecordingMaxBytes"]="1024"}).Build();
            using var journal=new CloudSessionJournal(Path.Combine(root,"sessions"));
            var store=new SessionRecordingStore(Path.Combine(root,"recordings"),config);var now=DateTimeOffset.UtcNow;
            var row=new CloudSessionReceipt("owner","conversation","pool","agent",Guid.NewGuid().ToString(),"Live",now,now,"offline-session",true);store.Ensure(row);
            store.AddFrame(row.Key,new byte[6000],now,store.CaptureState(row.Key)!.CaptureEpoch);store.Purge(now);
            var count=store.CaptureState(row.Key)!.Events.Count;for(var n=0;n<5;n++)store.Purge(now);
            Assert.Equal(count,store.CaptureState(row.Key)!.Events.Count);
            config["Frontend:RecordingMaxBytes"]="8192";
            await new SessionRecordingWorker(store,journal,new CloudSessionFrames(journal,new FrameTransport(),config),config).TickAsync(default);
            Assert.True(store.Status(row.Key).Ended);
            store.Delete("owner",row.Key);Assert.Null(store.CaptureState(row.Key));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void ActivityDuringCaptureDoesNotDiscardPixelsAndRestartCreatesGap()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:SessionCheckoutEnabled"]="true"}).Build();
            var store=new SessionRecordingStore(root,config);var now=DateTimeOffset.UtcNow;
            var row=new CloudSessionReceipt("owner","conversation","pool","agent",Guid.NewGuid().ToString(),"Live",now,now,"offline-session",true);store.Ensure(row);
            var before=store.CaptureState(row.Key)!.CaptureEpoch;
            store.Observe("owner","conversation",ActivityKind.DesktopToolDone,now);
            Assert.True(store.AddFrame(row.Key,Convert.FromBase64String(CloudSessionFrameTests.Png),now,before));
            var recovered=new SessionRecordingStore(root,config).CaptureState(row.Key)!;
            Assert.Contains(recovered.Events,e=>e.Kind=="recording_gap");
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void StorageFailureTurnsIndicatorOffAndRejectsResume()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:SessionCheckoutEnabled"]="true"}).Build();
            var store=new SessionRecordingStore(root,config);var now=DateTimeOffset.UtcNow;
            var session=new CloudSessionReceipt("owner","conversation","pool","agent",Guid.NewGuid().ToString(),"Live",now,now,"offline-session",true);store.Ensure(session);
            Directory.CreateDirectory(Path.Combine(root,"offline-session","manifest.json.new"));
            Assert.Throws<BrowserPolicyException>(()=>store.Toggle("owner",session.Key,false));
            Assert.False(store.Status(session.Key).On);
            Assert.Throws<BrowserPolicyException>(()=>store.Toggle("owner",session.Key,true));
            Assert.False(store.Status(session.Key).On);
            Assert.Contains("storage unavailable",store.Warning);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void OffOnDuringCaptureDiscardsLatePixelsAndPermissionsAreOwnerOnly()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:SessionCheckoutEnabled"]="true"}).Build();
            var store=new SessionRecordingStore(root,config);var now=DateTimeOffset.UtcNow;
            var session=new CloudSessionReceipt("owner","conversation","pool","agent",Guid.NewGuid().ToString(),"Live",now,now,"offline-session",true);store.Ensure(session);
            var before=store.CaptureState(session.Key)!.CaptureEpoch;store.Toggle("owner",session.Key,false);store.Toggle("owner",session.Key,true);
            Assert.False(store.AddFrame(session.Key,Convert.FromBase64String(CloudSessionFrameTests.Png),now,before));
            Assert.Empty(store.CaptureState(session.Key)!.Frames);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal((UnixFileMode)0,File.GetUnixFileMode(Path.Combine(root,"offline-session","timeline.json")) & (UnixFileMode)0x3f);
                Assert.Equal((UnixFileMode)0,File.GetUnixFileMode(Path.Combine(root,"offline-session")) & (UnixFileMode)0x3f);
            }
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void RetentionPurgesOnlyExpiredAndCapEvictsOldestCompleted()
    {
        var root = Path.Combine(Path.GetTempPath(), "recording-" + Guid.NewGuid());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Frontend:SessionCheckoutEnabled"] = "true", ["Frontend:RecordingMaxBytes"] = "8192" }).Build();
            var store = new SessionRecordingStore(root, config); var now = DateTimeOffset.UtcNow;
            CloudSessionReceipt New(string id) => new("owner", id, "pool", "agent", Guid.NewGuid().ToString(), "Live", now, now, id, true);
            var old = New("old-session");store.Ensure(old);store.AddFrame(old.Key, new byte[6000], now, store.CaptureState(old.Key)!.CaptureEpoch);store.End(old.Key);
            var recent = New("new-session");store.Ensure(recent);store.AddFrame(recent.Key,new byte[6000],now,store.CaptureState(recent.Key)!.CaptureEpoch);store.End(recent.Key);
            store.Purge(now);
            Assert.Null(store.CaptureState(old.Key));Assert.NotNull(store.CaptureState(recent.Key));Assert.Contains("oldest",store.Warning);
            store.Purge(now.AddDays(6));Assert.NotNull(store.CaptureState(recent.Key));
            store.Purge(now.AddDays(8));Assert.Null(store.CaptureState(recent.Key));
        }
        finally { Directory.Delete(root,true); }
    }
    [Fact]
    public async Task WorkerStopsFramesWhenOffOrDisabledAndRedactsActivity()
    {
        var root = Path.Combine(Path.GetTempPath(), "recording-" + Guid.NewGuid());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Frontend:SessionCheckoutEnabled"] = "true", ["Frontend:AgentUserId"] = "agent" }).Build();
            using var journal = new CloudSessionJournal(Path.Combine(root,"sessions"));
            var session = journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString());
            session=journal.Update(session with {SessionId="offline-session",State="Live",Attempted=true});
            var store = new SessionRecordingStore(Path.Combine(root,"recordings"),config);var transport=new FrameTransport();
            var worker=new SessionRecordingWorker(store,journal,new CloudSessionFrames(journal,transport,config),config);
            await worker.TickAsync(default);Assert.Equal(1,transport.Calls);Assert.Single(store.CaptureState(session.Key)!.Frames);
            store.Toggle("owner",session.Key,false);await worker.TickAsync(default);Assert.Equal(1,transport.Calls);
            store.Observe("owner","conversation",ActivityKind.HumanInput,DateTimeOffset.UtcNow);
            using var stream=store.Download("owner",session.Key,false);using var reader=new StreamReader(stream);Assert.Contains("typed text (content omitted)",reader.ReadToEnd());
            store.Toggle("owner",session.Key,true);config["Frontend:SessionCheckoutEnabled"]="false";
            await worker.TickAsync(default);Assert.Equal(1,transport.Calls);Assert.False(store.Status(session.Key).On);
        }
        finally {Directory.Delete(root,true);}
    }
    private sealed class FrameTransport : ICloudSessionMcpTransport
    {
        internal int Calls;
        public Task<System.Text.Json.JsonElement> CallAsync(string name,IReadOnlyDictionary<string,object?> args,CancellationToken ct,ICloudSessionStartDispatch? dispatch=null)
        { Assert.Equal("take_screenshot",name);Calls++;return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(new {content=new[]{new{type="image",mimeType="image/png",data=CloudSessionFrameTests.Png}}})); }
    }
    [Fact]
    public async Task ProductionRecordingReadNeverContendsWithAgentTool()
    {
        var root=Path.Combine(Path.GetTempPath(),"recording-"+Guid.NewGuid());
        var rpc=new BlockingRpc();
        try
        {
            var services=new ServiceCollection();services.AddSingleton<IAgentUserMcpTokenProvider>(new OfflineTokens());
            services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(()=>rpc);
            using var provider=services.BuildServiceProvider();var transport=new CloudSessionMcpTransport(provider);
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Frontend:AgentUserId"]="agent"}).Build();
            using var journal=new CloudSessionJournal(root);var row=journal.Reserve("owner","conversation","pool","agent",Guid.NewGuid().ToString());
            row=journal.Update(row with{State="Live",Attempted=true,SessionId="saved-id"});
            var desktop=new CloudDesktop(journal,transport,config);
            var agent=desktop.InvokeAsync(row,"take_screenshot",System.Text.Json.JsonSerializer.SerializeToElement(new{}),default);
            await rpc.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                var frames=new CloudSessionFrames(journal,transport,config);
                var error=await Assert.ThrowsAsync<BrowserPolicyException>(()=>frames.ReadRecordingAsync("owner","conversation","saved-id",default));
                Assert.Equal(429,error.Status);Assert.Equal(1,rpc.Calls);
            }
            finally {rpc.Resume.TrySetResult();}
            await agent;Assert.Equal(1,rpc.Calls);
        }
        finally{rpc.Resume.TrySetResult();Directory.Delete(root,true);}
    }
    private sealed class OfflineTokens : IAgentUserMcpTokenProvider
    { public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken=default)=>Task.FromResult("offline-token"); }
    private sealed class BlockingRpc : HttpMessageHandler
    {
        internal int Calls;
        internal TaskCompletionSource Reached=new(TaskCreationOptions.RunContinuationsAsynchronously),Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if(request.Method!=HttpMethod.Post)return new(System.Net.HttpStatusCode.MethodNotAllowed);
            using var json=System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));var root=json.RootElement;
            if(!root.TryGetProperty("id",out var id))return new(System.Net.HttpStatusCode.Accepted);
            object result;
            switch(root.GetProperty("method").GetString())
            {
                case "initialize":result=new{protocolVersion="2024-11-05",capabilities=new{tools=new{}},serverInfo=new{name="offline",version="1"}};break;
                case "tools/list":result=new{tools=new[]{new{name="take_screenshot",inputSchema=new{type="object"}}}};break;
                default:Interlocked.Increment(ref Calls);Reached.TrySetResult();if(Calls==1)await Resume.Task.WaitAsync(ct);result=new{content=new[]{new{type="image",mimeType="image/png",data=CloudSessionFrameTests.Png}}};break;
            }
            return new(System.Net.HttpStatusCode.OK){Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(new{jsonrpc="2.0",id=id.Clone(),result}),System.Text.Encoding.UTF8,"application/json")};
        }
    }
    [Fact]
    public async Task NonPresenterCannotListDownloadOrDeleteRecordings()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start(presenterOid:"44444444-4444-4444-4444-444444444444");
        await f.Http.GetAsync("/test/login");
        var key=Guid.NewGuid().ToString();
        Assert.Equal(403,(int)(await f.Http.GetAsync("/ui/recordings")).StatusCode);
        Assert.Equal(403,(int)(await f.Http.PostAsync($"/ui/recordings/{key}/mp4",null)).StatusCode);
        Assert.Equal(403,(int)(await f.Http.DeleteAsync($"/ui/recordings/{key}")).StatusCode);
    }
    [Fact]
    public async Task RecordingRoutesRequirePresenterOwnerAndCsrf()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        Assert.Equal(401, (int)(await f.Http.GetAsync("/ui/recordings")).StatusCode);
        var me = await f.Login(); var conversation = me.GetProperty("conversationId").GetString()!;
        var store = f.Services.GetRequiredService<SessionRecordingStore>();
        var now = DateTimeOffset.UtcNow;
        var session = new CloudSessionReceipt("22222222-2222-2222-2222-222222222222", conversation, "pool", "agent", Guid.NewGuid().ToString(), "Live", now, now, "offline-session", true);
        // Fixture creates only local recording state, with no upstream Start.
        var config = f.Services.GetRequiredService<IConfiguration>(); config["Frontend:SessionCheckoutEnabled"] = "true";
        store.Ensure(session); store.End(session.Key);
        await store.AssembleAsync(store.CaptureState(session.Key)!,default);
        var mp4=await f.Http.PostAsync($"/ui/recordings/{session.Key}/mp4",null);
        Assert.Equal(200,(int)mp4.StatusCode);Assert.Equal("video/mp4",mp4.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment",mp4.Content.Headers.ContentDisposition!.DispositionType);
        var video=await mp4.Content.ReadAsByteArrayAsync();Assert.Equal("ftyp",System.Text.Encoding.ASCII.GetString(video,4,4));
        Assert.Equal(200, (int)(await f.Http.GetAsync("/ui/recordings")).StatusCode);
        var download = await f.Http.PostAsync($"/ui/recordings/{session.Key}/timeline", null);
        Assert.Equal(200, (int)download.StatusCode); Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(403, (int)(await f.Http.PostAsync($"/ui/recordings/{session.Key}/timeline", null)).StatusCode);
        Assert.Equal(403, (int)(await f.Http.DeleteAsync($"/ui/recordings/{session.Key}")).StatusCode);
        Assert.Throws<BrowserPolicyException>(() => store.Download("other", session.Key, false));
        Assert.Throws<BrowserPolicyException>(() => store.Delete("other", session.Key));
        f.Http.DefaultRequestHeaders.Add("X-CSRF-Token",me.GetProperty("csrfToken").GetString());
        var other=session with{Key=Guid.NewGuid().ToString(),Owner="other",SessionId="other-session"};store.Ensure(other);store.End(other.Key);
        Assert.Equal(404,(int)(await f.Http.PostAsync($"/ui/recordings/{other.Key}/timeline",null)).StatusCode);
        Assert.Equal(404,(int)(await f.Http.DeleteAsync($"/ui/recordings/{other.Key}")).StatusCode);
        Assert.Equal(204,(int)(await f.Http.DeleteAsync($"/ui/recordings/{session.Key}")).StatusCode);
        Assert.Equal(404,(int)(await f.Http.PostAsync($"/ui/recordings/{session.Key}/timeline",null)).StatusCode);
    }
    [Fact]
    public async Task FixturePngAssemblesIntoRealMp4WithTimeline()
    {
        var root = Path.Combine(Path.GetTempPath(), "recording-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            // Real PNG fixture generated with ffmpeg; no remote session allocation.
            await RecordingAssembler.RunAsync(root, ["-f", "lavfi", "-i", "color=c=blue:s=320x240", "-frames:v", "1", "-threads", "1", "frame-00000000.png"], default);
            var now = DateTimeOffset.UtcNow;
            var row = new RecordingManifest { StartedAt = now, UpdatedAt = now.AddSeconds(2), Frames = [new(now, "frame-00000000.png")], Events = [new(now, "recording_on", "Recording started")] };
            await RecordingAssembler.AssembleAsync(root, row, default);
            var bytes = File.ReadAllBytes(Path.Combine(root, "recording.mp4"));
            Assert.True(bytes.Length > 1000); Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(bytes, 4, 4));
            var probe=new System.Diagnostics.ProcessStartInfo("ffprobe"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
            foreach(var argument in new[]{"-v","error","-show_entries","format=duration","-of","default=noprint_wrappers=1:nokey=1",Path.Combine(root,"recording.mp4")})probe.ArgumentList.Add(argument);
            using var process=System.Diagnostics.Process.Start(probe)!;var duration=await process.StandardOutput.ReadToEndAsync();await process.WaitForExitAsync();
            Assert.Equal(0,process.ExitCode);Assert.InRange(double.Parse(duration,System.Globalization.CultureInfo.InvariantCulture),1.9,2.1);
            row.Events.Add(new(now.AddSeconds(1),"recording_off","Recording paused - gap"));
            await RecordingAssembler.AssembleAsync(root,row,default);
            Assert.Contains("Recording paused", File.ReadAllText(Path.Combine(root, "captions.srt")));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task LongRecordingUsesOneFpsAndStaysBelowFiveMegabytesPerMinute()
    {
        var root = Path.Combine(Path.GetTempPath(), "recording-size-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await RecordingAssembler.RunAsync(root, ["-f", "lavfi", "-i", "testsrc2=s=1280x720:r=1", "-frames:v", "75", "-threads", "1", "frame-%08d.png"], default);
            var now = DateTimeOffset.UtcNow;
            var row = new RecordingManifest { StartedAt = now, UpdatedAt = now.AddSeconds(149), Frames = Enumerable.Range(1, 75).Select(i => new RecordingFrame(now.AddSeconds((i - 1) * 2), $"frame-{i:00000000}.png")).ToList(), Events = [new(now, "recording_on", "Recording started")] };
            await RecordingAssembler.AssembleAsync(root, row, default);
            var probe = new System.Diagnostics.ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-show_entries", "format=duration,size:stream=avg_frame_rate", "-of", "json", Path.Combine(root, "recording.mp4") }) probe.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(probe)!;
            using var result = System.Text.Json.JsonDocument.Parse(await process.StandardOutput.ReadToEndAsync()); await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("1/1", result.RootElement.GetProperty("streams")[0].GetProperty("avg_frame_rate").GetString());
            var format = result.RootElement.GetProperty("format");
            Assert.InRange(double.Parse(format.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture), 148.9, 149.1);
            Assert.InRange(long.Parse(format.GetProperty("size").GetString()!), 1000, 5_000_000L * 149 / 60);
            output.WriteLine("ffprobe: duration={0}s size={1} bytes fps=1", format.GetProperty("duration").GetString(), format.GetProperty("size").GetString());
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void NewSessionRecordsByDefaultAndPauseSurvivesRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "recording-" + Guid.NewGuid());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Frontend:SessionCheckoutEnabled"] = "true" }).Build();
            var now = DateTimeOffset.UtcNow;
            var session = new CloudSessionReceipt("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString(), "Live", now, now, "offline-session", true);
            var store = new SessionRecordingStore(root, config);
            store.Ensure(session);
            Assert.True(store.Status(session.Key).On);
            store.Toggle("owner", session.Key, false);
            Assert.False(new SessionRecordingStore(root, config).Status(session.Key).On);
            Assert.Throws<BrowserPolicyException>(() => store.Toggle("other", session.Key, true));
        }
        finally { Directory.Delete(root, true); }
    }
}
