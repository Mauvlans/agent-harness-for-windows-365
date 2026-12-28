using System.Text.Json;
namespace AgentHarness.Frontend;

internal enum ToolErrorCategory { Arguments, Policy, Discovery, Transport, Rejected, Image, Timeout, Unknown }
// Never carry exception text, arguments, RPC bodies or provider URLs into the model/activity.
internal sealed record BrowserToolFailure(string Tool, ToolErrorCategory Category, int? Code)
{
    internal static BrowserToolFailure From(string name, Exception ex)
    {
        var tool = name == "list_w365_tools" || CloudDesktop.Allowed.Contains(name) ? name : "unadvertised_tool";
        var category = ex switch
        {
            JsonException => ToolErrorCategory.Arguments,
            OperationCanceledException => ToolErrorCategory.Timeout,
            BrowserPolicyException p when p.Message == "frame_unavailable" => ToolErrorCategory.Image,
            BrowserPolicyException p when p.Message == "desktop_catalog_unavailable" => ToolErrorCategory.Discovery,
            BrowserPolicyException p when p.Status == 400 => ToolErrorCategory.Arguments,
            BrowserPolicyException => ToolErrorCategory.Policy,
            CloudSessionOutcomeException o when o.Diagnostic.IsError == true => ToolErrorCategory.Rejected,
            CloudSessionOutcomeException => ToolErrorCategory.Transport,
            InvalidOperationException i when i.Message is "session_identity_required" or "desktop_arguments_denied" => ToolErrorCategory.Arguments,
            InvalidOperationException i when i.Message is "session_tool_unavailable" or "desktop_catalog_unavailable" or "desktop_catalog_invalid" => ToolErrorCategory.Discovery,
            InvalidOperationException i when i.Message == "desktop_tool_failed" => ToolErrorCategory.Rejected,
            _ => ToolErrorCategory.Unknown
        };
        var code = ex is BrowserPolicyException policy ? policy.Status : ex is CloudSessionOutcomeException outcome ? outcome.Diagnostic.ErrorCode ?? outcome.Diagnostic.Http.LastOrDefault(h => h.Method == "tools/call" && h.Status != 200)?.Status : category switch { ToolErrorCategory.Arguments => 400, ToolErrorCategory.Discovery => 503, ToolErrorCategory.Rejected or ToolErrorCategory.Image => 502, ToolErrorCategory.Timeout => 504, _ => (int?)null };
        return new(tool, category, code);
    }
    internal string ModelOutput => JsonSerializer.Serialize(new { error = "tool_error", tool = Tool, category = Category.ToString().ToLowerInvariant(), code = Code,
        note = "Tool did not produce verified success. Do not claim a screenshot or repeat an uncertain action. If control changed or an effect is uncertain, stop desktop work; ask the presenter to inspect Activity and End the session if instructed." });
}
