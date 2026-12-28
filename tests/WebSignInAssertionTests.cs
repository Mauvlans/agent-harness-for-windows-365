using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

/// Live failure 2026-12-27 on Azure: code redemption carried no credential (AADSTS7000218) and the
/// browser looped between Studio and Entra.
public sealed class WebSignInAssertionTests
{
    private const string Mi = "44444444-4444-4444-8444-444444444444";
    private static IConfiguration Viewer(Dictionary<string, string?> v) => new ConfigurationBuilder().AddInMemoryCollection(v).Build();
    private static IConfiguration ManagedIdentity() => Viewer(new() {
        ["ClientCredentials:0:SourceType"] = "SignedAssertionFromManagedIdentity", ["ClientCredentials:0:ManagedIdentityClientId"] = Mi });

    private static async Task<OpenIdConnectMessage> Redeem(OpenIdConnectOptions options)
    {
        var ctx = new AuthorizationCodeReceivedContext(new DefaultHttpContext(),
            new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler)),
            options, new AuthenticationProperties()) { TokenEndpointRequest = new OpenIdConnectMessage { ClientId = "web", Code = "code" } };
        if (options.Events?.OnAuthorizationCodeReceived is { } handler) await handler(ctx);
        return ctx.TokenEndpointRequest!;
    }

    [Fact]
    public async Task ManagedIdentityRedeemsTheCodeWithAClientAssertion()
    {
        var options = new OpenIdConnectOptions();
        WebSignInAssertion.Configure(options, ManagedIdentity(), _ => Task.FromResult("mi-token"));
        var request = await Redeem(options);
        Assert.Equal(WebSignInAssertion.AssertionType, request.ClientAssertionType);
        Assert.Equal("mi-token", request.ClientAssertion);
        Assert.Null(request.ClientSecret);
    }

    [Fact]
    public async Task SecretInstallsAreLeftToTheHandler()
    {
        var options = new OpenIdConnectOptions();
        WebSignInAssertion.Configure(options, Viewer(new() { ["ClientSecret"] = "synthetic" }), _ => throw new InvalidOperationException("must not be called"));
        var request = await Redeem(options);
        Assert.Null(request.ClientAssertion);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void ManagedIdentityNeedsARealClientId(string id) =>
        Assert.False(WebSignInAssertion.UsesManagedIdentity(Viewer(new() {
            ["ClientCredentials:0:SourceType"] = "SignedAssertionFromManagedIdentity", ["ClientCredentials:0:ManagedIdentityClientId"] = id }), out _));
}
