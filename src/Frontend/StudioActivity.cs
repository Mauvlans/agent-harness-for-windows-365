namespace AgentHarness.Frontend;

// Closed vocabulary: never accept arbitrary event labels, provider tool names or error categories.
internal enum ActivityKind
{
    SessionRequested, McpConnecting, McpConnected, StartSent, SessionStarting, SessionLive, SessionEnded,
    SessionUnknown, EndRequested, EndSent, ReleaseRead, StatusRead,
    ChatAccepted, ChatStarted, ChatMcpConnecting, ChatMcpConnected, ChatToolCall, ChatToolDone,
    ModelDone, ChatFailed, DesktopToolCall, DesktopToolDone, DesktopToolFailed, ControlTaken, ControlReturned, HumanInput, DesktopToolDispatched, ViewerConnected, ViewerSdkConnected, ViewerFallback, ViewerControlling, ViewerViewOnly
}
internal sealed record StudioActivity(long Sequence, DateTimeOffset OccurredAt, string Source,
    string Kind, string Level, string Text, string? Detail, int? ErrorCode, string? Category, string? NextStep);
internal static class ActivityProjection
{
    internal static StudioActivity Create(long sequence, ActivityKind kind, string? detail = null, int? code = null)
    {
        var text = kind switch
        {
            ActivityKind.SessionRequested => "Session requested",
            ActivityKind.McpConnecting => "MCP connecting for session preparation",
            ActivityKind.McpConnected => "MCP connected · session tool discovery complete",
            ActivityKind.StartSent => "StartSession sent · one dispatch claimed",
            ActivityKind.SessionStarting => "Session result: Starting",
            ActivityKind.SessionLive => "Session result: Live",
            ActivityKind.SessionEnded => "Session result: Ended",
            ActivityKind.SessionUnknown => "Session result: Unknown",
            ActivityKind.EndRequested => "End requested · release not yet verified",
            ActivityKind.EndSent => "EndSession dispatch claimed · release not yet verified",
            ActivityKind.ReleaseRead => "Release verification read",
            ActivityKind.StatusRead => "Session status read",
            ActivityKind.ChatAccepted => "Chat turn accepted",
            ActivityKind.ChatStarted => "Chat turn started",
            ActivityKind.ChatMcpConnecting => "Chat MCP connecting",
            ActivityKind.ChatMcpConnected => "Chat MCP connected · discovery complete",
            ActivityKind.ChatToolCall => "Tool call: list_w365_tools (read only)",
            ActivityKind.ChatToolDone => "Tool result: discovery complete",
            ActivityKind.DesktopToolCall => "Cloud PC desktop tool requested · preparing dispatch",
            ActivityKind.DesktopToolDispatched => "Cloud PC action sent",
            ActivityKind.DesktopToolDone => "Cloud PC desktop tool completed",
            ActivityKind.DesktopToolFailed => "Cloud PC tool failed · turn may continue without claiming success",
            ActivityKind.ControlTaken => "Human control acknowledged · agent paused",
            ActivityKind.ControlReturned => "Agent control returned · awaiting a fresh turn",
            ActivityKind.HumanInput => "Presenter input completed on Cloud PC",
            ActivityKind.ViewerConnected => "Native viewer credentials issued · bound to this presenter and session",
            ActivityKind.ViewerSdkConnected => "Presenter tab reports native SDK connected · visible video requires verification",
            ActivityKind.ViewerFallback => "Snapshots · native video unavailable",
            ActivityKind.ViewerControlling => "SDK controlling acknowledgement · agent paused",
            ActivityKind.ViewerViewOnly => "SDK view-only acknowledgement · fresh agent epoch",
            ActivityKind.ModelDone => "Model done",
            ActivityKind.ChatFailed => "Chat failed",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var error = kind is ActivityKind.SessionUnknown or ActivityKind.ChatFailed or ActivityKind.DesktopToolFailed;
        return new(sequence, DateTimeOffset.UtcNow, "server", kind.ToString(), error ? "error" : "info", text,
            kind == ActivityKind.ChatFailed ? null : kind == ActivityKind.ViewerFallback ? (NativeViewer.SafeReason(detail) ? detail : "native_unavailable") : CloudResponseDiagnostic.SafeMessage(detail), code, error ? (kind == ActivityKind.ChatFailed ? BrowserTurnFailure.SafeCategory(detail) : kind == ActivityKind.DesktopToolFailed ? "desktop_unknown" : "session_outcome_unknown") : null,
            kind == ActivityKind.SessionUnknown ? "Do not start another session. Copy diagnostics and ask the operator to verify allocation or release."
            : kind == ActivityKind.ChatFailed ? "Reconnect to read the saved turn. Review diagnostics before sending a new message; the failed turn is not replayed." : null);
    }
}
