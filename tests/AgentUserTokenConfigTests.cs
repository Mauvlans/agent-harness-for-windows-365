using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class AgentUserTokenConfigTests
{
    private const string Blueprint = "b1b1b1b1-0000-4000-8000-00000000b001";
    private const string Agent = "a9a9a9a9-0000-4000-8000-00000000a001";
    private const string User = "c3c3c3c3-0000-4000-8000-00000000c001";
    private const string Audience = "da81128c-e5b5-4f9e-8d89-50d906f107c5";
    private const string Tenant = "9c0e1f2a-3b4d-4e5f-8a6b-7c8d9e0f1a2b";

    [Fact]
    public void BuildsAutonomousAgentUserScopeFromServerConfigurationNotViewerIdentity()
    {
        var options = AgentUserTokenOptions.FromConfiguration(Config());
        Assert.Equal(Blueprint, options.BlueprintId);
        Assert.Equal(Agent, options.AgentIdentityId);
        Assert.Equal(User, options.AgentUserId);
        Assert.Equal(Audience + "/.default", options.Scope);
        Assert.Equal("ClientSecret", options.CredentialSource);
        Assert.NotEqual("d4d4d4d4-0000-4000-8000-00000000d001", options.BlueprintId);
    }

    [Theory]
    [InlineData("Frontend:AgentIdentityId", "not-a-guid")]
    [InlineData("Frontend:AgentUserId", "")]
    [InlineData("Frontend:McpAudience", "not-a-guid")]
    [InlineData("Connections:ServiceConnection:Settings:ClientId", "viewer-app-id")]
    [InlineData("Connections:ServiceConnection:Settings:ClientSecret", "")]
    public void RejectsMissingOrMalformedIdentityAndCredential(string key, string value)
    {
        Assert.Throws<InvalidOperationException>(() => AgentUserTokenOptions.FromConfiguration(Config(key, value)));
    }

    [Fact]
    public void SupportsManagedIdentityWithoutEmbeddingABlueprintSecret()
    {
        var config = Config("Connections:ServiceConnection:Settings:AuthType", "UserManagedIdentity");
        var options = AgentUserTokenOptions.FromConfiguration(config);
        Assert.Equal("SignedAssertionFromManagedIdentity", options.CredentialSource);
        Assert.Null(options.ClientSecret);
    }

    [Fact]
    public void SupportsCertificateFromMountedFileWithoutAnySecret()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-blueprint-" + Guid.NewGuid().ToString("N") + ".pfx");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var values = new Dictionary<string, string?>
            {
                ["Connections:ServiceConnection:Settings:AuthType"] = "Certificate",
                ["Connections:ServiceConnection:Settings:ClientSecret"] = null,
                ["Connections:ServiceConnection:Settings:CertificatePath"] = path
            };
            var options = AgentUserTokenOptions.FromConfiguration(Config(values));
            Assert.Equal("Path", options.CredentialSource);
            Assert.Equal(path, options.CertificatePath);
            Assert.Null(options.ClientSecret);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative/cert.pfx")]
    [InlineData("/nonexistent/studio/cert.pfx")]
    public void RejectsCertificateModeWithoutAReadableAbsoluteFile(string? path)
    {
        var values = new Dictionary<string, string?>
        {
            ["Connections:ServiceConnection:Settings:AuthType"] = "Certificate",
            ["Connections:ServiceConnection:Settings:CertificatePath"] = path
        };
        Assert.Throws<InvalidOperationException>(() => AgentUserTokenOptions.FromConfiguration(Config(values)));
    }

    private static IConfiguration Config(IDictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["TokenValidation:TenantId"] = Tenant,
            ["Connections:ServiceConnection:Settings:ClientId"] = Blueprint,
            ["Frontend:AgentIdentityId"] = Agent,
            ["Frontend:AgentUserId"] = User,
            ["Frontend:McpAudience"] = Audience
        };
        foreach (var (k, v) in overrides) values[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static IConfiguration Config(string? key = null, string? value = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["TokenValidation:TenantId"] = Tenant,
            ["Connections:ServiceConnection:Settings:ClientId"] = Blueprint,
            ["Connections:ServiceConnection:Settings:AuthType"] = "ClientSecret",
            ["Connections:ServiceConnection:Settings:ClientSecret"] = "synthetic-secret",
            ["Frontend:AgentIdentityId"] = Agent,
            ["Frontend:AgentUserId"] = User,
            ["Frontend:McpAudience"] = Audience,
            ["Screenshare:AzureAd:ClientId"] = "d4d4d4d4-0000-4000-8000-00000000d001"
        };
        if (key is not null) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
