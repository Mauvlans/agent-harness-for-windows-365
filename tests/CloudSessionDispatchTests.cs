using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class CloudSessionDispatchTests
{
    [Theory]
    [InlineData("token", false)]
    [InlineData("discovery", false)]
    [InlineData("start", false)]
    [InlineData("start", true)]
    public async Task RealTransportCancellationInterleavingsNeverLeakOrReplayStart(string pauseAt, bool loseReply)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-dispatch-" + Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Pause(string phase)
        {
            if (pauseAt != phase) return;
            reached.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var handler = new Rpc(Pause, loseReply);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens(Pause));
        services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var gateway = new McpCloudSessionGateway(new CloudSessionMcpTransport(provider));
        try
        {
            using (var journal = new CloudSessionJournal(path))
            {
                handler.Journal = journal;
                var lifecycle = new CloudSessionLifecycle(journal, gateway, () => true);
                await lifecycle.StartAsync("o", "c", "p", "a", key);
                var ticking = lifecycle.TickAsync(false, default);
                try
                {
                    await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await lifecycle.EndAsync("o", "c", key).WaitAsync(TimeSpan.FromSeconds(1));
                    // Refresh/retry while provider is suspended returns only the original receipt.
                    Assert.Equal(key, (await lifecycle.StartAsync("o", "c", "p", "a", key)).Key);
                }
                finally { resume.TrySetResult(); await ticking; }
                Assert.Equal(pauseAt == "start" ? 1 : 0, handler.Starts);
                Assert.Equal(pauseAt == "start" && !loseReply ? 1 : 0, handler.Ends);
                if (handler.Ends > 0) Assert.Equal("opaque-session-id", handler.EndedId);
                for (var i = 0; i < 5; i++) await lifecycle.TickAsync(false, default);
                await lifecycle.StartAsync("o", "c", "p", "a", key);
            }
            using (var reopened = new CloudSessionJournal(path))
            {
                handler.Journal = reopened;
                var restarted = new CloudSessionLifecycle(reopened, gateway, () => true);
                restarted.RecoverExisting();
                await restarted.StartAsync("o", "c", "p", "a", key);
                await restarted.TickAsync(false, default);
                Assert.Equal(pauseAt == "start" ? 1 : 0, handler.Starts);
                if (pauseAt == "start")
                {
                    var error = await Assert.ThrowsAsync<BrowserPolicyException>(() => restarted.StartAsync("o", "c", "p", "a", Guid.NewGuid().ToString()));
                    Assert.Equal("session_busy", error.Message);
                    Assert.True(reopened.Read("o", "c")!.Attempted);
                }
                else
                {
                    Assert.Equal("Ended", reopened.Read("o", "c")!.State);
                    Assert.False(reopened.Read("o", "c")!.Attempted);
                }
            }
        }
        finally { Directory.Delete(path, true); }
    }

    private sealed class Tokens(Func<string, Task> pause) : IAgentUserMcpTokenProvider
    {
        public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        { await pause("token"); return "synthetic-offline-token"; }
    }
    private sealed class Rpc(Func<string, Task> pause, bool loseReply) : HttpMessageHandler
    {
        internal int Starts, Ends;
        internal string? EndedId;
        internal CloudSessionJournal? Journal;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("agent365.svc.cloud.microsoft", request.RequestUri!.Host);
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (!root.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            var method = root.GetProperty("method").GetString();
            object result;
            if (method == "initialize")
                result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "offline", version = "1" } };
            else if (method == "tools/list")
            {
                await pause("discovery");
                result = new { tools = new[] { "StartSession", "EndSession", "GetSessionDetails" }.Select(n => new { name = "mcp_W365ComputerUse_" + n, inputSchema = new { type = "object" } }) };
            }
            else
            {
                Assert.Equal("tools/call", method);
                var args = root.GetProperty("params");
                var name = args.GetProperty("name").GetString();
                if (name == "mcp_W365ComputerUse_StartSession")
                {
                    Assert.True(Journal!.Read("o", "c")!.Attempted);
                    Starts++;
                    await pause("start");
                    if (loseReply) throw new HttpRequestException("synthetic lost reply");
                }
                else if (name == "mcp_W365ComputerUse_EndSession")
                {
                    Ends++;
                    EndedId = args.GetProperty("arguments").GetProperty("sessionId").GetString();
                }
                else Assert.Equal("mcp_W365ComputerUse_GetSessionDetails", name);
                result = new { content = new[] { new { type = "text", text = "{\"sessionId\":\"opaque-session-id\",\"status\":\"Ready\"}" } } };
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), result }), Encoding.UTF8, "application/json") };
        }
    }
}
