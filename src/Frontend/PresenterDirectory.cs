using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace AgentHarness.Frontend;

/// <summary>A presenter added in Studio by an owner. Owners are the installer's Frontend:AllowedPresenterOids.</summary>
internal sealed record PresenterEntry(string Oid, string DisplayName, string Email, DateTimeOffset AddedAt, string AddedBy);
internal sealed record DirectoryPerson(string Oid, string DisplayName, string Email);

/// <summary>Owner-managed presenter list on the durable data volume. Object IDs only authorize; names are display text
/// read from Microsoft Graph by the server (never taken from the browser).</summary>
internal sealed class PresenterDirectoryStore
{
    internal const int MaxEntries = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly string file;
    private PresenterEntry[] entries;

    internal PresenterDirectoryStore(string directory)
    {
        Directory.CreateDirectory(directory);
        file = Path.Combine(directory, "presenters.json");
        entries = File.Exists(file)
            ? (JsonSerializer.Deserialize<PresenterEntry[]>(File.ReadAllBytes(file), Json) ?? []).Where(e => PresenterAuthorization.IsGuid(e.Oid)).ToArray()
            : [];
    }

    internal PresenterEntry[] List() { lock (gate) return entries; }

    internal bool Contains(string oid)
    {
        var current = entries; // Atomic reference read; writes replace the array.
        return current.Any(e => string.Equals(e.Oid, oid, StringComparison.OrdinalIgnoreCase));
    }

    internal PresenterEntry Add(PresenterEntry entry)
    {
        if (!PresenterAuthorization.IsGuid(entry.Oid)) throw new BrowserPolicyException(400, "invalid_presenter");
        lock (gate)
        {
            if (Contains(entry.Oid)) throw new BrowserPolicyException(409, "presenter_exists");
            if (entries.Length >= MaxEntries) throw new BrowserPolicyException(409, "presenter_limit");
            Write([.. entries, entry]);
            return entry;
        }
    }

    internal void Remove(string oid)
    {
        lock (gate)
        {
            if (!Contains(oid)) throw new BrowserPolicyException(404, "presenter_not_found");
            Write(entries.Where(e => !string.Equals(e.Oid, oid, StringComparison.OrdinalIgnoreCase)).ToArray());
        }
    }

    private void Write(PresenterEntry[] value)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, value, Json); stream.Flush(true); }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, true);
            entries = value;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

/// <summary>People search for the Presenters page. Uses the web sign-in app's own identity with the Graph
/// application permission User.ReadBasic.All (granted by the installer). Never the presenter's token.</summary>
internal interface IPresenterDirectory
{
    Task<DirectoryPerson[]> SearchAsync(string query, CancellationToken ct);
    Task<DirectoryPerson?> GetAsync(string oid, CancellationToken ct);
}

internal sealed class GraphPresenterDirectory(IConfiguration config, IHttpClientFactory clients) : IPresenterDirectory
{
    private readonly Lazy<TokenCredential?> credential = new(() => Create(config.GetSection("Screenshare:AzureAd")));
    private static readonly string[] Scope = ["https://graph.microsoft.com/.default"];

    internal static TokenCredential? Create(IConfiguration viewer)
    {
        var tenant = viewer["TenantId"]; var client = viewer["ClientId"];
        if (!PresenterAuthorization.IsGuid(tenant) || !PresenterAuthorization.IsGuid(client)) return null;
        if (!string.IsNullOrWhiteSpace(viewer["ClientSecret"])) return new ClientSecretCredential(tenant, client, viewer["ClientSecret"]);
        if (WebSignInAssertion.UsesManagedIdentity(viewer, out var mi))
        {
            var identity = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(mi));
            return new ClientAssertionCredential(tenant, client, async ct =>
                (await identity.GetTokenAsync(new TokenRequestContext(["api://AzureADTokenExchange/.default"]), ct)).Token);
        }
        if (viewer["ClientCredentials:0:SourceType"] == "Path" && viewer["ClientCredentials:0:CertificateDiskPath"] is { } path && Path.IsPathFullyQualified(path))
            return new ClientCertificateCredential(tenant, client, path);
        return null;
    }

    public async Task<DirectoryPerson[]> SearchAsync(string query, CancellationToken ct)
    {
        var q = query.Replace("\"", "").Trim();
        if (q.Length is < 1 or > 64) return [];
        var path = "users?$select=id,displayName,mail,userPrincipalName&$top=10&$count=true&$search=" +
                   Uri.EscapeDataString($"\"displayName:{q}\" OR \"mail:{q}\" OR \"userPrincipalName:{q}\"");
        using var json = await SendAsync(path, ct, eventual: true);
        if (json is null) return [];
        return json.RootElement.GetProperty("value").EnumerateArray().Select(Person).OfType<DirectoryPerson>().ToArray();
    }

    public async Task<DirectoryPerson?> GetAsync(string oid, CancellationToken ct)
    {
        if (!PresenterAuthorization.IsGuid(oid)) return null;
        using var json = await SendAsync($"users/{oid}?$select=id,displayName,mail,userPrincipalName", ct, eventual: false);
        return json is null ? null : Person(json.RootElement);
    }

    private static DirectoryPerson? Person(JsonElement u)
    {
        var id = u.TryGetProperty("id", out var i) ? i.GetString() : null;
        if (!PresenterAuthorization.IsGuid(id)) return null;
        string? S(string n) => u.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new(id!, Clip(S("displayName") ?? "Unnamed user", 120), Clip(S("mail") ?? S("userPrincipalName") ?? "", 254));
    }
    private static string Clip(string v, int n) => v.Length <= n ? v : v[..n];

    private async Task<JsonDocument?> SendAsync(string path, CancellationToken ct, bool eventual)
    {
        var cred = credential.Value ?? throw new BrowserPolicyException(503, "directory_unavailable");
        string token;
        try { token = (await cred.GetTokenAsync(new TokenRequestContext(Scope), ct)).Token; }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new BrowserPolicyException(503, "directory_unavailable"); }
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (eventual) request.Headers.Add("ConsistencyLevel", "eventual");
        using var response = await clients.CreateClient("PresenterDirectory").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        // 403 here means the installer has not granted User.ReadBasic.All to the sign-in app yet.
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) throw new BrowserPolicyException(503, "directory_permission_missing");
        if (!response.IsSuccessStatusCode) throw new BrowserPolicyException(503, "directory_unavailable");
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}

internal static class PresenterDirectory
{
    internal static void Add(IServiceCollection services, IConfiguration config)
    {
        var root = config["Frontend:ChatStatePath"];
        if (root is not null) services.AddSingleton(new PresenterDirectoryStore(Path.Combine(root, "access")));
        services.AddSingleton<IPresenterDirectory, GraphPresenterDirectory>();
        services.AddHttpClient("PresenterDirectory", c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }

    internal static string? Oid(ClaimsPrincipal user) =>
        user.FindFirst("oid")?.Value ?? user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;

    internal static void Map(WebApplication app)
    {
        if (!BrowserChat.Enabled(app.Configuration)) return;
        var config = app.Configuration;
        var group = app.MapGroup("/ui/presenters");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var ctx = invocation.HttpContext;
            try
            {
                var oid = await BrowserChat.Authorize(ctx, config, ctx.Request.Method != "GET");
                ctx.Items["presenterOid"] = oid;
                // Writes and people search are owner-only. Reading the list is open to every presenter.
                var ownerOnly = ctx.Request.Method != "GET" || ctx.Request.Path.Value?.EndsWith("/search", StringComparison.Ordinal) == true;
                if (ownerOnly && !PresenterAuthorization.IsOwner(oid, config)) throw new BrowserPolicyException(403, "owner_required");
                return await next(invocation);
            }
            catch (BrowserPolicyException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
            catch (JsonException) { return Results.Json(new { error = "invalid_presenter" }, statusCode: 400); }
            catch (BadHttpRequestException) { return Results.Json(new { error = "invalid_presenter" }, statusCode: 400); }
            catch (OperationCanceledException) { return Results.Json(new { error = "directory_unavailable" }, statusCode: 503); }
            catch (Exception) { return Results.Json(new { error = "presenters_unavailable" }, statusCode: 503); }
        });

        group.MapGet("", async (HttpContext ctx, PresenterDirectoryStore store, IPresenterDirectory directory) =>
        {
            var me = (string)ctx.Items["presenterOid"]!;
            var owners = PresenterAuthorization.Owners(config);
            // Owner names are display-only; a directory outage still lists them by object ID.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var ownerRows = await Task.WhenAll(owners.Select(async o =>
            {
                DirectoryPerson? p = null;
                try { p = await directory.GetAsync(o, timeout.Token); } catch { }
                return new { oid = o, displayName = p?.DisplayName, email = p?.Email, owner = true, addedAt = (DateTimeOffset?)null, me = string.Equals(o, me, StringComparison.OrdinalIgnoreCase) };
            }));
            var added = store.List().Where(e => !owners.Contains(e.Oid, StringComparer.OrdinalIgnoreCase))
                .Select(e => new { oid = e.Oid, displayName = (string?)e.DisplayName, email = (string?)e.Email, owner = false, addedAt = (DateTimeOffset?)e.AddedAt, me = string.Equals(e.Oid, me, StringComparison.OrdinalIgnoreCase) });
            return Results.Json(new { canManage = PresenterAuthorization.IsOwner(me, config), presenters = ownerRows.Concat(added).ToArray() });
        });

        group.MapGet("/search", async (HttpContext ctx, string? q, PresenterDirectoryStore store, IPresenterDirectory directory) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var people = await directory.SearchAsync(q ?? "", timeout.Token);
            var owners = PresenterAuthorization.Owners(config);
            return Results.Json(new
            {
                people = people.Select(p => new { oid = p.Oid, displayName = p.DisplayName, email = p.Email,
                    alreadyPresenter = owners.Contains(p.Oid, StringComparer.OrdinalIgnoreCase) || store.Contains(p.Oid) })
            });
        });

        group.MapPost("", async (HttpContext ctx, PresenterDirectoryStore store, IPresenterDirectory directory) =>
        {
            if (ctx.Request.ContentType?.Split(';')[0].Trim() != "application/json") throw new BrowserPolicyException(415, "json_required");
            using var body = await JsonDocument.ParseAsync(new BrowserChat.LimitedReadStream(ctx.Request.Body, 1024), cancellationToken: ctx.RequestAborted);
            if (body.RootElement.ValueKind != JsonValueKind.Object || body.RootElement.EnumerateObject().Count() != 1 ||
                !body.RootElement.TryGetProperty("oid", out var o) || o.ValueKind != JsonValueKind.String || !PresenterAuthorization.IsGuid(o.GetString()))
                throw new BrowserPolicyException(400, "invalid_presenter");
            var oid = o.GetString()!;
            if (PresenterAuthorization.IsOwner(oid, config)) throw new BrowserPolicyException(409, "presenter_exists");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // The server, not the browser, proves the account exists in this tenant and supplies its name.
            var person = await directory.GetAsync(oid, timeout.Token) ?? throw new BrowserPolicyException(404, "person_not_found");
            var saved = store.Add(new PresenterEntry(person.Oid, person.DisplayName, person.Email, DateTimeOffset.UtcNow, (string)ctx.Items["presenterOid"]!));
            return Results.Json(new { oid = saved.Oid, displayName = saved.DisplayName, email = saved.Email, owner = false, addedAt = saved.AddedAt, me = false }, statusCode: 201);
        });

        group.MapDelete("/{oid}", (HttpContext ctx, string oid, PresenterDirectoryStore store) =>
        {
            if (!PresenterAuthorization.IsGuid(oid)) throw new BrowserPolicyException(400, "invalid_presenter");
            if (PresenterAuthorization.IsOwner(oid, config)) throw new BrowserPolicyException(409, "owner_set_at_install");
            store.Remove(oid);
            return Results.NoContent();
        });
    }
}
