namespace AgentHarness.Frontend;

/// <summary>Fail closed on missing human auth; the browser host exposes no Bot channel.</summary>
internal static class HostConfigurationGuard
{
    internal static void Validate(IConfiguration configuration, bool isDevelopment)
    {
        if (isDevelopment) return;
        var tenant = configuration["Screenshare:AzureAd:TenantId"];
        var viewer = configuration["Screenshare:AzureAd:ClientId"];
        var blueprint = configuration["Connections:ServiceConnection:Settings:ClientId"];
        if (!IsGuid(tenant) || !IsGuid(viewer) || !IsGuid(blueprint) || viewer == blueprint ||
            !HasWebCredential(configuration.GetSection("Screenshare:AzureAd")))
            throw new InvalidOperationException("Production requires separate human Web and blueprint identities and a Web credential.");
        if (!string.IsNullOrEmpty(configuration["Screenshare:DevBypassOid"]))
            throw new InvalidOperationException("Production forbids the development identity bypass.");
        if (!Uri.TryCreate(configuration["Screenshare:PublicBaseUrl"], UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.UserInfo != "" || origin.AbsolutePath != "/" || origin.Query != "" || origin.Fragment != "")
            throw new InvalidOperationException("Production requires an HTTPS origin.");
        var tenants = configuration.GetSection("Screenshare:AllowedTenantIds").GetChildren().Select(x => x.Value).ToArray();
        var presenters = configuration.GetSection("Frontend:AllowedPresenterOids").GetChildren().Select(x => x.Value).ToArray();
        if (tenants.Length != 1 || tenants[0] != tenant || presenters.Length == 0 || presenters.Any(x => !IsGuid(x)))
            throw new InvalidOperationException("Production requires the exact tenant and explicit presenter allowlist.");
    }

    /// <summary>A client secret, a Microsoft.Identity.Web certificate credential mounted from disk
    /// (<c>ClientCredentials:0:SourceType=Path</c> + absolute <c>CertificateDiskPath</c>), or a managed-identity
    /// federated credential (<c>SourceType=SignedAssertionFromManagedIdentity</c> + <c>ManagedIdentityClientId</c>).</summary>
    internal static bool HasWebCredential(IConfiguration viewer) =>
        !string.IsNullOrWhiteSpace(viewer["ClientSecret"]) ||
        (viewer["ClientCredentials:0:SourceType"] == "Path" && viewer["ClientCredentials:0:CertificateDiskPath"] is { } path &&
         Path.IsPathFullyQualified(path)) ||
        // Azure hosting: federated credential from a user-assigned managed identity (no secret at rest).
        (viewer["ClientCredentials:0:SourceType"] == "SignedAssertionFromManagedIdentity" &&
         IsGuid(viewer["ClientCredentials:0:ManagedIdentityClientId"]));

    private static bool IsGuid(string? value) =>
        value is not null && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
}
