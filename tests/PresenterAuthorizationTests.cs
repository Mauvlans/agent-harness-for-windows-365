using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class PresenterAuthorizationTests
{
    private const string Tenant = "9c0e1f2a-3b4d-4e5f-8a6b-7c8d9e0f1a2b";
    private const string Presenter = "6d1e2f3a-4b5c-4d6e-9f70-8a9b0c1d2e3f";

    [Fact]
    public void AllowsOnlyAnAuthenticatedPrincipalWithExactTenantAndAllowlistedObjectId()
    {
        Assert.True(PresenterAuthorization.IsAllowed(Principal(Tenant, Presenter), Config(Tenant, Presenter)));
        Assert.False(PresenterAuthorization.IsAllowed(Principal(Tenant, Guid.NewGuid().ToString()), Config(Tenant, Presenter)));
        Assert.False(PresenterAuthorization.IsAllowed(Principal(Guid.NewGuid().ToString(), Presenter), Config(Tenant, Presenter)));
        Assert.False(PresenterAuthorization.IsAllowed(Principal(Tenant, Presenter, authenticated: false), Config(Tenant, Presenter)));
    }

    [Fact]
    public void FailsClosedWithoutAnExplicitAllowedPresenterOrViewerTenant()
    {
        Assert.False(PresenterAuthorization.IsAllowed(Principal(Tenant, Presenter), Config(Tenant, null)));
        Assert.False(PresenterAuthorization.IsAllowed(Principal(Tenant, Presenter), Config(null, Presenter)));
    }

    [Fact]
    public void EmailIsNotAnAuthorizationIdentifier()
    {
        var claims = new[]
        {
            new Claim("tid", Tenant),
            new Claim(ClaimTypes.Email, "presenter@example.com"),
            new Claim(ClaimTypes.Name, "Adam")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
        Assert.False(PresenterAuthorization.IsAllowed(principal, Config(Tenant, Presenter)));
    }

    private static ClaimsPrincipal Principal(string tenant, string oid, bool authenticated = true) =>
        new(new ClaimsIdentity(new[] { new Claim("tid", tenant), new Claim("oid", oid) },
            authenticated ? "Cookies" : null));

    private static IConfiguration Config(string? tenant, string? presenter)
    {
        var values = new Dictionary<string, string?>();
        if (tenant is not null) values["Screenshare:AzureAd:TenantId"] = tenant;
        if (presenter is not null) values["Frontend:AllowedPresenterOids:0"] = presenter;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
