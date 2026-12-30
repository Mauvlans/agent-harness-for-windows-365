using Microsoft.AspNetCore.Http;

namespace AgentHarness.Telemetry;

/// <summary>Makes text a caller controls safe to log: it stays on one line, carries no terminal codes and is short.</summary>
internal static class LogSafe
{
    private const int MaxLength = 100;

    internal static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "(none)";
        var kept = value.Length <= MaxLength ? value : value[..MaxLength];
        var line = string.Create(kept.Length, kept, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = char.IsControl(source[i]) || source[i] is '\u2028' or '\u2029' ? ' ' : source[i];
        });
        // The loop already removed these; static analysis recognizes this form.
        line = line.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= MaxLength ? line : line + "\u2026";
    }

    /// <summary>HTTP allows any token as a method, so only well-known ones are logged by name.</summary>
    internal static string Method(string method) => method switch
    {
        "GET" => "GET", "HEAD" => "HEAD", "POST" => "POST", "PUT" => "PUT", "PATCH" => "PATCH",
        "DELETE" => "DELETE", "OPTIONS" => "OPTIONS", _ => "other",
    };
}
