using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class PresenterDirectoryTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Owner = "22222222-2222-2222-2222-222222222222";
    private const string Megan = "44444444-4444-4444-4444-444444444444";
    private const string Stranger = "55555555-5555-5555-5555-555555555555";

    [Fact]
    public void StoreKeepsObjectIdsOnlyAndSurvivesRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "studio-presenters-" + Guid.NewGuid());
        try
        {
            var store = new PresenterDirectoryStore(dir);
            Assert.Equal(400, Assert.Throws<BrowserPolicyException>(() => store.Add(Entry("megan@contoso.com"))).Status);
            store.Add(Entry(Megan));
            Assert.Equal(409, Assert.Throws<BrowserPolicyException>(() => store.Add(Entry(Megan.ToUpperInvariant()))).Status);
            Assert.True(new PresenterDirectoryStore(dir).Contains(Megan));
            store.Remove(Megan);
            Assert.False(new PresenterDirectoryStore(dir).Contains(Megan));
            Assert.Equal(404, Assert.Throws<BrowserPolicyException>(() => store.Remove(Megan)).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AddedPresentersAreAllowedButOnlyInstallOwnersOwn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "studio-presenters-" + Guid.NewGuid());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Screenshare:AzureAd:TenantId"] = Tenant, ["Frontend:AllowedPresenterOids:0"] = Owner }).Build();
            var store = new PresenterDirectoryStore(dir);
            Assert.False(PresenterAuthorization.IsAllowed(Principal(Megan), config, store));
            store.Add(Entry(Megan));
            Assert.True(PresenterAuthorization.IsAllowed(Principal(Megan), config, store));
            Assert.False(PresenterAuthorization.IsAllowed(Principal(Megan, tenant: Guid.NewGuid().ToString()), config, store));
            Assert.False(PresenterAuthorization.IsAllowed(Principal(Megan), config)); // no store: install list only
            Assert.True(PresenterAuthorization.IsOwner(Owner, config));
            Assert.False(PresenterAuthorization.IsOwner(Megan, config));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task OwnersManagePresentersThroughTheServerVerifiedDirectory()
    {
        var directory = new FakeDirectory();
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(services: s => s.AddSingleton<IPresenterDirectory>(directory));
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/presenters")).StatusCode);
        await f.Login();

        var list = await f.Http.GetFromJsonAsync<JsonElement>("/ui/presenters");
        Assert.True(list.GetProperty("canManage").GetBoolean());
        var owner = list.GetProperty("presenters").EnumerateArray().Single();
        Assert.Equal("Adam Nichols", owner.GetProperty("displayName").GetString());
        Assert.True(owner.GetProperty("owner").GetBoolean()); Assert.True(owner.GetProperty("me").GetBoolean());

        var search = await f.Http.GetFromJsonAsync<JsonElement>("/ui/presenters/search?q=me");
        Assert.Contains(search.GetProperty("people").EnumerateArray(), p => p.GetProperty("oid").GetString() == Megan && !p.GetProperty("alreadyPresenter").GetBoolean());

        // The browser sends only an object ID; the name comes from the directory, not the request.
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Http.PostAsJsonAsync("/ui/presenters", new { oid = Megan, displayName = "Spoofed" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Http.PostAsJsonAsync("/ui/presenters", new { oid = Stranger })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Http.PostAsJsonAsync("/ui/presenters", new { oid = Owner })).StatusCode);
        var added = await f.Http.PostAsJsonAsync("/ui/presenters", new { oid = Megan });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        Assert.Equal("Megan Bowen", (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("displayName").GetString());

        // Megan can now use Studio, but cannot manage presenters.
        using var megan = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = f.Http.BaseAddress };
        await megan.GetAsync("/test/login?oid=" + Megan);
        var meganMe = await megan.GetAsync("/ui/me");
        Assert.Equal(HttpStatusCode.OK, meganMe.StatusCode);
        var csrf = (await meganMe.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString();
        megan.DefaultRequestHeaders.Add("X-CSRF-Token", csrf); megan.DefaultRequestHeaders.Add("Origin", f.Http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Assert.False((await megan.GetFromJsonAsync<JsonElement>("/ui/presenters")).GetProperty("canManage").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await megan.GetAsync("/ui/presenters/search?q=a")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await megan.PostAsJsonAsync("/ui/presenters", new { oid = Stranger })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await megan.DeleteAsync("/ui/presenters/" + Megan)).StatusCode);

        // Install owners cannot be removed in Studio; removing Megan locks her out immediately.
        Assert.Equal(HttpStatusCode.Conflict, (await f.Http.DeleteAsync("/ui/presenters/" + Owner)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.DeleteAsync("/ui/presenters/" + Megan)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await megan.GetAsync("/ui/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await megan.GetAsync("/ui/profile")).StatusCode);

        // Writes still need CSRF.
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Http.PostAsJsonAsync("/ui/presenters", new { oid = Megan })).StatusCode);
    }

    [Fact]
    public async Task MissingDirectoryPermissionIsReportedNotHidden()
    {
        var directory = new FakeDirectory { Fail = new BrowserPolicyException(503, "directory_permission_missing") };
        await using var f = await BrowserChatEndpointsTests.Fixture.Start(services: s => s.AddSingleton<IPresenterDirectory>(directory));
        await f.Login();
        var search = await f.Http.GetAsync("/ui/presenters/search?q=me");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, search.StatusCode);
        Assert.Equal("directory_permission_missing", (await search.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        // The list still works, with owners shown by object ID.
        var list = await f.Http.GetFromJsonAsync<JsonElement>("/ui/presenters");
        Assert.Equal(Owner, list.GetProperty("presenters")[0].GetProperty("oid").GetString());
    }

    private static PresenterEntry Entry(string oid) => new(oid, "Megan Bowen", "megan@contoso.com", DateTimeOffset.UtcNow, Owner);
    private static ClaimsPrincipal Principal(string oid, string tenant = Tenant) =>
        new(new ClaimsIdentity([new Claim("tid", tenant), new Claim("oid", oid)], "Cookies"));

    private sealed class FakeDirectory : IPresenterDirectory
    {
        internal Exception? Fail;
        private static readonly DirectoryPerson[] People = [new(Owner, "Adam Nichols", "adam@contoso.com"), new(Megan, "Megan Bowen", "megan@contoso.com")];
        public Task<DirectoryPerson[]> SearchAsync(string query, CancellationToken ct) =>
            Fail is not null ? Task.FromException<DirectoryPerson[]>(Fail) : Task.FromResult(People.Where(p => p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Email.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray());
        public Task<DirectoryPerson?> GetAsync(string oid, CancellationToken ct) =>
            Fail is not null ? Task.FromException<DirectoryPerson?>(Fail) : Task.FromResult(People.FirstOrDefault(p => p.Oid == oid));
    }
}

public sealed class StudioConnectionsTests
{
    [Fact]
    public async Task ConnectionsDescribeTheInstallAndCheckNeedsCsrf()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/connections")).StatusCode);
        await f.Login();
        var info = await f.Http.GetFromJsonAsync<JsonElement>("/ui/connections");
        Assert.Equal("Research Desk Agent", info.GetProperty("install").GetProperty("agent").GetString());
        Assert.True(info.GetProperty("install").GetProperty("poolConfigured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, info.GetProperty("lastCheck").ValueKind);
        // No agent identity in the fixture: the check reports unavailable instead of throwing.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Http.PostAsync("/ui/connections/check", null)).StatusCode);
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Http.PostAsync("/ui/connections/check", null)).StatusCode);
    }
}
