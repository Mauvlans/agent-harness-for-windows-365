using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.TokenCacheProviders.InMemory;

namespace AgentHarness.Frontend;

/// <summary>Never send this token to the browser; it is the agent user's MCP credential.</summary>
internal interface IAgentUserMcpTokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Official AgentIdentities autonomous agent-user flow, isolated from Bot JWT and human OIDC schemes.
/// A separate service provider prevents Microsoft.Identity.Web's blueprint options from replacing
/// the presenter's Screenshare:AzureAd options or the Agent 365 Bot authentication defaults.
/// </summary>
internal sealed class AgentUserMcpTokenProvider : IAgentUserMcpTokenProvider, IAriTokenProvider, IStudioGraphTokenProvider, IDisposable
{
    private readonly AgentUserTokenOptions _options;
    private readonly ServiceProvider _provider;
    private readonly IAuthorizationHeaderProvider _headerProvider;

    public AgentUserMcpTokenProvider(IConfiguration config)
    {
        _options = AgentUserTokenOptions.FromConfiguration(config);
        var blueprint = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = _options.TenantId,
            ["AzureAd:ClientId"] = _options.BlueprintId,
            ["AzureAd:ClientCredentials:0:SourceType"] = _options.CredentialSource,
            ["AzureAd:ClientCredentials:0:ClientSecret"] = _options.ClientSecret,
            ["AzureAd:ClientCredentials:0:ManagedIdentityClientId"] = _options.ManagedIdentityClientId,
            ["AzureAd:ClientCredentials:0:CertificateDiskPath"] = _options.CertificatePath,
            ["AzureAd:ClientCredentials:0:CertificatePassword"] = _options.CertificatePassword
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddTokenAcquisition();
        services.AddInMemoryTokenCaches();
        services.AddAgentIdentities();
        services.Configure<MicrosoftIdentityOptions>(blueprint.GetSection("AzureAd"));
        _provider = services.BuildServiceProvider();
        _headerProvider = _provider.GetRequiredService<IAuthorizationHeaderProvider>();
    }

    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => GetResourceAsync(_options.Scope, cancellationToken);
    public Task<string> GetAriTokenAsync(CancellationToken ct = default) => GetResourceAsync(AriCredential.Resource + "/.default", ct);
    public Task<string> GetGraphTokenAsync(CancellationToken ct = default) => GetResourceAsync("https://graph.microsoft.com/.default", ct);
    private async Task<string> GetResourceAsync(string scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new AuthorizationHeaderProviderOptions()
            .WithAgentUserIdentity(_options.AgentIdentityId, Guid.Parse(_options.AgentUserId));
        var header = await _headerProvider.CreateAuthorizationHeaderForUserAsync(
            [scope], options, new ClaimsPrincipal());
        cancellationToken.ThrowIfCancellationRequested();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length <= 7)
            throw new InvalidOperationException("Agent-user credential did not produce a bearer token.");
        return header[7..];
    }

    public void Dispose() => _provider.Dispose();
}
