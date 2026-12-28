namespace AgentHarness.Frontend;

/// <summary>Validated server-only identities for autonomous Agent 365 user-token acquisition.</summary>
internal sealed class AgentUserTokenOptions
{
    public required string TenantId { get; init; }
    public required string BlueprintId { get; init; }
    public required string AgentIdentityId { get; init; }
    public required string AgentUserId { get; init; }
    public required string Scope { get; init; }
    public required string CredentialSource { get; init; }
    public string? ClientSecret { get; init; }
    public string? ManagedIdentityClientId { get; init; }
    public string? CertificatePath { get; init; }
    public string? CertificatePassword { get; init; }

    internal static AgentUserTokenOptions FromConfiguration(IConfiguration config)
    {
        var tenant = RequiredGuid(config["TokenValidation:TenantId"], "TokenValidation:TenantId");
        var blueprint = RequiredGuid(config["Connections:ServiceConnection:Settings:ClientId"],
            "Connections:ServiceConnection:Settings:ClientId");
        var identity = RequiredGuid(config["Frontend:AgentIdentityId"], "Frontend:AgentIdentityId");
        var user = RequiredGuid(config["Frontend:AgentUserId"], "Frontend:AgentUserId");
        var audience = RequiredGuid(config["Frontend:McpAudience"], "Frontend:McpAudience");
        var mode = config["Connections:ServiceConnection:Settings:AuthType"];
        string source;
        string? secret = null, certificatePath = null, certificatePassword = null;
        if (mode == "ClientSecret")
        {
            source = "ClientSecret";
            secret = config["Connections:ServiceConnection:Settings:ClientSecret"];
            if (string.IsNullOrWhiteSpace(secret) || secret.StartsWith("<<", StringComparison.Ordinal))
                throw new InvalidOperationException("Agent blueprint client credential is missing.");
        }
        else if (mode == "UserManagedIdentity")
        {
            source = "SignedAssertionFromManagedIdentity";
        }
        else if (mode == "Certificate")
        {
            // Secretless self-hosted option: a PFX mounted read-only into the container. The private key
            // never leaves the host; the blueprint holds only the public keyCredential.
            source = "Path";
            certificatePath = config["Connections:ServiceConnection:Settings:CertificatePath"];
            if (string.IsNullOrWhiteSpace(certificatePath) || !Path.IsPathFullyQualified(certificatePath) || !File.Exists(certificatePath))
                throw new InvalidOperationException("Agent blueprint certificate file is missing or not an absolute path.");
            certificatePassword = config["Connections:ServiceConnection:Settings:CertificatePassword"];
        }
        else throw new InvalidOperationException("Unsupported blueprint credential mode for browser agent-user tokens.");

        var managedId = config["Connections:ServiceConnection:Settings:ManagedIdentityClientId"];
        if (!string.IsNullOrWhiteSpace(managedId))
            managedId = RequiredGuid(managedId, "Connections:ServiceConnection:Settings:ManagedIdentityClientId");
        return new AgentUserTokenOptions
        {
            TenantId = tenant, BlueprintId = blueprint, AgentIdentityId = identity,
            AgentUserId = user, Scope = audience + "/.default", CredentialSource = source,
            ClientSecret = secret, ManagedIdentityClientId = managedId,
            CertificatePath = certificatePath, CertificatePassword = certificatePassword
        };
    }

    private static string RequiredGuid(string? value, string name)
    {
        if (value is null || !Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
            throw new InvalidOperationException($"{name} must be a canonical nonempty GUID.");
        return value;
    }
}
