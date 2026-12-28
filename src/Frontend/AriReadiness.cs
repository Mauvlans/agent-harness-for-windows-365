using Microsoft.Identity.Client;
namespace AgentHarness.Frontend;
// Owner CLI: exits before web host, journal/worker or telemetry creation; token acquisition only.
internal static class AriReadiness
{
    internal static async Task<int> RunAsync(IConfiguration config, TextWriter output, IAriTokenProvider? tokens = null)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var owned = tokens is null ? new AgentUserMcpTokenProvider(config) : null;
            var bearer = await (tokens ?? owned!).GetAriTokenAsync(deadline.Token).WaitAsync(deadline.Token);
            _ = AriCredential.Expires(bearer); bearer = null;
            await output.WriteLineAsync("{\"ariReady\":true,\"code\":\"ari_audience_expiry_verified\"}"); return 0;
        }
        catch (Exception ex)
        {
            var code = ex is MsalException msal ? msal.ErrorCode switch {
                "invalid_scope" => "invalid_scope", "invalid_client" => "invalid_client", "unauthorized_client" => "unauthorized_client", "invalid_grant" => "invalid_grant", _ => "ari_acquisition_failed"
            } : ex is BrowserPolicyException ? "ari_credential_invalid" : ex is OperationCanceledException ? "ari_acquisition_timeout" : "ari_acquisition_failed";
            await output.WriteLineAsync("{\"ariReady\":false,\"code\":\"" + code + "\"}"); return 2;
        }
    }
}
