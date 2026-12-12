using System.Text.RegularExpressions;

namespace EgxGenesis.Worker;

public static class MigrationGuard
{
    private static readonly Regex ForbiddenStatement = new(
        @"(?is)(?:^|;)(?:\s|--[^\r\n]*(?:\r?\n|$)|/\*.*?\*/)*(?<statement>(?:(?:CREATE|ALTER|DROP)\s+(?:ROLE|DATABASE|SCHEMA)|(?:CREATE|DROP)\s+EXTENSION|(?:SET|RESET)\s+ROLE)\b)",
        RegexOptions.CultureInvariant);

    public static void Reject(string fileName, string sql)
    {
        var match = ForbiddenStatement.Match(sql);
        if (match.Success)
            throw new InvalidOperationException(
                $"Migration {fileName} contains forbidden statement: {match.Groups["statement"].Value}");
    }
}
