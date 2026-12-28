using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
namespace AgentHarness.Frontend;

// The lifecycle permit interface is generic: desktop uses a different concrete permit,
// with a saved receipt and control epoch, never the allocation permit.
internal sealed class CloudDesktopDispatch(CloudSessionJournal journal, CloudSessionReceipt bound, bool human, string? key, CancellationToken ct, bool observationOnly = false, Action? dispatched = null) : ICloudSessionStartDispatch
{
    public Task<T> SendAsync<T>(Func<Task<T>> send)
    {
        ct.ThrowIfCancellationRequested();
        return journal.DispatchDesktop(bound, human, key, async () => {
            dispatched?.Invoke();
            var result = await send();
            _ = CloudDesktop.Project(JsonSerializer.SerializeToElement(result));
            return result;
        }, observationOnly);
    }
}
internal sealed record DesktopResult(string Text, string? Image = null, bool Paused = false);
internal sealed class CloudDesktop(CloudSessionJournal journal, ICloudSessionMcpTransport transport, IConfiguration config)
{
    // Deliberately no lifecycle, shell/Python, cookies, uploads, reset, or arbitrary JS.
    internal static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) {
        "take_screenshot", "click", "type_text", "press_keys", "scroll", "move_mouse",
        "list_windows", "get_accessibility_tree", "find_ui_element", "get_system_info",
        "browser_navigate", "browser_back", "browser_forward", "browser_reload", "browser_get_title",
        "browser_get_text", "browser_snapshot", "browser_click", "browser_type", "browser_press_keys",
        "browser_screenshot", "browser_click_ref", "browser_type_ref", "browser_keypress_ref"
    };
    internal string State(string owner, string conversation) => journal.Read(owner, conversation)?.State ?? "None";
    internal CloudSessionReceipt? Bind(string owner, string conversation)
    {
        var row = journal.Read(owner, conversation);
        return CloudSessionFrames.Watchable(row) && row!.AgentUser == config["Frontend:AgentUserId"] ? row : null;
    }
    internal bool Uncertain(CloudSessionReceipt bound) => journal.Read(bound.Owner, bound.Conversation)?.DesktopUncertain == true;
    private void Check(CloudSessionReceipt bound, bool human, bool observationOnly = false)
    {
        var row = Bind(bound.Owner, bound.Conversation);
        if (row is null || (row.DesktopUncertain && !observationOnly) || row.Key != bound.Key || row.ControlEpoch != bound.ControlEpoch || row.HumanControl != human)
            throw new BrowserPolicyException(409, "desktop_control_changed");
    }
    internal async Task<Tool[]> CatalogAsync(CloudSessionReceipt bound, CancellationToken ct)
    {
        Check(bound, false, observationOnly: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var catalog = await transport.ListDesktopAsync(bound.SessionId!, timeout.Token);
        Check(bound, false, observationOnly: true);
        return catalog.Where(t => Allowed.Contains(t.Name) && (!Uncertain(bound) || t.Name is "take_screenshot" or "browser_screenshot")).ToArray();
    }
    internal static object ModelTool(Tool tool)
    {
        var schema = JsonNode.Parse(tool.InputSchema.GetRawText())!.AsObject();
        if (schema["properties"] is JsonObject props) props.Remove("sessionId");
        if (schema["required"] is JsonArray required)
            for (var i = required.Count - 1; i >= 0; i--) if (required[i]?.GetValue<string>() == "sessionId") required.RemoveAt(i);
        schema["additionalProperties"] = false;
        return new { type = "function", name = tool.Name, description = tool.Description ?? tool.Name, parameters = schema, strict = false };
    }
    internal async Task<DesktopResult> InvokeAsync(CloudSessionReceipt bound, string name, JsonElement arguments, CancellationToken ct, bool human = false, string? commandKey = null, Action? dispatched = null)
    {
        Check(bound, human, observationOnly: name is "take_screenshot" or "browser_screenshot");
        if (!Allowed.Contains(name) || arguments.ValueKind != JsonValueKind.Object || arguments.GetRawText().Length > 16000 ||
            arguments.EnumerateObject().Any(p => p.Name.Equals("sessionId", StringComparison.OrdinalIgnoreCase)) || arguments.EnumerateObject().Select(p => p.Name).Distinct().Count() != arguments.EnumerateObject().Count())
            throw new BrowserPolicyException(400, "desktop_arguments_denied");
        if (human && name is not ("click" or "type_text" or "press_keys")) throw new BrowserPolicyException(400, "human_tool_denied");
        if (name == "browser_navigate" && (!arguments.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new BrowserPolicyException(400, "desktop_url_denied");
        var args = arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        args["sessionId"] = bound.SessionId;
        // Bound upstream execution too; cancellation of the HTTP request alone cannot undo effects.
        if (args.ContainsKey("timeoutMs")) args["timeoutMs"] = 10000;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var result = await transport.CallAsync(name, args, timeout.Token, new CloudDesktopDispatch(journal, bound, human, commandKey, timeout.Token, name is "take_screenshot" or "browser_screenshot", dispatched));
        // Send-boundary policy prevents the next action. A validated reply from the
        // already-dispatched action remains real evidence even if Take changed epoch.
        var current = journal.Read(bound.Owner, bound.Conversation);
        var paused = current?.Key != bound.Key || current.ControlEpoch != bound.ControlEpoch || current.HumanControl != human || !CloudSessionFrames.Watchable(current);
        var observation = Project(result);
        if (paused) return observation with { Text = observation.Text + "\nAgent paused by presenter after this action completed. Do not perform further actions; wait for a fresh presenter instruction.", Paused = true };
        journal.Touch(bound.Owner, bound.Conversation);
        return observation;
    }
    internal static DesktopResult Project(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || result.GetRawText().Length > 4 * 1024 * 1024 ||
            result.EnumerateObject().Any(p => p.Name.Equals("isError", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.False))
            throw new InvalidOperationException("desktop_tool_failed");
        string? image = null;
        var text = new List<string>();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var kind) && kind.GetString() == "image")
                    image = Convert.ToBase64String(CloudSessionFrames.Parse(result));
                if (item.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String) text.Add(value.GetString()!);
            }
        var output = string.Join("\n", text);
        // Tool results are untrusted observation; credential-bearing connection URLs never go to model/history.
        output = System.Text.RegularExpressions.Regex.Replace(output, @"(?i)(?:https?://\S+|Bearer\s+\S+)", "[redacted]");
        if (output.Length > 16000) output = output[..16000];
        return new(output.Length == 0 ? (image is null ? "Tool returned no text. Verify before claiming success." : "Screenshot captured.") : output, image);
    }
}
