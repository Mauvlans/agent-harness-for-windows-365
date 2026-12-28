namespace AgentHarness.Frontend;

/// <summary>One desktop client at a time. Passive reads skip busy work and yield
/// immediately to agent discovery/actions, rather than consuming their deadline.
/// Cancellation never releases the gate early: the SDK/client must unwind first.</summary>
internal sealed class DesktopIoScheduler
{
    private readonly object sync = new();
    private readonly SemaphoreSlim io = new(1, 1);
    private CancellationTokenSource? capture;
    private int waiting;

    internal async Task<Lease> EnterAsync(bool passive, CancellationToken ct)
    {
        if (passive)
        {
            lock (sync)
            {
                ct.ThrowIfCancellationRequested();
                if (waiting != 0 || !io.Wait(0)) throw new BrowserPolicyException(429, "frame_rate_limited");
                capture = CancellationTokenSource.CreateLinkedTokenSource(ct);
                capture.CancelAfter(TimeSpan.FromSeconds(2));
                return new Lease(this, capture.Token, capture);
            }
        }
        lock (sync)
        {
            waiting++;
            // CancelAsync avoids invoking SDK cancellation callbacks inside our lock.
            if (capture is not null) _ = capture.CancelAsync();
        }
        try { await io.WaitAsync(ct); }
        finally { lock (sync) waiting--; }
        return new Lease(this, ct, null);
    }

    internal sealed class Lease(DesktopIoScheduler owner, CancellationToken token, CancellationTokenSource? source) : IDisposable
    {
        private bool disposed;
        internal CancellationToken Token => token;
        public void Dispose()
        {
            lock (owner.sync)
            {
                if (disposed) return;
                disposed = true;
                if (source is not null) { owner.capture = null; source.Dispose(); }
                owner.io.Release();
            }
        }
    }
}
