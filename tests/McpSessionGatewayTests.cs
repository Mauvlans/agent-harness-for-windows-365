using System.Text.Json;
using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;
public sealed class McpSessionGatewayTests
{
    [Fact]
    public async Task LifecycleUsesExactDiscoveredNamesAndSavedIdWithoutPoolOrKeyArguments()
    {
        var calls = new List<(string, IReadOnlyDictionary<string, object?>)>();
        var id = Guid.NewGuid().ToString();
        var gateway = new McpCloudSessionGateway(new Fixture((name, args) =>
        {
            calls.Add((name, args));
            return JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { sessionId = id, status = "Ready" }) } } });
        }));
        var row = new CloudSessionReceipt("owner", "conversation", "pool", "agent", Guid.NewGuid().ToString(), "Requesting", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Equal(id, await gateway.CheckoutAsync(row, new ImmediateDispatch(), default));
        Assert.Equal("mcp_W365ComputerUse_StartSession", calls[0].Item1);
        Assert.Empty(calls[0].Item2); // Schema recommends default: optional sessionKind is not supported everywhere.
        row = row with { SessionId = id };
        Assert.Equal("Live", await gateway.ReadAsync(row, default));
        await gateway.CheckinAsync(row, default);
        Assert.Equal("mcp_W365ComputerUse_GetSessionDetails", calls[1].Item1);
        Assert.Equal("mcp_W365ComputerUse_EndSession", calls[2].Item1);
        Assert.All(calls.Skip(1), c => { Assert.Single(c.Item2); Assert.Equal(id, c.Item2["sessionId"]); });
        using var captured = JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../fixtures/w365-lifecycle-tools.json"))));
        foreach (var call in calls)
        {
            var schema = captured.RootElement.EnumerateArray().Single(t => t.GetProperty("name").GetString() == call.Item1).GetProperty("inputSchema");
            var defined = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
            Assert.All(call.Item2.Keys, key => Assert.Contains(key, defined));
            Assert.All(schema.GetProperty("required").EnumerateArray(), key => Assert.True(call.Item2.ContainsKey(key.GetString()!)));
        }
        Assert.Null(await gateway.CapacityAsync("pool", default));
    }
    [Theory]
    [InlineData("Waiting", "Starting")]
    [InlineData("Live", "Starting")]
    [InlineData("Ready", "Live")]
    [InlineData("Ended", "Unknown")]
    [InlineData("Released", "Unknown")]
    [InlineData("Terminated", "Unknown")]
    [InlineData("Closed", "Unknown")]
    [InlineData("anything", "Unknown")]
    public async Task OnlyDocumentedReadyStatusMeansLiveAndReleaseAcceptanceNeverMeansReleased(string status, string expected)
    {
        var id = Guid.NewGuid().ToString();
        var gateway = new McpCloudSessionGateway(new Fixture((_, _) => JsonSerializer.SerializeToElement(new { structuredContent = new { sessionId = id, status } })));
        var row = new CloudSessionReceipt("o", "c", "p", "a", Guid.NewGuid().ToString(), "Starting", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, id);
        Assert.Equal(expected, await gateway.ReadAsync(row, default));
    }
    [Fact]
    public async Task SessionIdentityIsAnOpaqueStringAndIsPreservedExactly()
    {
        const string id = "session:Opaque-01";
        var gateway = new McpCloudSessionGateway(new Fixture((_, args) =>
        {
            if (args.ContainsKey("sessionId")) Assert.Equal(id, args["sessionId"]);
            return JsonSerializer.SerializeToElement(new { structuredContent = new { sessionId = id, status = "Ready" } });
        }));
        var row = new CloudSessionReceipt("o", "c", "p", "a", Guid.NewGuid().ToString(), "Requesting", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Equal(id, await gateway.CheckoutAsync(row, new ImmediateDispatch(), default));
        Assert.Equal("Live", await gateway.ReadAsync(row with { SessionId = id }, default));
        await gateway.CheckinAsync(row with { SessionId = id }, default);
    }
    [Fact]
    public async Task MissingIdRecoveryDoesNotInventListOrRetryStart()
    {
        var calls = 0;
        var gateway = new McpCloudSessionGateway(new Fixture((_, _) => { calls++; throw new Exception(); }));
        var row = new CloudSessionReceipt("o", "c", "p", "a", Guid.NewGuid().ToString(), "Unknown", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Null(await gateway.ReconcileAsync(row, default));
        Assert.Equal(0, calls); // Live discovery exposes no list-sessions tool.
    }
    [Theory]
    [InlineData("{\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"synthetic-secret\"}]}")]
    [InlineData("{\"structuredContent\":{\"sessionId\":\"\"}}")]
    public async Task InvalidOrErrorResultsCannotAllocateOrLeakProviderText(string json)
    {
        var gateway = new McpCloudSessionGateway(new Fixture((_, _) => JsonSerializer.Deserialize<JsonElement>(json)));
        var row = new CloudSessionReceipt("o", "c", "p", "a", Guid.NewGuid().ToString(), "Requesting", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var error = await Assert.ThrowsAsync<CloudSessionOutcomeException>(() => gateway.CheckoutAsync(row, new ImmediateDispatch(), default));
        Assert.DoesNotContain("synthetic-secret", error.Message);
    }
    [Theory]
    [InlineData("{\"structuredContent\":{\"status\":\"Ready\"}}")]
    [InlineData("{\"structuredContent\":{\"metadata\":{\"sessionId\":\"saved-id\",\"status\":\"Ready\"}}}")]
    [InlineData("{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"status\\\":\\\"Ready\\\"}\"}]}")]
    public async Task ReadinessRequiresExactIdentityInTheSamePayloadNotUnrelatedNestedMetadata(string body)
    {
        var gateway = new McpCloudSessionGateway(new Fixture((_, _) => JsonSerializer.Deserialize<JsonElement>(body)));
        var row = new CloudSessionReceipt("o", "c", "p", "a", Guid.NewGuid().ToString(), "Starting", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "saved-id");
        Assert.Equal("Unknown", await gateway.ReadAsync(row, default));
    }
    private sealed class ImmediateDispatch : ICloudSessionStartDispatch
    {
        public Task<T> SendAsync<T>(Func<Task<T>> send) => send();
    }
    private sealed class Fixture(Func<string, IReadOnlyDictionary<string, object?>, JsonElement> call) : ICloudSessionMcpTransport
    {
        public Task<JsonElement> CallAsync(string name, IReadOnlyDictionary<string, object?> args, CancellationToken ct, ICloudSessionStartDispatch? dispatch = null) =>
            dispatch is null ? Task.FromResult(call(name, args)) : dispatch.SendAsync(() => Task.FromResult(call(name, args)));
    }

    [Theory]
    [InlineData("mcp_W365ComputerUse_StartSession", 180)]
    [InlineData("mcp_W365ComputerUse_GetSessionDetails", 60)]
    [InlineData("mcp_W365ComputerUse_EndSession", 60)]
    [InlineData("take_screenshot", 60)]
    public void StartSessionGetsLongerProvisioningWindowThanOtherCalls(string tool, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), CloudSessionMcpTransport.RequestTimeout(tool));
}
