using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentHarness.Frontend;

internal sealed record CredentialExpiryItem(string Name, DateTimeOffset? ExpiresUtc, int? DaysLeft, string Status);
internal sealed record CredentialExpiryReport(string Status, CredentialExpiryItem[] Items);

/// <summary>
/// Expiry dates of the app credentials this runtime uses, recorded by the installer (or operator) as
/// <c>Studio:CredentialExpiry:{Name}=ISO-8601</c>. Live 2026-12-04: all three 30-day secrets lapsed on
/// the same day and chat failed with generic upstream errors, never an auth error. This turns that
/// into an explicit, early signal. Dates only; never credential material.
/// </summary>
internal static partial class CredentialExpiry
{
    internal const int WarningDays = 30;
    internal const int CriticalDays = 7;
    private static readonly string[] Order = ["ok", "unknown", "warning", "critical", "expired", "invalid"];

    internal static CredentialExpiryReport Evaluate(IConfiguration config, DateTimeOffset now)
    {
        var items = new List<CredentialExpiryItem>();
        foreach (var entry in config.GetSection("Studio:CredentialExpiry").GetChildren())
        {
            if (!Name().IsMatch(entry.Key) ||
                !DateTimeOffset.TryParse(entry.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end))
            {
                items.Add(new(Name().IsMatch(entry.Key) ? entry.Key : "(invalid)", null, null, "invalid"));
                continue;
            }
            var days = (int)Math.Floor((end - now).TotalDays);
            var status = end <= now ? "expired" : days <= CriticalDays ? "critical" : days <= WarningDays ? "warning" : "ok";
            items.Add(new(entry.Key, end.ToUniversalTime(), days, status));
        }
        if (items.Count == 0) return new("unknown", []);
        var worst = items.Select(i => Array.IndexOf(Order, i.Status)).Max();
        return new(Order[worst], items.OrderBy(i => i.Name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Logs once at startup and then daily, so an operator sees it in container logs.</summary>
    internal static void StartMonitor(IServiceProvider services, IConfiguration config)
    {
        var log = services.GetService<ILoggerFactory>()?.CreateLogger("Studio.CredentialExpiry");
        var lifetime = services.GetService<IHostApplicationLifetime>();
        _ = Task.Run(async () =>
        {
            var stop = lifetime?.ApplicationStopping ?? CancellationToken.None;
            while (!stop.IsCancellationRequested)
            {
                var report = Evaluate(config, DateTimeOffset.UtcNow);
                foreach (var i in report.Items.Where(i => i.Status != "ok"))
                    log?.LogWarning("Studio credential {Name} status={Status} expiresUtc={Expires} daysLeft={Days}", i.Name, i.Status, i.ExpiresUtc, i.DaysLeft);
                if (report.Status == "unknown")
                    log?.LogWarning("Studio credential expiry is not recorded (Studio:CredentialExpiry:*); expiry cannot be warned about.");
                try { await Task.Delay(TimeSpan.FromHours(24), stop); } catch (OperationCanceledException) { break; }
            }
        });
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{0,31}$")]
    private static partial Regex Name();
}
