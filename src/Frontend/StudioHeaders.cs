namespace AgentHarness.Frontend;
internal static class StudioHeaders
{
    internal const string Csp = "default-src 'none'; script-src 'self'; frame-src https://packages.global.cloudinferenceplatform.azure.com; style-src 'self'; connect-src 'self'; img-src 'self' data: blob:; media-src blob:; font-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; object-src 'none'";
    internal static void Use(WebApplication app) => app.Use(async (ctx, next) =>
    {
        ctx.Response.OnStarting(() => {
            // Legacy viewer controller has its own nonce policy; never overwrite it.
            if (!ctx.Response.Headers.ContainsKey("Content-Security-Policy")) ctx.Response.Headers["Content-Security-Policy"] = Csp;
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "same-origin";
            if (ctx.Request.IsHttps) ctx.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
            return Task.CompletedTask;
        });
        await next(ctx);
    });
}
