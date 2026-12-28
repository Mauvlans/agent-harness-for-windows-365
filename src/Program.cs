// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;

using Microsoft.Agents.A365.Observability.Extensions.AgentFramework;
using Microsoft.Agents.A365.Observability.Hosting.Caching;
using Microsoft.Agents.A365.Observability.Runtime;
using Microsoft.Agents.A365.Observability.Runtime.Tracing.Exporters;
using Microsoft.Agents.A365.Tooling.Extensions.AgentFramework.Services;
using Microsoft.Agents.A365.Tooling.Services;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Identity.Web;
using AgentHarness.Auth;
using AgentHarness.ComputerUse;
using AgentHarness.Frontend;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry;
using AgentHarness.Throttling;

// Exclusive journal maintenance: container owner only; never starts the web host.
if (args.FirstOrDefault() is "--reconcile-not-allocated" or "--reconcile-released")
{
    var config = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().Build();
    Environment.ExitCode = CloudSessionReconcile.Run(config, args[1..], Console.Out, released: args[0] == "--reconcile-released");
    return;
}

// Host-only diagnostic exits before constructing/listening on the web host or enabling telemetry.
if (args.Length == 1 && args[0] is "--verify-upstreams" or "--verify-browser-turn")
{
    var config = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().Build();
    McpEndpoint.Configure(config);
    Environment.ExitCode = args[0] == "--verify-browser-turn" ? await BrowserTurnReadiness.RunAsync(config) : await RuntimeReadiness.RunAsync(config);
    return;
}

if (args.Length == 1 && args[0] == "--verify-ari")
{
    var config = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().Build();
    Environment.ExitCode = await AriReadiness.RunAsync(config, Console.Out);
    return;
}

var builder = WebApplication.CreateBuilder(args);
HostConfigurationGuard.Validate(builder.Configuration, builder.Environment.IsDevelopment());
RuntimeHosting.Add(builder);

// ───── Telemetry & infrastructure ─────
// Aspire-style OpenTelemetry setup (metrics on by default; tracing block is opt-in).
builder.ConfigureOpenTelemetry();
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly());
builder.Services.AddControllers();
StudioPerformance.Add(builder.Services);
builder.Services.AddHttpClient("WebClient", client => client.Timeout = TimeSpan.FromSeconds(600));
builder.Services.AddHttpClient("BrowserMcp", client => client.Timeout = TimeSpan.FromSeconds(25))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
// Lazy construction: browser discovery cannot acquire agent credentials before presenter authorization.
builder.Services.AddSingleton<AgentUserMcpTokenProvider>();
builder.Services.AddSingleton<IAgentUserMcpTokenProvider>(p => p.GetRequiredService<AgentUserMcpTokenProvider>());
builder.Services.AddSingleton<IAriTokenProvider>(p => p.GetRequiredService<AgentUserMcpTokenProvider>());
    builder.Services.AddSingleton<IStudioGraphTokenProvider>(p => p.GetRequiredService<AgentUserMcpTokenProvider>());
builder.Services.AddHttpClient("BrowserModel", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(BrowserModelTransport.CreateHandler);
BrowserChat.Add(builder.Services, builder.Configuration);
builder.Services.AddHttpContextAccessor();
FrontendSessions.Add(builder.Services);
builder.Logging.AddConsole();

// ───── Microsoft Agent 365 (A365) services ─────
// The agentic cache exchanges a live Teams turn token; the service cache retains only
// the resulting bearer token for asynchronous batch export after the turn finishes.
var agenticTelemetryTokenCache = new AgenticTokenCache();
var serviceTelemetryTokenCache = new ServiceTokenCache();
builder.Services.AddSingleton(agenticTelemetryTokenCache);
builder.Services.AddSingleton<IExporterTokenCache<AgenticTokenStruct>>(agenticTelemetryTokenCache);
builder.Services.AddSingleton(serviceTelemetryTokenCache);
builder.Services.AddSingleton(new Agent365ExporterOptions
{
    ClusterCategory = "production",
    TokenResolver = serviceTelemetryTokenCache.GetObservabilityToken,
    UseS2SEndpoint = false
});
builder.Services.AddSingleton<Agent365ActivityTelemetry>();

// A365 tracing wires the platform's blueprint/tenant baggage into OTel so traces correlate
// with the A365 service-side observability backend.
builder.AddA365Tracing(config =>
{
    config.WithAgentFramework();
});

// A365 MCP tool registration: lets the agent enumerate and invoke MCP servers declared in
// ToolingManifest.json (e.g. mcp_W365ComputerUse for Cloud PC computer use).
builder.Services.AddSingleton<IMcpToolRegistrationService, McpToolRegistrationService>();
builder.Services.AddSingleton<IMcpToolServerConfigurationService, McpToolServerConfigurationService>();

// Per-user turn quota: 100 turns per rolling 24h, in-memory. Singleton so state is shared
// across the (transient) PlaygroundAgent instances. For multi-instance production, back this with
// a distributed store (AzureTableStorage or Redis) so counts are shared across instances.
builder.Services.AddSingleton<IUserTurnLimiter, UserTurnLimiter>();

// Screenshare (Computer-See/Control): in-memory ticket store, singleton so tickets are shared
// across the (transient) agent instances. State resets on restart (see IScreenshareTicketStore).
builder.Services.AddSingleton<IScreenshareTicketStore, ScreenshareTicketStore>();
builder.Services.Configure<ScreenshareOptions>(builder.Configuration.GetSection(ScreenshareOptions.SectionName));
builder.Services.AddSingleton<ScreenshareService>();
builder.Services.AddSingleton<IHirerResolver, GraphHirerResolver>();
builder.Services.AddSingleton<IScreenshareIssuer, ScreenshareIssuer>();

// ───── Auth & storage ─────
// Dedicated human OIDC only. No Bot adapter or bearer channel is registered.
builder.Services.AddAuthentication();
ScreenshareAuthentication.Add(builder.Services, builder.Configuration);

// Custom Responses-API orchestrator. Singleton: holds per-conversation history in memory.
builder.Services.AddSingleton<ResponsesOrchestrator>();

McpEndpoint.Configure(builder.Configuration);
var app = builder.Build();
CredentialExpiry.StartMonitor(app.Services, app.Configuration);

// Graceful W365 session cleanup on process shutdown. The W365 MCP gateway holds Cloud PC
// session checkouts on our behalf; abandoning them on app shutdown leaks the entitlement
// for several minutes until the gateway's idle timer reaps them. EndAllSessionsAsync walks
// every active conversation × sessionId and best-effort calls EndSession. Bounded at 15s
// so we never hang the host beyond its 30s default ShutdownTimeout.
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var orchestratorForShutdown = app.Services.GetRequiredService<ResponsesOrchestrator>();
var shutdownLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("W365ShutdownCleanup");
lifetime.ApplicationStopping.Register(() =>
{
    shutdownLogger.LogInformation("ApplicationStopping fired — beginning W365 session cleanup (bounded 15s).");
    var startedAt = DateTime.UtcNow;
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        orchestratorForShutdown.EndAllSessionsAsync(cts.Token).GetAwaiter().GetResult();
        shutdownLogger.LogInformation(
            "W365 session cleanup finished in {ElapsedMs} ms.",
            (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);
    }
    catch (Exception ex)
    {
        shutdownLogger.LogWarning(ex,
            "W365 shutdown cleanup encountered an unexpected error after {ElapsedMs} ms.",
            (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);
    }
});

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

RuntimeHosting.Use(app);
StudioHeaders.Use(app);
StudioPerformance.UseTiming(app);
app.UseResponseCompression();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// Nothing is served to a browser that has not signed in (pages, scripts, styles).
PageSignInGate.Use(app);
// Serve the presenter workspace from this same ASP.NET process/container. The
// gate above requires sign-in first; every /ui API call still authenticates independently.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = StudioPerformance.StaticCache });
FrontendEndpoints.Map(app);

// Health check endpoint for CI/CD pipelines and monitoring
app.MapGet("/api/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow,
    // Status word only (ok/warning/critical/expired/unknown); dates stay in readiness and logs.
    credentials = CredentialExpiry.Evaluate(app.Configuration, DateTimeOffset.UtcNow).Status }));

if (app.Environment.IsDevelopment())
{
    app.MapGet("/api/dev", () => "Windows 365 for Agents Playground");
    app.UseDeveloperExceptionPage();
    app.MapControllers().AllowAnonymous();

    // Hard coded for brevity and ease of testing. 
    // In production, this should be set in configuration.
    if (app.Configuration["StudioHosting:Mode"] is null && app.Urls.Count == 0)
        app.Urls.Add("http://127.0.0.1:3978");
}
else
{
    app.MapControllers();
}

app.Run();
namespace AgentHarness.Screenshare
{
    // Kept beside the host composition root so viewer auth can be tested without booting the agent.
    internal static class ScreenshareAuthentication
    {
        internal static void Add(IServiceCollection services, IConfiguration configuration)
        {
            // Never fall back to AzureAd or Connections: those may contain agent blueprint credentials.
            var viewer = configuration.GetSection("Screenshare:AzureAd");
            if (!viewer.Exists())
            {
                // Local development can use Screenshare:DevBypassOid without an OIDC registration.
                // Without this section, interactive viewing is unavailable; bot auth stays independent.
                return;
            }

            if (!Guid.TryParse(viewer["ClientId"], out var viewerId) || viewerId == Guid.Empty ||
                (Guid.TryParse(configuration["Connections:ServiceConnection:Settings:ClientId"], out var blueprintId) &&
                    viewerId == blueprintId))
            {
                throw new InvalidOperationException("Screenshare:AzureAd:ClientId must identify a separate human sign-in app, not the agent blueprint.");
            }
            if (!Guid.TryParse(viewer["TenantId"], out var tenantId) || tenantId == Guid.Empty)
            {
                throw new InvalidOperationException("Screenshare:AzureAd:TenantId must be a single tenant GUID.");
            }
            if (!HostConfigurationGuard.HasWebCredential(viewer))
            {
                throw new InvalidOperationException("Screenshare:AzureAd:ClientSecret (or a ClientCredentials certificate) is required for the viewer web app.");
            }

            services.AddAuthentication().AddMicrosoftIdentityWebApp(viewer);
            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
            {
                // This is a regular confidential web app, never an agent blueprint /authorize flow.
                o.ResponseType = "code";
                // Save tokens already issued at sign-in; never add Graph scopes or request consent here.
                o.SaveTokens = true;
                // Preserve the exact registered web callback; no wildcard or ticket-bearing callbacks.
                o.CallbackPath = "/signin-oidc";
                // Carry the controller's account picker request while preserving the library handler.
                o.Events ??= new OpenIdConnectEvents();
                // Remote authentication failures are never an authenticated session. Do not
                // log provider messages (authorization codes/correlation values may be present).
                // Retry once (stale correlation/code errors clear on a fresh attempt), then stop on a
                // page that does not start sign-in again: retrying every time turns a persistent failure
                // (for example a credential problem) into an endless redirect loop.
                o.Events.OnRemoteFailure = ctx =>
                {
                    ctx.HandleResponse();
                    const string retried = "__StudioSignInRetried";
                    if (ctx.Request.Cookies.ContainsKey(retried))
                    {
                        ctx.Response.Cookies.Delete(retried, new CookieOptions { Path = "/", Secure = ctx.Request.IsHttps });
                        ctx.Response.Redirect(PageSignInGate.SignInFailedPath);
                    }
                    else
                    {
                        ctx.Response.Cookies.Append(retried, "1", new CookieOptions
                        {
                            Path = "/", HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Lax,
                            MaxAge = TimeSpan.FromMinutes(2), IsEssential = true,
                        });
                        ctx.Response.Redirect("/ui/login?retry=1");
                    }
                    return Task.CompletedTask;
                };
                // Azure hosting: redeem the code with the managed identity, not a secret.
                WebSignInAssertion.Configure(o, viewer);
                var priorRedirect = o.Events.OnRedirectToIdentityProvider;
                o.Events.OnRedirectToIdentityProvider = async ctx =>
                {
                    if (priorRedirect is not null)
                    {
                        await priorRedirect(ctx);
                    }
                    if (ctx.Properties.Items.TryGetValue("prompt", out var prompt) && !string.IsNullOrEmpty(prompt))
                    {
                        ctx.ProtocolMessage.Prompt = prompt;
                    }
                };
            });
        }
    }
}
