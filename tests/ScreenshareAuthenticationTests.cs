using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using AgentHarness.Screenshare;
using Xunit;

namespace AgentHarness.Tests;

public class ScreenshareAuthenticationTests
{
    private const string BlueprintId = "b1b1b1b1-0000-4000-8000-00000000b001";
    private const string ViewerId = "d4d4d4d4-0000-4000-8000-00000000d001";
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    [Fact]
    public void ViewerUsesDedicatedCredentialsWithoutChangingBotDefaults()
    {
        var configuration = Configuration(new()
        {
            ["Screenshare:AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["Screenshare:AzureAd:TenantId"] = TenantId,
            ["Screenshare:AzureAd:ClientId"] = ViewerId,
            ["Screenshare:AzureAd:ClientSecret"] = "synthetic-viewer-secret",
        });
        var services = Services();
        services.AddSingleton<IConfiguration>(configuration);
        ScreenshareAuthentication.Add(services, configuration);
        using var provider = services.BuildServiceProvider();

        var oidc = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme);
        Assert.Equal(ViewerId, oidc.ClientId);
        Assert.Equal("synthetic-viewer-secret", oidc.ClientSecret);
        Assert.Equal("code", oidc.ResponseType);
        Assert.Equal("/signin-oidc", oidc.CallbackPath.Value);
        Assert.Contains(TenantId, oidc.Authority!);
        Assert.DoesNotContain(oidc.Scope, scope => scope.Contains("graph", StringComparison.OrdinalIgnoreCase));
        var defaults = provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.Equal("BotJwt", defaults.DefaultAuthenticateScheme);
        Assert.Equal("BotJwt", defaults.DefaultChallengeScheme);
        Assert.Equal(BlueprintId, configuration["Connections:ServiceConnection:Settings:ClientId"]);
        Assert.Equal("synthetic-bot-secret", configuration["Connections:ServiceConnection:Settings:ClientSecret"]);
    }

    [Fact]
    public async Task LegacyBlueprintSettingsNeverEnableViewerSignIn()
    {
        var services = Services();
        ScreenshareAuthentication.Add(services, Configuration(new()));
        using var provider = services.BuildServiceProvider();
        var schemes = await provider.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.DoesNotContain(schemes, scheme => scheme.Name is "OpenIdConnect" or "Cookies");
    }

    [Theory]
    [InlineData("ClientId", BlueprintId)]
    [InlineData("ClientId", "not-a-guid")]
    [InlineData("ClientId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("TenantId", "common")]
    [InlineData("TenantId", "organizations")]
    [InlineData("TenantId", "")]
    [InlineData("ClientSecret", "")]
    [InlineData("ClientSecret", "   ")]
    public void InvalidViewerConfigurationFailsClosed(string key, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Screenshare:AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["Screenshare:AzureAd:TenantId"] = TenantId,
            ["Screenshare:AzureAd:ClientId"] = ViewerId,
            ["Screenshare:AzureAd:ClientSecret"] = "synthetic-viewer-secret",
        };
        settings[$"Screenshare:AzureAd:{key}"] = value;
        var error = Assert.Throws<InvalidOperationException>(() =>
            ScreenshareAuthentication.Add(Services(), Configuration(settings)));
        Assert.Contains($"Screenshare:AzureAd:{key}", error.Message);
        Assert.DoesNotContain("synthetic-", error.Message);
    }

    [Theory]
    [InlineData("AADSTS54005: authorization code already redeemed")]
    [InlineData("Correlation failed.")]
    public async Task RemoteFailureReturnsRetryRedirectWithoutProviderText(string error)
    {
        var config=Configuration(new() { ["Screenshare:AzureAd:Instance"]="https://login.microsoftonline.com/", ["Screenshare:AzureAd:TenantId"]=TenantId, ["Screenshare:AzureAd:ClientId"]=ViewerId, ["Screenshare:AzureAd:ClientSecret"]="synthetic-viewer-secret" });
        var services=Services(); services.AddSingleton<IConfiguration>(config); ScreenshareAuthentication.Add(services,config);
        using var provider=services.BuildServiceProvider();
        var options=provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("OpenIdConnect");
        var http=new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var ctx=new RemoteFailureContext(http,new AuthenticationScheme("OpenIdConnect",null,typeof(OpenIdConnectHandler)),options,new Exception(error));
        await options.Events.OnRemoteFailure(ctx);
        Assert.True(ctx.Result?.Handled);
        Assert.Equal(302,http.Response.StatusCode);Assert.Equal("/ui/login?retry=1",http.Response.Headers.Location.ToString());
        Assert.DoesNotContain(error,http.Response.Headers.ToString());
        // A second failure inside the retry window stops on the failure page instead of looping.
        var again=new Microsoft.AspNetCore.Http.DefaultHttpContext(); again.Request.Headers.Cookie="__StudioSignInRetried=1";
        var ctx2=new RemoteFailureContext(again,new AuthenticationScheme("OpenIdConnect",null,typeof(OpenIdConnectHandler)),options,new Exception(error));
        await options.Events.OnRemoteFailure(ctx2);
        Assert.Equal(302,again.Response.StatusCode);Assert.Equal("/signed-out?signin=failed",again.Response.Headers.Location.ToString());
        Assert.DoesNotContain(error,again.Response.Headers.ToString());
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = "BotJwt";
            options.DefaultChallengeScheme = "BotJwt";
        });
        return services;
    }

    private static IConfiguration Configuration(Dictionary<string, string?> viewerSettings)
    {
        var settings = new Dictionary<string, string?>
        {
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = TenantId,
            ["AzureAd:ClientId"] = BlueprintId,
            ["AzureAd:ClientSecret"] = "synthetic-legacy-secret",
            ["Connections:ServiceConnection:Settings:ClientId"] = BlueprintId,
            ["Connections:ServiceConnection:Settings:ClientSecret"] = "synthetic-bot-secret",
        };
        foreach (var setting in viewerSettings) settings[setting.Key] = setting.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }
}
