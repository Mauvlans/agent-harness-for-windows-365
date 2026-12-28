using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentHarness.ComputerUse;
using AgentHarness.Frontend;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry.AgentEnrichment;
using Moq;
using Xunit;
namespace AgentHarness.Tests;
public sealed class BrowserToolRunnerTests
{
    [Fact]
    public async Task OwnedProductionRunnerPersistsPerToolDiagnosticAndCompletesReply()
    {
        var path = Path.Combine(Path.GetTempPath(), "m7-owned-runner-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(Path.Combine(path,"turns"));
            var conversation = store.Conversation("owner");
            using var journal = new CloudSessionJournal(Path.Combine(path,"sessions"));
            var row = journal.Reserve("owner", conversation, "pool", "agent", Guid.NewGuid().ToString());
            row = journal.Update(row with { State = "Live", Attempted = true, SessionId = "saved-id" });
            var desktopTransport = new CloudDesktopTests.DesktopTransport { FailureTool = "take_screenshot" };
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["Frontend:AgentUserId"] = "agent", ["AIServices:AzureOpenAI:Endpoint"] = "https://fixture.openai.azure.com",
                ["AIServices:AzureOpenAI:DeploymentName"] = "fixture-model", ["AIServices:AzureOpenAI:ApiKey"] = "fixture-not-a-credential" }).Build();
            var desktop = new CloudDesktop(journal,desktopTransport,config);
            var model = new Model();
            var mcp = new Discovery();
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(x=>x.CreateClient(It.IsAny<string>())).Returns((string name)=>new HttpClient(name=="BrowserModel" ? model : mcp,false));
            var orchestrator = new ResponsesOrchestrator(clients.Object,config,NullLogger<ResponsesOrchestrator>.Instance,Mock.Of<ITurnScopeAccessor>(),Mock.Of<IScreenshareTicketStore>());
            var runner = new BrowserTurnRunner(orchestrator,new Tokens(),clients.Object,desktop,store);
            var accepted = store.Accept("owner",conversation,Guid.NewGuid().ToString(),"Take screenshot",row);
            var work = Assert.Single(store.Pending());
            await runner.RunOwnedAsync("owner",conversation,work.Turn,[],(text,ct)=> { store.Update("owner",conversation,accepted.TurnId,"running",text); return Task.CompletedTask; },kind=>store.RecordActivity("owner",conversation,kind),default);
            store.Update("owner",conversation,accepted.TurnId,"completed");
            Assert.Equal("completed",store.Read("owner",conversation).Turn!.Status);
            var failure = Assert.Single(store.ReadActivity("owner",conversation),a=>a.Kind=="DesktopToolFailed");
            Assert.Equal("take_screenshot",failure.Detail);
            Assert.Equal("desktop_unknown",failure.Category);
            Assert.Equal("error",failure.Level);
            Assert.Equal(2,model.Calls);
            Assert.Equal(0,mcp.Effects);
            Assert.DoesNotContain("opaqueCredential",JsonSerializer.Serialize(store.ReadActivity("owner",conversation)));
        }
        finally { Directory.Delete(path,true); }
    }
    private sealed class Tokens : IAgentUserMcpTokenProvider
    { public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult("offline-token"); }
    private sealed class Model : HttpMessageHandler
    {
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            object[] events;
            if(++Calls==1) events = [new { type="response.completed",response=new { status="completed",output=new[] { new { type="function_call",call_id="screenshot",name="take_screenshot",arguments="{}" } } } }];
            else {
                Assert.Contains("tool_error",body); Assert.DoesNotContain("opaqueCredential",body);
                events = [new { type="response.output_text.delta",delta="Screenshot unavailable; I cannot describe unseen pixels." },new { type="response.completed",response=new { status="completed",output=Array.Empty<object>() } }];
            }
            return new(HttpStatusCode.OK) { Content=new StringContent(string.Concat(events.Select(e=>"data: "+JsonSerializer.Serialize(e)+"\n\n")),Encoding.UTF8,"text/event-stream") };
        }
    }
    private sealed class Discovery : HttpMessageHandler
    {
        internal int Effects;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if(request.Method!=HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var r=json.RootElement;
            if(!r.TryGetProperty("id",out var id)) return new(HttpStatusCode.Accepted);
            object result;
            if(r.GetProperty("method").GetString()=="initialize") result=new { protocolVersion="2024-11-05",capabilities=new { tools=new { } },serverInfo=new { name="offline",version="1" } };
            else {
                if(r.GetProperty("method").GetString()=="tools/call") Effects++;
                Assert.Equal("tools/list",r.GetProperty("method").GetString());
                result=new { tools=JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"../../..","fixtures","w365-lifecycle-tools.json"))) };
            }
            return new(HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(new { jsonrpc="2.0",id=id.Clone(),result }),Encoding.UTF8,"application/json") };
        }
    }
}
