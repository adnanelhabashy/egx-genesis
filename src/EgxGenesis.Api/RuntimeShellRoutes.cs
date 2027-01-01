using System.Text.RegularExpressions;

namespace EgxGenesis.Api;

/// <summary>The Runtime client routes that must return the Runtime shell on a direct read or
/// reload (keep in sync with RuntimeApp.tsx). /admin/email-designer was missing, so the
/// designer's direct URL hit the API 404 (T24/#138).</summary>
public static partial class RuntimeShellRoutes
{
    [GeneratedRegex(
        @"^/(tasks(/[^/]+)?|disclosures|privacy|(?:runtime/)?pages/[^/]+|runtime/entry-points/[^/]+|admin(/offboard|/audit|/email-designer|/partners(/[^/]+)?|/applications/[^/]+/(releases|data-sources|incidents|entities/[^/]+/storage-switch))?|delegations|account/(tokens|totp)|records/[^/]+/[^/]+|reports/[^/]+)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ShellPath();

    public static bool IsShellRoute(string path) => ShellPath().IsMatch(path);
}
