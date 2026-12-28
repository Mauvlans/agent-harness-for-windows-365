using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;

namespace AgentHarness.Frontend;

internal sealed record ReadinessReceipt(bool Pass, string? Error = null, int? ToolCount = null, bool? ReplyOk = null);

/// <summary>OS/container-owner CLI only. No HTTP route, claims dump, tool invocation or session allocation.</summary>
internal static class RuntimeReadiness
{
    private const string Audience = "da81128c-e5b5-4f9e-8d89-50d906f107c5";
    internal static async Task<int> RunAsync(IConfiguration config)
    {
        McpEndpoint.Configure(config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(35) };
        ReadinessReceipt mcp;
        try
        {
            using var provider = new AgentUserMcpTokenProvider(config);
            string? token = null;
            mcp = await CheckMcpAsync(config, async () => token = await provider.GetAccessTokenAsync(timeout.Token),
                () => BrowserMcpDiscovery.ListAsync(new HeldToken(() => token!), http, timeout.Token));
        }
        catch (Exception ex) { mcp = new(false, Code(ex)); }
        var model = await CheckModelAsync(config, http, async () =>
        {
            // Deliberately only the dedicated model identity: no CLI/developer fallback.
            TokenCredential credential = ModelCredential.Create(config);
            return (await credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), timeout.Token)).Token;
        }, timeout.Token);
        var credentials = CredentialExpiry.Evaluate(config, DateTimeOffset.UtcNow);
        object poolRead;
        try
        {
            using var provider = new AgentUserMcpTokenProvider(config);
            poolRead = await CheckPoolReadAsync(config, http, () => provider.GetGraphTokenAsync(timeout.Token), timeout.Token);
        }
        catch (Exception ex) { poolRead = new { status = "unavailable", error = Code(ex) }; }
        Console.WriteLine(JsonSerializer.Serialize(new { observedUtc = DateTimeOffset.UtcNow, mcp, model, credentials, poolRead, mcpEndpoint = McpEndpoint.Current.AbsolutePath, sessionCreated = false }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return mcp.Pass && model.Pass && credentials.Status is not ("expired" or "invalid") ? 0 : 1;
    }

    internal static async Task<ReadinessReceipt> CheckMcpAsync(IConfiguration config, Func<Task<string>> acquire, Func<Task<string[]>> list)
    {
        try
        {
            if (config["Frontend:McpAudience"] != Audience) return new(false, "audience_mismatch");
            // SDK acquisition establishes token provenance; these checks pin the returned identity.
            // This is not a general JWT signature validator and never accepts browser-supplied tokens.
            var jwt = (await acquire()).Split('.');
            var payload = jwt[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            var c = doc.RootElement;
            if (c.GetProperty("aud").GetString() != Audience || c.GetProperty("tid").GetString() != config["TokenValidation:TenantId"] ||
                c.GetProperty("oid").GetString() != config["Frontend:AgentUserId"] ||
                !c.GetProperty("scp").GetString()!.Split(' ').Contains("Tools.ListInvoke.All", StringComparer.Ordinal))
                return new(false, "token_claim_mismatch");
            var tools = await list();
            return tools.Length > 0 ? new(true, ToolCount: tools.Length) : new(false, "empty_tools");
        }
        catch (Exception ex) { return new(false, Code(ex)); }
    }

    /// <summary>Optional owner-recovery authority (installer "recoveryRead"). Informational: it never fails readiness,
    /// because MCP exact-session reads and the operator CLI remain the fallback.</summary>
    internal static async Task<object> CheckPoolReadAsync(IConfiguration config, HttpClient http, Func<Task<string>> acquire, CancellationToken ct)
    {
        var pool = config["Frontend:SessionPoolId"];
        if (!Guid.TryParseExact(pool, "D", out _)) return new { status = "not_configured" };
        try
        {
            var row = new CloudSessionReceipt("readiness", "readiness", pool!, config["Frontend:AgentUserId"] ?? "", "readiness", "Readiness", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var (status, observation) = await StudioPoolAuthority.GetAsync(http, await acquire(), row, ct);
            return observation is null ? new { status = "unavailable", error = "http_" + status }
                : new { status = "ok", active = observation.Active, available = observation.Available };
        }
        catch (Exception ex) { return new { status = "unavailable", error = Code(ex) }; }
    }

    internal static async Task<ReadinessReceipt> CheckModelAsync(IConfiguration config, HttpClient http, Func<Task<string>> acquire, CancellationToken ct)
    {
        try
        {
            var endpoint = new Uri(config["AIServices:AzureOpenAI:Endpoint"]!);
            var model = config["AIServices:AzureOpenAI:DeploymentName"];
            if (endpoint.Scheme != "https" || !endpoint.Host.EndsWith(".openai.azure.com", StringComparison.Ordinal) ||
                endpoint.Port != 443 || endpoint.AbsolutePath != "/" || endpoint.Query != "" || endpoint.UserInfo != "" || string.IsNullOrWhiteSpace(model))
                return new(false, "model_configuration");
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "openai/v1/responses"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await acquire());
            request.Content = JsonContent.Create(new { model, input = "Reply with OK only.", max_output_tokens = 32, store = false });
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return new(false, "http_" + (int)response.StatusCode, ReplyOk: false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var ok = root.GetProperty("status").GetString() == "completed" && root.GetProperty("output").EnumerateArray().Any(item =>
                item.TryGetProperty("content", out var content) && content.EnumerateArray().Any(part =>
                    part.GetProperty("type").GetString() == "output_text" && !string.IsNullOrWhiteSpace(part.GetProperty("text").GetString())));
            return new(ok, ok ? null : "empty_or_incomplete_reply", ReplyOk: ok);
        }
        catch (Exception ex) { return new(false, Code(ex), ReplyOk: false); }
    }

    // Fixed codes only. Never return exception messages, response bodies, claims or arbitrary provider strings.
    private static string Code(Exception ex) => ex switch
    {
        MsalException => "identity_error",
        AuthenticationFailedException => "identity_error",
        HttpRequestException h when h.StatusCode.HasValue => "http_" + (int)h.StatusCode.Value,
        OperationCanceledException => "timeout",
        _ => "verification_failed"
    };
    private sealed class HeldToken(Func<string> get) : IAgentUserMcpTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(get());
    }
}
