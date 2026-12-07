using System.Security.Claims;
using System.Text.Json;

namespace EgxGenesis.StudioHost;

/// <summary>
/// Reads the realm roles a Keycloak token carries (ADR-0014, ADR-0016: people facts
/// come from the directory; EGX decides what they mean).
/// </summary>
public static class KeycloakRealmRoles
{
    /// <summary>Design-time roles that may enter Elsa Studio (ADR-0015, ADR-0026).</summary>
    public static readonly IReadOnlySet<string> DesignRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "creator", "reviewer", "admin",
    };

    public static IReadOnlySet<string> Read(ClaimsPrincipal principal)
    {
        // Access tokens carry the standard nested realm_access claim; the studio's
        // session principal sees the same roles as flat claims from the ID token.
        var nested = principal.FindFirst("realm_access")?.Value;
        if (nested is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(nested);
                if (document.RootElement.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                    return roles.EnumerateArray()
                        .Select(role => role.GetString())
                        .Where(role => role is not null)
                        .Cast<string>()
                        .ToHashSet(StringComparer.Ordinal);
            }
            catch (JsonException)
            {
                // Fall through to the flat claims.
            }
        }

        return principal.FindAll("realm_access.roles")
            .Select(claim => claim.Value)
            .Where(role => role.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }
}
