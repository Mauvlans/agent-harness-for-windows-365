using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class CloudSessionIncidentTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"content\":[null,3,{}]}")]
    [InlineData("{\"error\":{\"code\":\"secret\",\"message\":\"secret\"}}")]
    public void MalformedDiagnosticNeverThrowsOrPersistsOpaqueValues(string wire)
    {
        using var json = JsonDocument.Parse(wire);
        var receipt = CloudResponseDiagnostic.FromWire(json.RootElement, []);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(receipt));
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "tool-error")]
    [InlineData(true, "tool-error")]
    [InlineData(false, "rpc-error")]
    [InlineData(true, "rpc-error")]
    [InlineData(false, "http405")]
    public async Task RealSdkHandlesJsonAndSseAndPersistsRedactedErrorsWithoutRetry(bool sse, string variant)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-incident-" + Guid.NewGuid());
        var rpc = new Rpc(sse, variant);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
        services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
        using var provider = services.BuildServiceProvider();
        try
        {
            using var journal = new CloudSessionJournal(path);
            var lifecycle = new CloudSessionLifecycle(journal, new McpCloudSessionGateway(new CloudSessionMcpTransport(provider)), () => true);
            await lifecycle.StartAsync("o", "c", "p", "a", Guid.NewGuid().ToString());
            await lifecycle.TickAsync(false, default);
            var row = journal.Read("o", "c")!;
            Assert.Equal(1, rpc.Starts);
            Assert.Equal("{}", rpc.StartArguments);
            if (variant == "success") Assert.Equal("opaque-session", row.SessionId);
            else
            {
                Assert.Equal("Unknown", row.State);
                var saved = File.ReadAllText(Path.Combine(path, "sessions.json"));
                Assert.Contains("responseDiagnostic", saved);
                Assert.NotNull(row.ResponseDiagnostic);
                var call = Assert.Single(row.ResponseDiagnostic.Http, h => h.Method == "tools/call");
                Assert.Equal(variant == "http405" ? 405 : 200, call.Status);
                if (variant != "http405")
                {
                    Assert.Equal(sse ? "text/event-stream" : "application/json", call.ContentType);
                    Assert.Equal(-32000, row.ResponseDiagnostic.ErrorCode);
                    Assert.Contains(variant == "rpc-error" ? "error" : "result", row.ResponseDiagnostic.RpcKeys);
                    if (variant == "tool-error") Assert.True(row.ResponseDiagnostic.IsError);
                    Assert.Contains("sessionKind", saved);
                }
                Assert.DoesNotContain("synthetic-secret", saved);
                Assert.DoesNotContain("https", saved);
                Assert.DoesNotContain("Bearer", saved);
                await lifecycle.TickAsync(false, default);
                using var before = JsonDocument.Parse(saved);
                using var after = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "sessions.json")));
                Assert.Equal(before.RootElement[0].GetProperty("responseDiagnostic").GetRawText(), after.RootElement[0].GetProperty("responseDiagnostic").GetRawText());
                Assert.Equal(1, rpc.Starts);
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false, "read-tool-error", "Unknown")]
    [InlineData(true, "read-tool-error", "Unknown")]
    [InlineData(false, "read-not-ready", "Starting")]
    [InlineData(true, "read-not-ready", "Starting")]
    [InlineData(false, "read-http-not-ready", "Starting")]
    [InlineData(false, "read-http503", "Unknown")]
    [InlineData(false, "read-discovery-error", "Unknown")]
    public async Task KnownIdReadErrorsKeepRealSdkDiagnosticsAndOnlyDeviceNotReadyMeansStarting(bool sse, string variant, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-read-" + Guid.NewGuid());
        var rpc = new Rpc(sse, variant);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentUserMcpTokenProvider>(new Tokens());
        services.AddHttpClient("BrowserMcp").ConfigurePrimaryHttpMessageHandler(() => rpc);
        using var provider = services.BuildServiceProvider();
        try
        {
            using var journal = new CloudSessionJournal(path);
            var row = journal.Reserve("o","c","p","a",Guid.NewGuid().ToString());
            journal.Update(row with { SessionId = "opaque-session", Attempted = true, State = "Starting" });
            var lifecycle = new CloudSessionLifecycle(journal,new McpCloudSessionGateway(new CloudSessionMcpTransport(provider)),()=>true);
            await lifecycle.TickAsync(false,default);
            row = journal.Read("o","c")!;
            Assert.Equal(expected,row.State);
            Assert.Equal(0,rpc.Starts);
            if (expected == "Unknown")
            {
                Assert.NotNull(row.ResponseDiagnostic);
                Assert.Contains(row.ResponseDiagnostic.Http,h=>h.Method==(variant == "read-discovery-error" ? "tools/list" : "tools/call"));
                if (variant == "read-tool-error") Assert.True(row.ResponseDiagnostic.IsError);
                Assert.DoesNotContain("synthetic-secret",File.ReadAllText(Path.Combine(path,"sessions.json")));
            }
            else Assert.Equal("device_not_ready",row.RemoteStatus);
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public async Task RestartPreservesEndDispatchClaimAndTimestampWithoutReplayingEnd()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-end-" + Guid.NewGuid());
        try
        {
            DateTimeOffset? endAt;
            using (var journal = new CloudSessionJournal(path))
            {
                var row = journal.Reserve("o","c","p","a",Guid.NewGuid().ToString());
                row = journal.Update(row with { State="Unknown",Attempted=true,SessionId="saved-id",EndRequested=true,EndAttempted=true,ReleaseReads=9 });
                endAt=row.EndAttemptedAt;
                Assert.NotNull(endAt);
                journal.Update(row with { EndAttempted=false,EndAttemptedAt=null });
                Assert.True(journal.Read("o","c")!.EndAttempted);
                Assert.Equal(endAt,journal.Read("o","c")!.EndAttemptedAt);
            }
            using var reopened = new CloudSessionJournal(path);
            var lifecycle = new CloudSessionLifecycle(reopened,new NoEndGateway(),()=>true);
            lifecycle.RecoverExisting();
            Assert.Equal(9,reopened.Read("o","c")!.ReleaseReads);
            await lifecycle.TickAsync(false,default);
            Assert.True(reopened.Read("o","c")!.EndAttempted);
            Assert.Equal(endAt,reopened.Read("o","c")!.EndAttemptedAt);
            Assert.Null(reopened.Read("o","c")!.Error);
        }
        finally { Directory.Delete(path,true); }
    }
    private sealed class NoEndGateway : ICloudSessionGateway
    {
        public Task<string> CheckoutAsync(CloudSessionReceipt row,ICloudSessionStartDispatch dispatch,CancellationToken ct)=>throw new Exception("unexpected start");
        public Task CheckinAsync(CloudSessionReceipt row,CancellationToken ct)=>throw new Exception("unexpected end replay");
        public Task<string> ReadAsync(CloudSessionReceipt row,CancellationToken ct)=>Task.FromResult("Starting");
        public Task<int?> CapacityAsync(string pool,CancellationToken ct)=>Task.FromResult<int?>(null);
    }
    private sealed class Tokens : IAgentUserMcpTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult("offline-token");
    }
    private sealed class Rpc(bool sse, string variant) : HttpMessageHandler
    {
        internal int Starts;
        internal string? StartArguments;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (!root.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            var method = root.GetProperty("method").GetString();
            object result;
            if (method == "initialize") result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "offline", version = "1" } };
            else if (method == "tools/list")
            {
                if (variant == "read-discovery-error") return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":{\"code\":503,\"message\":\"server unavailable synthetic-secret\"}}",Encoding.UTF8,"application/json") };
                result = new { tools = new[] { new { name = variant.StartsWith("read-") ? "mcp_W365ComputerUse_GetSessionDetails" : "mcp_W365ComputerUse_StartSession", inputSchema = new { type = "object" } } } };
            }
            else if (variant.StartsWith("read-"))
            {
                Assert.Equal("tools/call",method);
                Assert.Equal("opaque-session",root.GetProperty("params").GetProperty("arguments").GetProperty("sessionId").GetString());
                if (variant is "read-http-not-ready" or "read-http503") return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code = 503, message = variant == "read-http-not-ready" ? "Device is not ready" : "server unavailable" } }),Encoding.UTF8,"application/json") };
                result = new { isError = true, content = new[] { new { type = "text", text = variant == "read-not-ready" ? "{\"error\":{\"code\":503,\"message\":\"Device is not ready\"}}" : "Session not found synthetic-secret" } } };
            }
            else
            {
                Assert.Equal("tools/call", method);
                Starts++;
                StartArguments = root.GetProperty("params").GetProperty("arguments").GetRawText();
                if (variant == "http405") return new(HttpStatusCode.MethodNotAllowed);
                result = variant == "success" ? (object)new { content = new[] { new { type = "text", text = "{\"sessionId\":\"opaque-session\"}" } } } :
                    new { isError = true, content = new[] { new { type = "text", text = "{\"error\":{\"code\":-32000,\"message\":\"sessionKind is not supported https://example.invalid/connect?token=synthetic-secret Bearer synthetic-secret\"}}" } } };
            }
            var wire = method == "tools/call" && variant == "rpc-error" ?
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), error = new { code = -32000, message = "sessionKind is not supported https://example.invalid/connect?token=synthetic-secret Bearer synthetic-secret" } }) :
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.Clone(), result });
            // Deliberate CRLF, comments and event type, as permitted by SSE.
            if (sse) wire = ": keepalive\r\nevent: message\r\ndata: " + wire + "\r\n\r\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(wire, Encoding.UTF8, sse ? "text/event-stream" : "application/json") };
        }
    }
}
