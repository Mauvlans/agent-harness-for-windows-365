using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using AgentHarness.Frontend;
using Xunit;
using Xunit.Abstractions;
namespace AgentHarness.Tests;
public sealed class PerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public void ExistingConversationLookupNeverRewritesTheDurableTranscript()
    {
        var path=Path.Combine(Path.GetTempPath(),"studio-lookup-"+Guid.NewGuid());
        try
        {
            using var store=new BrowserTurnStore(path);var id=store.Conversation("alice");var file=Path.Combine(path,"turns.json");
            var marker=new DateTime(2000,1,1,0,0,0,DateTimeKind.Utc);File.SetLastWriteTimeUtc(file,marker);
            for(var i=0;i<100;i++)Assert.Equal(id,store.Conversation("alice"));
            Assert.Equal(marker,File.GetLastWriteTimeUtc(file));
            Assert.NotEqual(id,store.Conversation("bob"));
            Assert.Equal(404,Assert.Throws<BrowserPolicyException>(()=>store.ReadActivity("bob",id)).Status);
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public async Task FixtureEndpointTimingsAndHeaders()
    {
        await using var f = await BrowserChatEndpointsTests.Fixture.Start();
        var me = await f.Login(); var id = me.GetProperty("conversationId").GetString();
        foreach(var route in new[]{"/ui/me",$"/ui/conversations/{id}","/ui/activity","/ui/recordings","/ui/profile","/ui/profile/account","/ui/profile/photo"})
        {
            var times = new List<double>();
            for(var i=0;i<10;i++) { var clock=Stopwatch.StartNew(); using var response=await f.Http.GetAsync(route); await response.Content.ReadAsByteArrayAsync(); times.Add(clock.Elapsed.TotalMilliseconds); Assert.True(response.IsSuccessStatusCode); }
            times.Sort(); output.WriteLine($"TIMING {route.Replace(id!, "{id}")} median_ms={times[5]:F2} max_ms={times[^1]:F2}");
        }
        using var timed=await f.Http.GetAsync($"/ui/conversations/{id}");
        Assert.True(timed.Headers.Contains("Server-Timing"));
        Assert.Contains("app;dur=", timed.Headers.GetValues("Server-Timing").Single());
        Assert.Equal("no-store",timed.Headers.CacheControl?.ToString());
    }
    [Fact]
    public async Task SseHeartbeatCarriesSessionSnapshotEvenWhenChatSequenceHasNotChanged()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();var me=await f.Login();var id=me.GetProperty("conversationId").GetString();
        var initial=await f.Http.GetFromJsonAsync<JsonElement>($"/ui/conversations/{id}");
        using var response=await f.Http.GetAsync($"/ui/conversations/{id}/events?after={initial.GetProperty("sequence")}",HttpCompletionOption.ResponseHeadersRead);
        using var reader=new StreamReader(await response.Content.ReadAsStreamAsync());using var deadline=new CancellationTokenSource(3000);
        var wire="";while(!wire.Contains("event: session"))wire+=await reader.ReadLineAsync(deadline.Token);
        Assert.DoesNotContain("event: state",wire);
        var payload=await reader.ReadLineAsync(deadline.Token);Assert.StartsWith("data: ",payload);
        var value=JsonSerializer.Deserialize<JsonElement>(payload![6..]);Assert.Equal(id,value.GetProperty("id").GetString());Assert.Equal(initial.GetProperty("sequence").GetInt64(),value.GetProperty("sequence").GetInt64());
    }

    [Fact]
    public async Task JsonSupportsGzipAndBrotliWithoutCompressingSse()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();await f.Login();
        foreach(var encoding in new[]{"gzip","br"})
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,"/ui/profile");request.Headers.AcceptEncoding.ParseAdd(encoding);
            using var response=await f.Http.SendAsync(request);Assert.Contains(encoding,response.Content.Headers.ContentEncoding);
            using var bytes=new MemoryStream(await response.Content.ReadAsByteArrayAsync());
            using Stream decompressed=encoding=="gzip" ? new System.IO.Compression.GZipStream(bytes,System.IO.Compression.CompressionMode.Decompress) : new System.IO.Compression.BrotliStream(bytes,System.IO.Compression.CompressionMode.Decompress);
            var profile=await JsonSerializer.DeserializeAsync<JsonElement>(decompressed);Assert.Equal("system",profile.GetProperty("theme").GetString());
            Assert.Contains("Accept-Encoding",response.Headers.Vary);
        }
    }

    [Fact]
    public async Task StaticAssetsAreVersionedCompressedAndHtmlAlwaysRevalidates()
    {
        var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../src/wwwroot"));
        var b=Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions { WebRootPath=root });
        b.WebHost.UseUrls("http://127.0.0.1:0");StudioPerformance.Add(b.Services);
        await using var app=b.Build();Microsoft.AspNetCore.Builder.ResponseCompressionBuilderExtensions.UseResponseCompression(app);
        Microsoft.AspNetCore.Builder.StaticFileExtensions.UseStaticFiles(app,new Microsoft.AspNetCore.Builder.StaticFileOptions { OnPrepareResponse=StudioPerformance.StaticCache });
        await app.StartAsync();
        var server=Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>(app.Services);
        var address=server.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
        using var http=new HttpClient{BaseAddress=new Uri(address)};
        var html=await http.GetStringAsync("/index.html");Assert.Contains("/studio.js?v=",html);Assert.Contains("/studio.css?v=",html);
        foreach(var route in new[]{"/index.html","/studio.js","/studio.js?v=obsolete"})
        {using var response=await http.GetAsync(route);Assert.Equal("no-cache",response.Headers.CacheControl?.ToString());}
        using var request=new HttpRequestMessage(HttpMethod.Get,"/studio.js?v="+StudioPerformance.AssetVersion);request.Headers.AcceptEncoding.ParseAdd("br");
        using var asset=await http.SendAsync(request);Assert.Contains("br",asset.Content.Headers.ContentEncoding);Assert.Contains("immutable",asset.Headers.CacheControl!.ToString());
        Assert.NotNull(asset.Headers.ETag);
    }

    [Fact]
    public async Task PhotoHttpCacheIsPrivateAndConditionalWithoutWeakeningOwnerGate()
    {
        await using var f=await BrowserChatEndpointsTests.Fixture.Start();await f.Login();
        using var response=await f.Http.GetAsync("/ui/profile/photo");
        Assert.Equal(HttpStatusCode.NoContent,response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromSeconds(120),response.Headers.CacheControl?.MaxAge);
        Assert.NotNull(response.Headers.ETag);
        f.Http.DefaultRequestHeaders.IfNoneMatch.Add(response.Headers.ETag!);
        using var conditional=await f.Http.GetAsync("/ui/profile/photo");Assert.Equal(HttpStatusCode.NotModified,conditional.StatusCode);
        await using var anonymous=await BrowserChatEndpointsTests.Fixture.Start();
        anonymous.Http.DefaultRequestHeaders.IfNoneMatch.Add(response.Headers.ETag!);
        Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.Http.GetAsync("/ui/profile/photo")).StatusCode);
    }
}
