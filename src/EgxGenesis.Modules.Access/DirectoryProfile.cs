using System.Security.Claims;

namespace EgxGenesis.Modules.Access;

/// <summary>
/// Directory display names (ADR-0016): AD's <c>manager</c> attribute is a distinguished name
/// (<c>CN=Ahmed Mahmoud,OU=…</c>), and people are shown by the common name part. Resolving the DN
/// to the manager's Keycloak user — needed when the requester is not the logged-in user — is the
/// directory service's job on the Human Task tickets (research identity-authz §2).
/// </summary>
public sealed record DirectoryProfile(string? Name, string? Username, string? Department, string? Manager)
{
    public static DirectoryProfile From(ClaimsPrincipal principal) => new(
        principal.FindFirst("name")?.Value,
        principal.FindFirst("preferred_username")?.Value,
        principal.FindFirst("department")?.Value,
        CommonName(principal.FindFirst("manager")?.Value));

    /// <summary>The first <c>CN=</c> component of a distinguished name, unescaped; the raw value
    /// when it is not a DN we understand (an empty CN). The directory lookup (#166) searches by it.</summary>
    internal static string? CommonName(string? distinguishedName)
    {
        if (string.IsNullOrWhiteSpace(distinguishedName))
            return null;

        foreach (var component in SplitComponents(distinguishedName))
        {
            if (!component.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                continue;
            return Unescape(component["CN=".Length..]);
        }

        // Not a DN we understand (empty CN, other form): show the raw directory value.
        return distinguishedName;
    }

    private static IEnumerable<string> SplitComponents(string distinguishedName)
    {
        var start = 0;
        for (var i = 0; i < distinguishedName.Length; i++)
        {
            if (distinguishedName[i] == '\\' && i + 1 < distinguishedName.Length)
            {
                i++; // escaped character (e.g. \, inside a CN)
                continue;
            }
            if (distinguishedName[i] == ',')
            {
                yield return distinguishedName[start..i].Trim();
                start = i + 1;
            }
        }
        yield return distinguishedName[start..].Trim();
    }

    private static string Unescape(string value)
    {
        var unescaped = new char[value.Length];
        var length = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
            }
            unescaped[length++] = value[i];
        }
        return new string(unescaped, 0, length);
    }
}
