using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class DesktopIoSchedulerTests
{
    [Fact]
    public async Task PassiveReadHasAbsoluteTwoSecondDeadlineAndReleasesOnFailure()
    {
        var scheduler = new DesktopIoScheduler();
        using (var read = await scheduler.EnterAsync(true, default))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.Infinite, read.Token).WaitAsync(TimeSpan.FromSeconds(3)));
        using var agent = await scheduler.EnterAsync(false, default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(agent.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelledAgentWaitCannotLeakGateOrAllowOverlappingCapture()
    {
        var scheduler = new DesktopIoScheduler();
        var read = await scheduler.EnterAsync(true, default);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.EnterAsync(false, cancelled.Token));
        Assert.True(read.Token.IsCancellationRequested);
        Assert.Equal(429, (await Assert.ThrowsAsync<BrowserPolicyException>(() => scheduler.EnterAsync(true, default))).Status);
        read.Dispose(); read.Dispose();
        using var next = await scheduler.EnterAsync(false, default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(next.Token.IsCancellationRequested);
    }
}
