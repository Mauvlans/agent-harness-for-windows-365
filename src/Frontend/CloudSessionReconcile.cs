using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentHarness.Frontend;

internal sealed record CloudReconcileEvidence(string Operator, DateTimeOffset ObservedAt, string Source,
    string Pool, int ActiveSessionsCount, int AvailableSessionsCount, DateTimeOffset RecordedAt, DateTimeOffset? EndAttemptObservedAt = null, string? SessionId = null, string? RemoteStatus = null);

/// <summary>OS/container-owner only, offline command. No HTTP endpoint, identity provider,
/// host, telemetry or upstream transport is constructed. Stop the app to obtain its lease.</summary>
internal static class CloudSessionReconcile
{
    internal static int Run(IConfiguration config, string[] args, TextWriter output, bool released = false)
    {
        try
        {
            if (CloudSessions.Enabled(config)) throw new InvalidOperationException();
            if (args.Length != (released ? 16 : 14)) throw new InvalidOperationException();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2) values.Add(args[i], args[i + 1]);
            if (!values.Keys.Order().SequenceEqual(new[] {"--key", "--pool", "--active", "--available", "--observed-at", "--operator", "--source"}.Concat(released ? ["--end-at"] : Array.Empty<string>()).Order())) throw new InvalidOperationException();
            if (!CloudSessionJournal.ValidKey(values["--key"]) || !Regex.IsMatch(values["--operator"], @"\A[A-Za-z][A-Za-z0-9 ._-]{0,79}\z")) throw new InvalidOperationException();
            if (values["--source"] != "graph-pool-sessionUsage") throw new InvalidOperationException();
            var evidence = new CloudReconcileEvidence(values["--operator"], DateTimeOffset.ParseExact(values["--observed-at"], "O", CultureInfo.InvariantCulture),
                values["--source"], values["--pool"], int.Parse(values["--active"], CultureInfo.InvariantCulture), int.Parse(values["--available"], CultureInfo.InvariantCulture), DateTimeOffset.UtcNow, released ? DateTimeOffset.ParseExact(values["--end-at"], "O", CultureInfo.InvariantCulture) : null);
            var directory = config["Frontend:SessionStatePath"] ?? Path.Combine(config["Frontend:ChatStatePath"] ?? throw new InvalidOperationException(), "sessions");
            using var journal = new CloudSessionJournal(directory);
            var row = released ? journal.ReconcileReleased(values["--key"], evidence) : journal.ReconcileNotAllocated(values["--key"], evidence);
            output.WriteLine(JsonSerializer.Serialize(new { key = row.Key, state = row.State, authority = row.Reconciliation }));
            return 0;
        }
        catch (Exception) { output.WriteLine("reconcile_refused: allocation must be OFF, app stopped, exact Unknown receipt and valid post-attempt Graph pool authority required; known-ID release also requires End attempt and available capacity"); return 1; }
    }
}
