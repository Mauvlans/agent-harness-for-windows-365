using Azure.Core;

namespace AgentHarness.Frontend;

/// <summary>Settings > Connections. The same checks as <c>--verify-upstreams</c>, run on demand by a presenter.
/// Results carry fixed codes only; never tokens, claims or provider messages. No Cloud PC session is created.</summary>
internal static class StudioConnections
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static object? last;
    private static DateTimeOffset lastAt;

    internal static void Add(IServiceCollection services) =>
        services.AddHttpClient("StudioConnections", c => c.Timeout = TimeSpan.FromSeconds(35))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

    private static object Static(IConfiguration config)
    {
        Uri.TryCreate(config["AIServices:AzureOpenAI:Endpoint"], UriKind.Absolute, out var endpoint);
        return new
        {
            agent = config["Frontend:AgentDisplayName"] ?? "Harness agent",
            organization = config["Frontend:OrganizationName"],
            model = config["AIServices:AzureOpenAI:DeploymentName"],
            modelHost = endpoint?.Host,
            poolConfigured = Guid.TryParseExact(config["Frontend:SessionPoolId"], "D", out _),
            sessionsEnabled = CloudSessions.Enabled(config)
        };
    }

    internal static void Map(WebApplication app)
    {
        if (!BrowserChat.Enabled(app.Configuration)) return;
        var config = app.Configuration;
        app.MapGet("/ui/connections", async (HttpContext ctx) =>
        {
            try { await BrowserChat.Authorize(ctx, config, false); }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            return Results.Json(new { install = Static(config), lastCheck = last, checkedAt = last is null ? (DateTimeOffset?)null : lastAt });
        });
        app.MapPost("/ui/connections/check", async (HttpContext ctx, IHttpClientFactory clients) =>
        {
            try { await BrowserChat.Authorize(ctx, config, true); }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            // One check at a time, at most every 20 seconds: each check makes a small model call.
            if (!await Gate.WaitAsync(0)) return Results.Json(new { error = "check_in_progress" }, statusCode: 429);
            try
            {
                if (last is not null && DateTimeOffset.UtcNow - lastAt < TimeSpan.FromSeconds(20))
                    return Results.Json(new { install = Static(config), lastCheck = last, checkedAt = lastAt });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                var http = clients.CreateClient("StudioConnections");
                var provider = ctx.RequestServices.GetService<AgentUserMcpTokenProvider>();
                if (provider is null) return Results.Json(new { error = "check_unavailable" }, statusCode: 503);
                string? token = null;
                var mcp = await RuntimeReadiness.CheckMcpAsync(config, async () => token = await provider.GetAccessTokenAsync(timeout.Token),
                    () => BrowserMcpDiscovery.ListAsync(new HeldToken(() => token!), http, timeout.Token));
                var model = await RuntimeReadiness.CheckModelAsync(config, http, async () =>
                    (await ModelCredential.Create(config).GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), timeout.Token)).Token, timeout.Token);
                var pool = await RuntimeReadiness.CheckPoolReadAsync(config, http, () => provider.GetGraphTokenAsync(timeout.Token), timeout.Token);
                last = new { agent = new { pass = mcp.Pass, error = mcp.Pass ? null : mcp.Error }, tools = new { pass = mcp.Pass, count = mcp.ToolCount }, model = new { pass = model.Pass, error = model.Pass ? null : model.Error }, pool };
                lastAt = DateTimeOffset.UtcNow;
                return Results.Json(new { install = Static(config), lastCheck = last, checkedAt = lastAt });
            }
            finally { Gate.Release(); }
        });
    }

    private sealed class HeldToken(Func<string> get) : IAgentUserMcpTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(get());
    }
}
