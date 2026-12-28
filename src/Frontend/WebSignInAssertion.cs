using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace AgentHarness.Frontend;

/// <summary>
/// Azure hosting signs the web app in with a managed-identity federated credential, not a secret.
/// ASP.NET's OpenID Connect handler redeems the authorization code itself and only knows how to send a
/// client secret, so without this the token endpoint answers AADSTS7000218 (no client_assertion) and the
/// browser bounces between Studio and Entra. This adds the managed identity's token as the client assertion.
/// </summary>
internal static class WebSignInAssertion
{
    internal const string AssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
    private static readonly string[] ExchangeScope = ["api://AzureADTokenExchange/.default"];

    internal static bool UsesManagedIdentity(IConfiguration viewer, out string clientId)
    {
        clientId = viewer["ClientCredentials:0:ManagedIdentityClientId"] ?? "";
        return string.IsNullOrWhiteSpace(viewer["ClientSecret"]) &&
               viewer["ClientCredentials:0:SourceType"] == "SignedAssertionFromManagedIdentity" &&
               Guid.TryParseExact(clientId, "D", out var id) && id != Guid.Empty;
    }

    /// <summary>Adds the assertion on code redemption. <paramref name="assertion"/> is replaceable for tests.</summary>
    internal static void Configure(OpenIdConnectOptions options, IConfiguration viewer,
        Func<CancellationToken, Task<string>>? assertion = null)
    {
        if (!UsesManagedIdentity(viewer, out var clientId)) return;
        if (assertion is null)
        {
            var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
            assertion = async ct => (await credential.GetTokenAsync(new TokenRequestContext(ExchangeScope), ct)).Token;
        }
        options.Events ??= new OpenIdConnectEvents();
        var prior = options.Events.OnAuthorizationCodeReceived;
        options.Events.OnAuthorizationCodeReceived = async ctx =>
        {
            if (prior is not null) await prior(ctx);
            if (ctx.TokenEndpointRequest is null || ctx.HandledCodeRedemption) return;
            ctx.TokenEndpointRequest.ClientSecret = null;
            ctx.TokenEndpointRequest.ClientAssertionType = AssertionType;
            ctx.TokenEndpointRequest.ClientAssertion = await assertion(ctx.HttpContext.RequestAborted);
        };
    }
}
