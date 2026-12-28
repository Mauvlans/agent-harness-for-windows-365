using Azure.Core;
using Azure.Identity;

namespace AgentHarness.Frontend;

/// <summary>The dedicated model identity only (no CLI/developer fallbacks). Certificate, then secret, then a
/// user-assigned managed identity named by <c>AZURE_CLIENT_ID</c> (Azure hosting: no secret at rest).</summary>
internal static class ModelCredential
{
    internal static TokenCredential Create(IConfiguration config)
    {
        var tenant = config["AZURE_TENANT_ID"];
        var client = config["AZURE_CLIENT_ID"];
        if (!string.IsNullOrWhiteSpace(config["AZURE_CLIENT_CERTIFICATE_PATH"]))
            return new ClientCertificateCredential(tenant, client, config["AZURE_CLIENT_CERTIFICATE_PATH"]);
        if (!string.IsNullOrWhiteSpace(config["AZURE_CLIENT_SECRET"]))
            return new ClientSecretCredential(tenant, client, config["AZURE_CLIENT_SECRET"]);
        if (Guid.TryParseExact(client, "D", out var id) && id != Guid.Empty)
            return new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(client));
        throw new InvalidOperationException("Model identity needs a certificate, a secret, or a user-assigned managed identity client ID.");
    }
}
