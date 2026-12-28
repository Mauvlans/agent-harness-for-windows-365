using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace AgentHarness.Frontend;

/// <summary>Human-only workspace routes. Bot JWT authentication remains on /api/messages.</summary>
internal static class FrontendEndpoints
{
    internal static void Map(WebApplication app)
    {
        PresenterProfiles.Map(app);
        PresenterDirectory.Map(app);
        StudioConnections.Map(app);
        FrontendSessions.Map(app);
        BrowserChat.Map(app);
        SessionRecordings.Map(app);
        app.MapGet("/ui/login", (IConfiguration config) =>
        {
            if (!config.GetSection("Screenshare:AzureAd").Exists())
                return Results.Problem("Presenter sign-in is not configured.", statusCode: 503);
            return Results.Challenge(new AuthenticationProperties { RedirectUri = "/" },
                [OpenIdConnectDefaults.AuthenticationScheme]);
        });

        app.MapGet("/ui/mcp/tools", async (HttpContext context, IConfiguration config) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!config.GetSection("Screenshare:AzureAd").Exists())
                return Results.Problem("Presenter sign-in is not configured.", statusCode: 503);
            var auth = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (!auth.Succeeded || auth.Principal is null) return Results.Unauthorized();
            if (!PresenterAuthorization.IsAllowed(context, auth.Principal, config)) return Results.StatusCode(403);
            var origin = context.Request.Headers.Origin;
            var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
            var fetchSite = context.Request.Headers["Sec-Fetch-Site"];
            if ((origin.Count > 0 && (origin.Count != 1 || !string.Equals(origin[0], expectedOrigin, StringComparison.OrdinalIgnoreCase))) ||
                fetchSite == "cross-site" || fetchSite == "same-site")
                return Results.StatusCode(403);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                var tokens = context.RequestServices.GetRequiredService<IAgentUserMcpTokenProvider>();
                using var http = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("BrowserMcp");
                var tools = await BrowserMcpDiscovery.ListAsync(tokens, http, timeout.Token);
                if (tools.Length == 0)
                    return Results.Problem("MCP discovery is unavailable.", statusCode: 502);
                return Results.Json(new
                {
                    discoveryReady = true,
                    server = BrowserMcpDiscovery.ServerName,
                    tools,
                    capabilities = new { chat = false, stream = false }
                });
            }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                // Identity/transport exceptions may contain credentials or upstream content.
                // Do not log or return them, even when the development exception page is enabled.
                return Results.Problem("MCP discovery is unavailable.", statusCode: 502);
            }
        });

        app.MapGet("/ui/me", async (HttpContext context, IConfiguration config) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!config.GetSection("Screenshare:AzureAd").Exists())
                return Results.Problem("Presenter sign-in is not configured.", statusCode: 503);
            var auth = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (!auth.Succeeded || auth.Principal is null) return Results.Unauthorized();
            context.User = auth.Principal;
            if (!PresenterAuthorization.IsAllowed(context, auth.Principal, config))
                // Identity and account-exit CSRF only: never create/read a conversation for a denied user.
                return Results.Json(new
                {
                    authenticated = true, authorized = false, error = "presenter_denied",
                    displayName = FrontendSessions.AccountName(auth.Principal),
                    csrfToken = FrontendSessions.Csrf(context),
                    capabilities = new { chat = false, stream = false, sessionCheckout = false }
                }, statusCode: 403);
            if (BrowserChat.Enabled(config))
            {
                try { return await BrowserChat.Me(context, config); }
                catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
                catch (Exception) { return Results.Json(new { error = "chat_unavailable" }, statusCode: 503); }
            }
            var name = FrontendSessions.AccountName(auth.Principal);
            context.User = auth.Principal;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new
            {
                csrfToken = FrontendSessions.Csrf(context),
                authenticated = true,
                presenter = string.IsNullOrWhiteSpace(name) ? "Presenter" : name[..Math.Min(128, name.Length)],
                agent = string.IsNullOrWhiteSpace(config["Frontend:AgentDisplayName"])
                    ? "Harness agent" : config["Frontend:AgentDisplayName"],
                capabilities = new { chat = false, stream = false },
                note = "Web conversation and same-page live viewer require the F0 integration gate."
            });
        });
    }
}
