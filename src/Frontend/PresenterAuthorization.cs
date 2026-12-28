using System.Security.Claims;
using System.Text.RegularExpressions;

namespace AgentHarness.Frontend;

/// <summary>Explicit, immutable-object-ID gate for the presenter web workspace.
/// Owners are the installer's Frontend:AllowedPresenterOids; owners may add more presenters in Studio, which are
/// kept in <see cref="PresenterDirectoryStore"/>. Both lists hold object IDs only.</summary>
internal static partial class PresenterAuthorization
{
    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidShape();

    internal static bool IsGuid(string? value) => value is not null && GuidShape().IsMatch(value);

    internal static string[] Owners(IConfiguration configuration) =>
        configuration.GetSection("Frontend:AllowedPresenterOids").GetChildren()
            .Select(x => x.Value).Where(IsGuid).Select(x => x!).ToArray();

    internal static bool IsOwner(string? oid, IConfiguration configuration) =>
        IsGuid(oid) && Owners(configuration).Any(x => string.Equals(x, oid, StringComparison.OrdinalIgnoreCase));

    internal static bool IsAllowed(ClaimsPrincipal? principal, IConfiguration configuration, PresenterDirectoryStore? added = null)
    {
        if (principal?.Identity?.IsAuthenticated != true) return false;

        var expectedTenant = configuration["Screenshare:AzureAd:TenantId"];
        var actualTenant = principal.FindFirst("tid")?.Value
            ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value;
        var oid = principal.FindFirst("oid")?.Value
            ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;
        if (expectedTenant is null || actualTenant is null || oid is null ||
            !IsGuid(expectedTenant) || !IsGuid(actualTenant) || !IsGuid(oid) ||
            !string.Equals(expectedTenant, actualTenant, StringComparison.OrdinalIgnoreCase))
            return false;

        return IsOwner(oid, configuration) || added?.Contains(oid) == true;
    }

    internal static bool IsAllowed(HttpContext context, ClaimsPrincipal? principal, IConfiguration configuration) =>
        IsAllowed(principal, configuration, context.RequestServices.GetService<PresenterDirectoryStore>());
}
