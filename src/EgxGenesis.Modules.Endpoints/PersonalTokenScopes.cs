using System.Security.Claims;
using EgxGenesis.Forms;

namespace EgxGenesis.Modules.Endpoints;

/// <summary>
/// Issue #483: the two Personal API Token scopes and the one rule that maps a matched
/// <see cref="RouteEntry"/> to the scope it needs. Anything not listed as reading needs
/// <see cref="RecordsWrite"/>; an unknown stored scope grants nothing.
/// </summary>
public static class PersonalTokenScopes
{
    public const string RecordsRead = "records:read";
    public const string RecordsWrite = "records:write";
    public const string AuthenticationScheme = "PersonalToken";

    public static bool IsKnown(string scope) => scope is RecordsRead or RecordsWrite;

    public static bool IsPersonalToken(ClaimsPrincipal principal) =>
        principal.FindFirst("token_id") is not null
        || principal.Identities.Any(identity => identity.AuthenticationType == AuthenticationScheme);

    public static string NeededFor(RouteEntry route) =>
        route.Mode == EndpointMode.Records
        && route.Target.TryGetValue("operation", out var operation)
        && operation is "get" or "query" or "list"
            ? RecordsRead
            : RecordsWrite;

    public static bool Allows(RouteEntry route, ClaimsPrincipal principal)
    {
        var needed = NeededFor(route);
        return principal.FindAll("scope").Any(claim => claim.Value == needed);
    }
}
