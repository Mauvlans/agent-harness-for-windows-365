using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
namespace AgentHarness.Frontend;

internal sealed record SavedPrompt(string Id, string Title, string Text);
internal sealed record PresenterProfile(string Theme, bool AutoStart, int IdleMinutes, SavedPrompt[] Prompts, long Version = 0);
/// <summary>Single-process owner-bound JSON profiles under the existing durable data volume.</summary>
internal sealed class PresenterProfileStore(string directory)
{
    private readonly object gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string FileFor(string owner) => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner))) + ".json");
    private static PresenterProfile Seed() => new("system", true, 15,
    [
        new("learn-w365", "Learn W365 for Agents", "Summarize Windows 365 for Agents using Microsoft Learn. Explain how Cloud PCs give agents a secure desktop. Do not change tenant settings."),
        new("screenshot", "Describe desktop", "Take a screenshot and describe what is on the desktop. Do not enter credentials."),
        new("windows-update", "Windows Update", "Check Windows Update status on this Cloud PC. Report what you find without installing updates or changing settings."),
        new("intune", "Open Intune", "Open https://intune.microsoft.com and stop at the sign-in page. Do not enter credentials or change tenant settings.")
    ]);
    internal PresenterProfile Read(string owner)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            var file = FileFor(owner);
            if (!File.Exists(file)) { var seed = Seed(); Write(file, seed); return seed; }
            var value = JsonSerializer.Deserialize<PresenterProfile>(File.ReadAllBytes(file), Json) ?? throw new IOException("profile_unavailable");
            Validate(value); return value;
        }
    }
    internal PresenterProfile Save(string owner, PresenterProfile value)
    {
        lock (gate)
        {
            Validate(value);
            var old = Read(owner);
            if (old.Version != value.Version) throw new BrowserPolicyException(409, "profile_changed");
            var saved = value with { Version = checked(old.Version + 1) };
            Write(FileFor(owner), saved); return saved;
        }
    }
    private static void Validate(PresenterProfile p)
    {
        if (p.Theme is not ("system" or "light" or "dark") || p.IdleMinutes is < 3 or > 120 || p.Version < 0 || p.Prompts is null || p.Prompts.Length > 30 ||
            p.Prompts.Any(x => x is null || string.IsNullOrWhiteSpace(x.Id) || x.Id.Length > 64 || !x.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || string.IsNullOrWhiteSpace(x.Title) || x.Title.Length > 80 || string.IsNullOrWhiteSpace(x.Text) || x.Text.Length > 8000) || p.Prompts.Select(x => x.Id).Distinct().Count() != p.Prompts.Length)
            throw new BrowserPolicyException(400, "invalid_profile");
    }
    private static void Write(string file, PresenterProfile value)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, value, Json); stream.Flush(true); }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
internal static class PresenterProfiles
{
    // Preference faults must never hide an existing session or disable its safety timer.
    internal static int IdleMinutes(PresenterProfileStore? store, string owner)
    {
        try { return store?.Read(owner).IdleMinutes ?? 15; }
        catch { return 15; }
    }
    internal static void Add(IServiceCollection services, IConfiguration config)
    {
        var root = config["Frontend:ChatStatePath"];
        if (root is not null) services.AddSingleton(new PresenterProfileStore(Path.Combine(root, "presenters")));
        services.AddSingleton<PresenterPhotoCache>();
        services.AddHttpClient("PresenterPhoto", c => c.Timeout = TimeSpan.FromSeconds(8))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }
    internal static void Map(WebApplication app)
    {
        if (!BrowserChat.Enabled(app.Configuration)) return;
        var group = app.MapGroup("/ui/profile");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            try
            {
                invocation.HttpContext.Items["profileOwner"] = await BrowserChat.Authorize(invocation.HttpContext, app.Configuration, invocation.HttpContext.Request.Method != "GET");
                return await next(invocation);
            }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            catch (JsonException) { return Results.Json(new { error = "invalid_profile" }, statusCode: 400); }
            catch (BadHttpRequestException) { return Results.Json(new { error = "invalid_profile" }, statusCode: 400); }
            catch (Exception) { return Results.Json(new { error = "profile_unavailable" }, statusCode: 503); }
        });
        group.MapGet("", (HttpContext ctx, PresenterProfileStore store) => Results.Json(store.Read((string)ctx.Items["profileOwner"]!)));
        group.MapPut("", async (HttpContext ctx, PresenterProfileStore store) =>
        {
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            var value = await JsonSerializer.DeserializeAsync<PresenterProfile>(new BrowserChat.LimitedReadStream(ctx.Request.Body, 300000), new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }, ctx.RequestAborted);
            if (value is null) throw new BrowserPolicyException(400, "invalid_profile");
            return Results.Json(store.Save((string)ctx.Items["profileOwner"]!, value));
        });
        group.MapGet("/account", (HttpContext ctx) => Results.Json(new
        {
            displayName = ctx.User.FindFirst("name")?.Value ?? ctx.User.Identity?.Name ?? "Presenter",
            upn = FrontendSessions.AccountName(ctx.User),
            organization = app.Configuration["Frontend:OrganizationName"] ?? "Microsoft Entra ID",
            photoUrl = "/ui/profile/photo"
        }));
        group.MapGet("/photo", async (HttpContext ctx, PresenterPhotoCache photos, IHttpClientFactory clients) =>
        {
            var auth = await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            var token = auth.Properties?.GetTokenValue("access_token");
            var owner = (string)ctx.Items["profileOwner"]!;
            var photo = await photos.ReadAsync(owner, token, clients.CreateClient("PresenterPhoto"), ctx.RequestAborted);
            // Authentication/allowlist/origin checks have already run, even on a 304.
            var etag = "\"" + Convert.ToHexString(SHA256.HashData(photo ?? [])) + "\"";
            ctx.Response.Headers.CacheControl = photo is null ? "private, max-age=120" : "private, max-age=1800";
            ctx.Response.Headers.ETag = etag;
            ctx.Response.Headers.Vary = "Cookie";
            if (ctx.Request.Headers.IfNoneMatch.Any(v => v?.Split(',').Any(t => t.Trim() == etag) == true))
                return Results.StatusCode(304);
            return photo is null ? Results.NoContent() : Results.Bytes(photo, "image/jpeg");
        });
    }
}
/// <summary>No token acquisition or consent. Only use the user's already-held delegated Graph User.Read token.</summary>
internal sealed class PresenterPhotoCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Until, byte[]? Bytes)> cache = new();
    internal static bool HasUserRead(string? token)
    {
        try
        {
            if (token is null) return false;
            var parts = token.Split('.'); if (parts.Length != 3) return false;
            var encoded = parts[1].Replace('-', '+').Replace('_', '/'); encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var root = json.RootElement;
            return root.TryGetProperty("aud", out var aud) && aud.GetString() is "00000003-0000-0000-c000-000000000000" or "https://graph.microsoft.com" &&
                root.TryGetProperty("scp", out var scope) && scope.GetString()!.Split(' ').Contains("User.Read") &&
                root.TryGetProperty("exp", out var exp) && exp.GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        catch { return false; }
    }
    // Fixed lock stripes bound memory; same-owner misses always coalesce. No token is retained.
    private readonly SemaphoreSlim[] flights = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal async Task<byte[]?> ReadAsync(string owner, string? token, HttpClient http, CancellationToken ct)
    {
        if (cache.TryGetValue(owner, out var hit) && hit.Until > DateTimeOffset.UtcNow) return hit.Bytes?.ToArray();
        var flight = flights[(uint)StringComparer.Ordinal.GetHashCode(owner) % (uint)flights.Length];
        await flight.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(owner, out hit) && hit.Until > DateTimeOffset.UtcNow) return hit.Bytes?.ToArray();
            // A disconnected image consumer must not cancel the shared refresh for other tabs.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            return await FetchAsync(owner, token, http, deadline.Token);
        }
        finally { flight.Release(); }
    }
    private async Task<byte[]?> FetchAsync(string owner, string? token, HttpClient http, CancellationToken ct)
    {
        byte[]? photo = null;
        if (HasUserRead(token))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me/photos/96x96/$value");
                request.Headers.Authorization = new("Bearer", token);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "image/jpeg")
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var bytes = new MemoryStream(); var buffer = new byte[8192]; int n;
                    while ((n = await stream.ReadAsync(buffer, ct)) > 0) { if (bytes.Length + n > 262144) throw new IOException(); bytes.Write(buffer, 0, n); }
                    photo = bytes.ToArray();
                }
            }
            catch { /* Missing photo/consent/upstream: initials, no credential-bearing exception text. */ }
        }
        if (cache.Count > 256) cache.Clear();
        cache[owner] = (DateTimeOffset.UtcNow.AddMinutes(photo is null ? 2 : 30), photo);
        return photo?.ToArray();
    }
}
