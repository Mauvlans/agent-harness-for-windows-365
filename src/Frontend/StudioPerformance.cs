using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using AgentHarness.Telemetry;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
namespace AgentHarness.Frontend;

/// <summary>Route-template-only diagnostics: never log paths, queries, identities, bodies or credentials.</summary>
internal static class StudioPerformance
{
    internal static void Add(IServiceCollection services)
    {
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;
            o.Providers.Add<BrotliCompressionProvider>(); o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[] { "application/json", "text/javascript", "application/javascript", "text/css" }).Distinct();
        });
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
    }
    internal static void UseTiming(WebApplication app) => app.Use(async (ctx, next) =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/ui")) { await next(ctx); return; }
        var start = Stopwatch.GetTimestamp();
        ctx.Response.OnStarting(() =>
        {
            ctx.Response.Headers["Server-Timing"] = "app;dur=" + Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });
        try { await next(ctx); }
        finally
        {
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "/ui/unmatched";
            app.Logger.LogInformation("Studio route duration method={Method} route={Route} status={Status} elapsed_ms={ElapsedMs} streaming={Streaming}",
                LogSafe.Method(ctx.Request.Method), route, ctx.Response.StatusCode, Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2),
                ctx.Response.ContentType == "text/event-stream");
        }
    });
    // HTML/unversioned imports always revalidate. Versioned public assets may be cached,
    // and must change their version token whenever their content or import graph changes.
    internal static void StaticCache(StaticFileResponseContext ctx)
    {
        var request = ctx.Context.Request;
        var ext = Path.GetExtension(ctx.File.Name);
        var versioned = request.Query["v"].Count == 1 && request.Query["v"] == AssetVersion && ext is ".js" or ".css";
        ctx.Context.Response.Headers.CacheControl = versioned ? "public, max-age=31536000, immutable" : "no-cache";
    }
    internal const string AssetVersion = "fluent-20261230-1";
}
