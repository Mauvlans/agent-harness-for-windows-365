using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class HostConfigurationGuardTests
{
    [Fact]
    public void BrowserProductionNeedsNoBotIdentityOrJwtSettings() =>
        HostConfigurationGuard.Validate(Config(), isDevelopment: false);

    [Theory]
    [InlineData("Screenshare:AzureAd:TenantId", "common")]
    [InlineData("Screenshare:AzureAd:ClientId", "22222222-2222-4222-8222-222222222222")]
    [InlineData("Screenshare:AzureAd:ClientSecret", "")]
    [InlineData("Screenshare:DevBypassOid", "11111111-1111-4111-8111-111111111111")]
    [InlineData("Screenshare:PublicBaseUrl", "http://studio.example.com")]
    [InlineData("Frontend:AllowedPresenterOids:0", "")]
    public void ProductionRejectsUnsafeBrowserConfiguration(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => HostConfigurationGuard.Validate(Config(key, value), false));

    [Fact]
    public void DevelopmentCanRunWithoutTenantCredentialsForLocalUiSmokeTests() =>
        HostConfigurationGuard.Validate(new ConfigurationBuilder().Build(), true);

    [Fact]
    public void ProductionAcceptsAMountedCertificateInsteadOfAWebSecret()
    {
        var config = new ConfigurationBuilder().AddConfiguration(Config("Screenshare:AzureAd:ClientSecret", ""))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Screenshare:AzureAd:ClientCredentials:0:SourceType"] = "Path",
                ["Screenshare:AzureAd:ClientCredentials:0:CertificateDiskPath"] = "/run/secrets/studio-web.pfx"
            }).Build();
        HostConfigurationGuard.Validate(config, false);
    }

    [Fact]
    public void ProductionRejectsRelativeCertificatePath()
    {
        var config = new ConfigurationBuilder().AddConfiguration(Config("Screenshare:AzureAd:ClientSecret", ""))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Screenshare:AzureAd:ClientCredentials:0:SourceType"] = "Path",
                ["Screenshare:AzureAd:ClientCredentials:0:CertificateDiskPath"] = "studio-web.pfx"
            }).Build();
        Assert.Throws<InvalidOperationException>(() => HostConfigurationGuard.Validate(config, false));
    }

    private static IConfiguration Config(string? key = null, string? value = null)
    {
        var values = new Dictionary<string, string?> {
            ["Screenshare:AzureAd:TenantId"] = "11111111-1111-4111-8111-111111111111",
            ["Screenshare:AzureAd:ClientId"] = "33333333-3333-4333-8333-333333333333",
            ["Screenshare:AzureAd:ClientSecret"] = "synthetic-only",
            ["Connections:ServiceConnection:Settings:ClientId"] = "22222222-2222-4222-8222-222222222222",
            ["Screenshare:PublicBaseUrl"] = "https://studio.example.com",
            ["Screenshare:AllowedTenantIds:0"] = "11111111-1111-4111-8111-111111111111",
            ["Frontend:AllowedPresenterOids:0"] = "44444444-4444-4444-8444-444444444444"
        };
        if (key is not null) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
