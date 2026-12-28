using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AgentHarness.Screenshare;
using Xunit;

namespace AgentHarness.Tests;

public sealed class LegacyViewerRoutesTests
{
    [Theory]
    [InlineData("/screenshare")]
    [InlineData("/screenshare?ticket=")]
    [InlineData("/screenshare?ticket=%20")]
    [InlineData("/screenshare/switch-account")]
    [InlineData("/screenshare/switch-account?ticket=")]
    [InlineData("/screenshare/switch-account?ticket=%20")]
    public async Task TicketlessLegacyEntryRedirectsBeforeAuthentication(string path)
    {
        await using var app = Build(false);
        await app.StartAsync();
        using var http = Client(app);
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
        Assert.DoesNotContain(response.Headers, h => h.Key == "Set-Cookie");
    }

    [Fact]
    public async Task TicketedViewerIsRetainedForFutureIntegration()
    {
        await using var app = Build(true);
        await app.StartAsync();
        using var http = Client(app);
        using var response = await http.GetAsync("/screenshare?ticket=local-fixture");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("ScreenShareViewer", await response.Content.ReadAsStringAsync());
        using var change = await http.GetAsync("/screenshare/switch-account?ticket=local-fixture");
        Assert.Equal("/screenshare?ticket=local-fixture", change.Headers.Location!.ToString());
    }

    private static WebApplication Build(bool bypass)
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        b.WebHost.UseUrls("http://127.0.0.1:0"); b.Logging.ClearProviders();
        b.Services.AddControllers().AddApplicationPart(typeof(ScreenshareController).Assembly);
        b.Services.AddSingleton<IScreenshareTicketStore, ScreenshareTicketStore>();
        b.Services.Configure<ScreenshareOptions>(o => o.DevBypassOid = bypass ? "fixture-human" : null);
        var app = b.Build(); app.MapControllers(); return app;
    }
    private static HttpClient Client(WebApplication app) => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };
}
