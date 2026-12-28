namespace AgentHarness.Frontend;

internal static class BrowserTurnFailure
{
    internal static string Category(Exception error) => error switch
    {
        BrowserPolicyException p when p.Message == "desktop_control_changed" => "desktop_control_changed",
        BrowserPolicyException => "chat_policy_error",
        ObjectDisposedException => "upstream_disposed",
        OperationCanceledException => "turn_cancelled_or_timeout",
        HttpRequestException when BrowserModelTransport.IsConnectionReset(error) => "upstream_connection_reset",
        HttpRequestException => "upstream_http_error",
        IOException => "upstream_io_error",
        _ => "chat_upstream"
    };
    // Type names are closed, including nested SDK wrappers; no messages/stack traces.
    internal static string ExceptionShape(Exception error)
    {
        var names = new List<string>();
        for (Exception? current = error; current is not null && names.Count < 6; current = current.InnerException)
            names.Add(current switch
            {
                BrowserPolicyException => "BrowserPolicyException", CloudSessionOutcomeException => "CloudSessionOutcomeException",
                ObjectDisposedException => "ObjectDisposedException", OperationCanceledException => "OperationCanceledException",
                HttpRequestException => "HttpRequestException", System.Net.Sockets.SocketException => "SocketException",
                IOException => "IOException", System.Text.Json.JsonException => "JsonException",
                InvalidOperationException => "InvalidOperationException", _ => "Exception"
            });
        return string.Join(">", names);
    }
    internal static string SafeCategory(string? category) => category is
        "turn_cancelled_or_timeout" or "upstream_connection_reset" or "upstream_http_error" or "upstream_io_error" or "desktop_control_changed" or "chat_policy_error" or "upstream_disposed"
        ? category : "chat_upstream";
}
