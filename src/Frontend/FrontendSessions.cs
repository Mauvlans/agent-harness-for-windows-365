using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace AgentHarness.Frontend;

internal static class FrontendSessions
{
    internal static void Add(IServiceCollection services) => services.AddAntiforgery(o =>
    {
        o.HeaderName = "X-CSRF-Token"; o.Cookie.Name = "__StudioCsrf";
        o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
    });
    internal static string? Csrf(HttpContext ctx) => ctx.RequestServices.GetService<IAntiforgery>()?.GetAndStoreTokens(ctx).RequestToken;
    internal static string AccountName(System.Security.Claims.ClaimsPrincipal principal)
    {
        var name = principal.FindFirst("preferred_username")?.Value
            ?? principal.FindFirst(System.Security.Claims.ClaimTypes.Upn)?.Value
            ?? principal.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? "Signed-in account" : name[..Math.Min(128, name.Length)];
    }
    internal static void Map(WebApplication app)
    {
        foreach (var path in new[] { "/ui/logout", "/ui/switch-account" })
            app.MapPost(path, async (HttpContext ctx, IConfiguration config) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                var auth = await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                if (!auth.Succeeded || auth.Principal is null) return Results.Unauthorized();
                // Any legitimately authenticated account may leave/switch, including a denied presenter.
                // This grants no conversation/viewer access and does not end a Cloud PC session.
                ctx.User = auth.Principal;
                var origin = ctx.Request.Headers.Origin;
                var site = ctx.Request.Headers["Sec-Fetch-Site"];
                if (origin.Count != 1 || !string.Equals(origin[0], $"{ctx.Request.Scheme}://{ctx.Request.Host}", StringComparison.Ordinal) ||
                    (site.Count > 0 && site != "same-origin" && site != "none")) return Results.StatusCode(403);
                try { await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx); }
                catch (AntiforgeryValidationException) { return Results.StatusCode(403); }
                await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                ctx.Response.Cookies.Delete("__StudioCsrf", new CookieOptions { Path = "/", HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Strict });
                if (ctx.Request.Path == "/ui/switch-account")
                {
                    var props = new AuthenticationProperties { RedirectUri = "/" }; props.Items["prompt"] = "select_account";
                    return Results.Challenge(props, [OpenIdConnectDefaults.AuthenticationScheme]);
                }
                // OIDC uses /signout-callback-oidc as post_logout_redirect_uri. Enable only after
                // that exact callback is verified registered; never create a tenant redirect here.
                if (config.GetValue("Frontend:EntraLogoutEnabled", false))
                    return Results.SignOut(new AuthenticationProperties { RedirectUri = PageSignInGate.SignedOutPath }, [OpenIdConnectDefaults.AuthenticationScheme]);
                // Not "/": the sign-in gate would immediately sign the browser back in.
                return Results.Redirect(PageSignInGate.SignedOutPath);
            });
    }
}
