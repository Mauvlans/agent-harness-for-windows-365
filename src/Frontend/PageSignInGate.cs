using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace AgentHarness.Frontend;

/// <summary>
/// Keeps the whole site behind Microsoft sign-in: a browser without a Studio cookie is sent to Entra
/// before any page or script is served. APIs keep answering 401 for themselves; the sign-in callbacks,
/// health check and the signed-out page stay reachable so sign-in and sign-out can complete.
/// </summary>
internal static class PageSignInGate
{
    internal const string SignedOutPath = "/signed-out";
    internal const string SignInFailedPath = "/signed-out?signin=failed";

    private const string SignedOutHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Signed out · Agent Harness for Windows 365</title></head>
        <body><main><h1>You're signed out</h1><p><a href="/ui/login">Sign in again</a></p></main></body></html>
        """;

    private const string SignInFailedHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Sign-in didn't finish · Agent Harness for Windows 365</title></head>
        <body><main><h1>Sign-in didn't finish</h1>
        <p>Microsoft sign-in did not complete. If this keeps happening, ask your Studio administrator to check the
        sign-in app's credentials and redirect address.</p><p><a href="/ui/login">Try again</a></p></main></body></html>
        """;

    internal static bool RequiresSignIn(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
        !request.Path.StartsWithSegments("/ui") &&
        !request.Path.StartsWithSegments("/api") &&
        !request.Path.StartsWithSegments("/signin-oidc") &&
        !request.Path.StartsWithSegments("/signout-callback-oidc") &&
        !request.Path.StartsWithSegments("/.well-known") &&
        !request.Path.Equals(SignedOutPath, StringComparison.OrdinalIgnoreCase);

    internal static void Use(WebApplication app)
    {
        // Without presenter sign-in configured there is nothing to sign in to; /ui/login already reports 503.
        if (!app.Configuration.GetSection("Screenshare:AzureAd").Exists()) return;
        app.Use(async (ctx, next) =>
        {
            if (RequiresSignIn(ctx.Request) &&
                !(await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Succeeded)
            {
                ctx.Response.Headers.CacheControl = "no-store";
                // Always return to the workspace root: never echo a request path into the sign-in round trip.
                await ctx.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = "/" });
                return;
            }
            await next();
        });
        app.MapGet(SignedOutPath, (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Content(ctx.Request.Query["signin"] == "failed" ? SignInFailedHtml : SignedOutHtml, "text/html; charset=utf-8");
        });
    }
}
