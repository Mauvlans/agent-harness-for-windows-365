namespace AgentHarness.Frontend;

internal sealed class CloudSessionWorker : BackgroundService
{
    private readonly CloudSessionLifecycle lifecycle;
    public CloudSessionWorker(CloudSessionLifecycle lifecycle)
    {
        this.lifecycle = lifecycle;
        lifecycle.RecoverExisting();
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            try { await lifecycle.TickAsync(false, timeout.Token); }
            catch (Exception) when (!stoppingToken.IsCancellationRequested) { /* Fail closed; do not log provider text. Retry reads/cleanup only. */ }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await lifecycle.TickAsync(true, timeout.Token); } catch (Exception) { /* Durable journal survives abrupt shutdown. */ }
    }
}

internal static class CloudSessions
{
    internal static bool Enabled(IConfiguration config) => config.GetValue("Frontend:SessionCheckoutEnabled", false);
    internal static void Add(IServiceCollection services, IConfiguration config)
    {
        var root = config["Frontend:ChatStatePath"];
        if (root is null && !Enabled(config)) return;
        var directory = config["Frontend:SessionStatePath"] ?? (root is null ? throw new InvalidOperationException("Session checkout requires a durable state path.") : Path.Combine(root, "sessions"));
        services.AddSingleton(p => new SessionRecordingStore(config["Frontend:RecordingPath"] ?? Path.Combine(root ?? directory, "recordings"), config));
        services.AddSingleton(p => new CloudSessionJournal(directory, (old, row) =>
        {
            var recordings = p.GetRequiredService<SessionRecordingStore>();
            try
            {
                if (CloudSessionFrames.Watchable(row)) recordings.Ensure(row);
                if (row.EndRequested || CloudSessionJournal.Terminal(row.State) || row.State == "Unknown") recordings.End(row.Key);
            }
            catch { /* Recording failure must never suppress session/chat activity. */ }
            var store = p.GetService<BrowserTurnStore>();
            if (store is null) return;
            void Record(ActivityKind kind) => store.RecordActivity(row.Owner, row.Conversation, kind,
                kind == ActivityKind.SessionUnknown ? row.ResponseDiagnostic?.ErrorMessage : null,
                kind == ActivityKind.SessionUnknown ? row.ResponseDiagnostic?.ErrorCode : null);
            if (old is null) Record(ActivityKind.SessionRequested);
            if (row.Attempted && old?.Attempted != true) Record(ActivityKind.StartSent);
            if (row.EndRequested && old?.EndRequested != true) Record(ActivityKind.EndRequested);
            if (row.EndAttempted && old?.EndAttempted != true) Record(ActivityKind.EndSent);
            if (row.ReleaseReads > (old?.ReleaseReads ?? 0)) Record(ActivityKind.ReleaseRead);
            if (row.StatusReads > (old?.StatusReads ?? 0)) Record(ActivityKind.StatusRead);
            if (old?.State != row.State && row.State != "Requesting")
                Record(row.State switch { "Starting" => ActivityKind.SessionStarting, "Live" => ActivityKind.SessionLive,
                    "Ended" or "Ended-NotAllocated" or "Ended-Released" => ActivityKind.SessionEnded, "Ending" => ActivityKind.EndRequested, _ => ActivityKind.SessionUnknown });
        }));
        services.AddSingleton<ICloudSessionMcpTransport, CloudSessionMcpTransport>();
        services.AddSingleton<IStudioPoolAuthority, StudioPoolAuthority>();
        services.AddSingleton<CloudSessionRecovery>();
        services.AddSingleton<CloudSessionFrames>();
        services.AddSingleton<NativeViewer>();
        services.AddSingleton<CloudDesktop>();
        services.AddSingleton<ICloudSessionGateway, McpCloudSessionGateway>();
        services.AddSingleton(p => new CloudSessionLifecycle(p.GetRequiredService<CloudSessionJournal>(), p.GetRequiredService<ICloudSessionGateway>(), () => Enabled(config),
            (row, kind) => p.GetService<BrowserTurnStore>()?.RecordActivity(row.Owner, row.Conversation, kind),
            row => TimeSpan.FromMinutes(PresenterProfiles.IdleMinutes(p.GetService<PresenterProfileStore>(), row.Owner)),
            row => p.GetService<BrowserTurnStore>()?.Read(row.Owner, row.Conversation).Turn?.Status is "accepted" or "queued" or "running" or "cancelling"));
        services.AddHostedService<CloudSessionWorker>();
        services.AddHostedService<SessionRecordingWorker>();
        services.AddHostedService<RecordingAssemblyWorker>();
    }
    internal static object? Snapshot(IServiceProvider services, string owner, string conversation)
    {
        var row = services.GetService<CloudSessionJournal>()?.Read(owner, conversation);
        if (row is null) return null;
        return new { id = row.SessionId ?? row.Key, status = row.State switch { "Requesting" or "Starting" => "acquiring", "Live" => "ready", "Ending" => "ending", "Ended" or "Ended-NotAllocated" or "Ended-Released" => "ended", _ => "unknown" },
            idleEndsAt = row.LastActivityAt.AddMinutes(PresenterProfiles.IdleMinutes(services.GetService<PresenterProfileStore>(), owner)),
            sessionKey = row.Key, canVerifyRelease = row.State == "Unknown" && row.Attempted,
            recordingId = row.Key, recordingOn = services.GetService<SessionRecordingStore>()?.Status(row.Key).On == true && services.GetService<IConfiguration>() is {} recordingConfig && Enabled(recordingConfig) && CloudSessionFrames.Watchable(row),
            lifecycleState = row.State, canEnd = !CloudSessionJournal.Terminal(row.State), canWatch = CloudSessionFrames.Watchable(row), viewerKind = "native", nativeViewerBound = row.NativeViewerBound, controlEpoch = row.ControlEpoch, controlOwner = row.HumanControl ? "human" : "agent", controlReady = services.GetRequiredService<CloudSessionJournal>().DesktopIdle(row.Key), error = row.Error, capacity = (int?)null, releaseVerified = row.State == "Ended-Released" || (row.State == "Ended" && row.Attempted), releaseAuthority = row.State == "Ended-Released" ? row.Reconciliation?.Source ?? "operator-graph-pool-sessionUsage" : null };
    }
}
