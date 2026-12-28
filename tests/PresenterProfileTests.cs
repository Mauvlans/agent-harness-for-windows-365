using System.Net.Http.Json;
using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;
public sealed class PresenterProfileTests
{
    [Fact]
    public async Task ProfileRoutesRequirePresenterAndCsrfAndRejectLostUpdates()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/ui/profile")).StatusCode);
        await f.Login();
        var initial = await f.Http.GetFromJsonAsync<PresenterProfile>("/ui/profile");
        Assert.NotNull(initial); Assert.Equal(4, initial.Prompts.Length);
        var changed = initial with { Theme = "dark", Prompts = initial.Prompts.Reverse().ToArray() };
        f.Http.DefaultRequestHeaders.Remove("X-CSRF-Token");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await f.Http.PutAsJsonAsync("/ui/profile", changed)).StatusCode);
        var me = await f.Http.GetFromJsonAsync<System.Text.Json.JsonElement>("/ui/me");
        f.Http.DefaultRequestHeaders.Add("X-CSRF-Token", me.GetProperty("csrfToken").GetString());
        Assert.Equal(System.Net.HttpStatusCode.OK, (await f.Http.PutAsJsonAsync("/ui/profile", changed)).StatusCode);
        var saved = await f.Http.GetFromJsonAsync<PresenterProfile>("/ui/profile");
        Assert.Equal("dark", saved!.Theme); Assert.Equal(initial.Prompts.Last().Id, saved.Prompts.First().Id);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await f.Http.PutAsJsonAsync("/ui/profile", changed)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await f.Http.GetAsync("/ui/profile/photo")).StatusCode);
        await using var denied = await BrowserChatEndpointsTests.Fixture.Start(presenterOid: "44444444-4444-4444-4444-444444444444");
        await denied.Http.GetAsync("/test/login");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await denied.Http.GetAsync("/ui/profile")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await denied.Http.GetAsync("/ui/profile/account")).StatusCode);
    }

    [Fact]
    public void BrokenPreferencesCannotDisableTheDefaultSafetyIdleTimer()
    {
        var path=Path.Combine(Path.GetTempPath(), "studio-profile-" + Guid.NewGuid());
        try
        {
            var store=new PresenterProfileStore(path);store.Read("alice");
            File.WriteAllText(Directory.GetFiles(path,"*.json").Single(), "not json");
            Assert.Equal(15, PresenterProfiles.IdleMinutes(store,"alice"));
            Assert.Throws<System.Text.Json.JsonException>(()=>store.Read("alice"));
        }
        finally { Directory.Delete(path,true); }
    }
    [Fact]
    public void PhotoGateAcceptsOnlyUnexpiredDelegatedGraphUserRead()
    {
        string Token(object payload) => "fixture." + Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+','-').Replace('/','_') + ".fixture";
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        Assert.False(PresenterPhotoCache.HasUserRead(null));
        Assert.False(PresenterPhotoCache.HasUserRead("invalid"));
        Assert.False(PresenterPhotoCache.HasUserRead(Token(new { aud = "https://graph.microsoft.com", roles = new[] { "User.Read.All" }, exp })));
        Assert.False(PresenterPhotoCache.HasUserRead(Token(new { aud = "another-resource", scp = "User.Read", exp })));
        Assert.False(PresenterPhotoCache.HasUserRead(Token(new { aud = "https://graph.microsoft.com", scp = "openid profile", exp })));
        Assert.False(PresenterPhotoCache.HasUserRead(Token(new { aud = "https://graph.microsoft.com", scp = "User.Read", exp = 1 })));
        Assert.True(PresenterPhotoCache.HasUserRead(Token(new { aud = "https://graph.microsoft.com", scp = "openid User.Read", exp })));
    }
    [Fact]
    public async Task ConcurrentPhotoLoadsForOneOwnerMakeOneGraphReadAndOwnersStayIsolated()
    {
        var cache = new PresenterPhotoCache(); var handler = new DelayedPhoto(); using var http = new HttpClient(handler);
        var payload = new { aud="https://graph.microsoft.com", scp="User.Read", exp=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() };
        var token="fixture."+Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+','-').Replace('/','_')+".fixture";
        var reads=Enumerable.Range(0,10).Select(_=>cache.ReadAsync("alice",token,http,CancellationToken.None)).ToArray();
        var results=await Task.WhenAll(reads);Assert.Equal(1,handler.Calls);
        results[0]![0]=99;Assert.Equal(1,(await cache.ReadAsync("alice",token,http,CancellationToken.None))![0]);
        await cache.ReadAsync("bob",token,http,CancellationToken.None);Assert.Equal(2,handler.Calls);
    }
    private sealed class DelayedPhoto : HttpMessageHandler
    {
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);await Task.Delay(100,ct);
            var response=new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent([1,2,3])};
            response.Content.Headers.ContentType=new("image/jpeg");return response;
        }
    }

    [Fact]
    public void ProfilesRoundTripAndEmptyPromptsStayEmptyForOnlyTheirOwner()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-profile-" + Guid.NewGuid());
        try
        {
            var store = new PresenterProfileStore(path);
            var initial = store.Read("alice");
            Assert.Equal(4, initial.Prompts.Length);
            var saved = store.Save("alice", initial with { Theme = "dark", AutoStart = false, IdleMinutes = 7, Prompts = [] });
            var loaded = new PresenterProfileStore(path).Read("alice");
            Assert.Equal("dark", loaded.Theme);
            Assert.False(loaded.AutoStart);
            Assert.Equal(7, loaded.IdleMinutes);
            Assert.Empty(loaded.Prompts);
            Assert.Equal(saved.Version, loaded.Version);
            Assert.Equal(4, store.Read("bob").Prompts.Length);
            Assert.Throws<BrowserPolicyException>(() => store.Save("bob", initial with { IdleMinutes = 0 }));
        }
        finally { Directory.Delete(path, true); }
    }
}
