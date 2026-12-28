using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentHarness.Frontend;
using AgentHarness.Screenshare;
using Moq;
using Xunit;

namespace AgentHarness.Tests;

/// ADR 007: Azure hosting runs with a user-assigned managed identity and no secret at rest.
public sealed class AzureHostingCredentialTests
{
    private const string Mi = "44444444-4444-4444-8444-444444444444";
    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void ModelUsesUserAssignedManagedIdentityWhenNoSecretOrCertificate() =>
        Assert.IsType<ManagedIdentityCredential>(ModelCredential.Create(Config(new() { ["AZURE_TENANT_ID"] = "11111111-1111-4111-8111-111111111111", ["AZURE_CLIENT_ID"] = Mi })));

    [Fact]
    public void ModelKeepsSecretCredentialForSelfHostedRuntime() =>
        Assert.IsType<ClientSecretCredential>(ModelCredential.Create(Config(new() {
            ["AZURE_TENANT_ID"] = "11111111-1111-4111-8111-111111111111", ["AZURE_CLIENT_ID"] = Mi, ["AZURE_CLIENT_SECRET"] = "synthetic-test-only" })));

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void ModelRefusesToGuessAnIdentity(string? client) =>
        Assert.Throws<InvalidOperationException>(() => ModelCredential.Create(Config(new() { ["AZURE_CLIENT_ID"] = client })));

    [Theory]
    [InlineData(Mi, true)]
    [InlineData("not-a-guid", false)]
    [InlineData(null, false)]
    public void WebSignInAcceptsManagedIdentityFederatedCredential(string? managedIdentity, bool accepted) =>
        Assert.Equal(accepted, HostConfigurationGuard.HasWebCredential(Config(new() {
            ["ClientCredentials:0:SourceType"] = "SignedAssertionFromManagedIdentity", ["ClientCredentials:0:ManagedIdentityClientId"] = managedIdentity })));

    [Theory]
    [InlineData(Mi, true)]
    [InlineData(null, false)]
    public void HirerResolverUsesBlueprintManagedIdentityFederation(string? managedIdentity, bool available)
    {
        var resolver = new GraphHirerResolver(Config(new() {
            ["Connections:ServiceConnection:Settings:ClientId"] = "22222222-2222-4222-8222-222222222222",
            ["Connections:ServiceConnection:Settings:AuthType"] = "UserManagedIdentity",
            ["Connections:ServiceConnection:Settings:ManagedIdentityClientId"] = managedIdentity,
            ["TokenValidation:TenantId"] = "11111111-1111-4111-8111-111111111111" }),
            Mock.Of<IHttpClientFactory>(), NullLogger<GraphHirerResolver>.Instance);
        var credential = typeof(GraphHirerResolver).GetField("_credential", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(resolver);
        Assert.Equal(available, credential is ClientAssertionCredential);
    }
}
