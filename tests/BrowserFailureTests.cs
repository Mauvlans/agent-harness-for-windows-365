using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserFailureTests
{
    [Fact]
    public async Task WorkerPersistsRedactedConnectionResetCauseInActivity()
    {
        var path = Path.Combine(Path.GetTempPath(), "m9-worker-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path);
            var conversation = store.Conversation("owner");
            store.Accept("owner", conversation, Guid.NewGuid().ToString(), "Offline fixture");
            using var worker = new BrowserTurnWorker(store, new FailedRunner(), new ConfigurationBuilder().Build());
            await worker.StartAsync(default);
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.Read("owner", conversation).Turn!.Status != "failed") await Task.Delay(10, until.Token);
            await worker.StopAsync(default);
            var failure = Assert.Single(store.ReadActivity("owner", conversation), a => a.Kind == "ChatFailed");
            Assert.Equal("upstream_connection_reset", failure.Category);
            Assert.DoesNotContain("opaqueCredential", System.Text.Json.JsonSerializer.Serialize(failure));
            Assert.Null(failure.Detail);
        }
        finally { Directory.Delete(path, true); }
    }
    [Fact]
    public async Task WorkerLogsOnlyClosedExceptionTypesAndPolicyCategory()
    {
        var path = Path.Combine(Path.GetTempPath(), "recording-worker-log-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path); var id = store.Conversation("owner");
            store.Accept("owner", id, Guid.NewGuid().ToString(), "Offline fixture");
            var logger = new SafeLogger<BrowserTurnWorker>();
            using var worker = new BrowserTurnWorker(store, new FailedRunner(new BrowserPolicyException(409, "desktop_control_changed")), new ConfigurationBuilder().Build(), logger);
            await worker.StartAsync(default);
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.Read("owner", id).Turn!.Status != "failed") await Task.Delay(10, until.Token);
            await worker.StopAsync(default);
            Assert.Equal("desktop_control_changed", Assert.Single(store.ReadActivity("owner", id), a => a.Kind == "ChatFailed").Category);
            var line = Assert.Single(logger.Lines); Assert.Contains("BrowserPolicyException", line); Assert.Contains("desktop_control_changed", line);
            Assert.DoesNotContain("opaqueCredential", line);
        }
        finally { Directory.Delete(path, true); }
    }
    internal sealed class SafeLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        internal List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        { Assert.Null(ex); Lines.Add(formatter(state, ex)); }
    }
    private sealed class FailedRunner(Exception? error = null) : IBrowserTurnRunner
    {
        public Task RunAsync(string text, IReadOnlyList<BrowserMessage> previous, Func<string, CancellationToken, Task> emit, CancellationToken ct)
            => throw error ?? new HttpRequestException("opaqueCredential", new IOException("opaqueCredential", new SocketException((int)SocketError.ConnectionReset)));
    }
}
