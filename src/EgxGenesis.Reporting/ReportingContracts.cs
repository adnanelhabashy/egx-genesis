using System.Text.Json;
using System.Text.RegularExpressions;

namespace EgxGenesis.Reporting;

public sealed record ReportParameter(string Name, string Type, bool Required);
public sealed record ReportContent(string Title, string View, IReadOnlyList<ReportParameter> Parameters, string Layout);
public sealed record ReportDefinition(Guid ApplicationId, string Key, int Version, ReportContent Content);

public enum ReportFormat { Viewer, Pdf, Xlsx }
public enum ReportRunOutcome { Ok, NotFound, InvalidSource, InvalidParameter, UnreadableField }

public sealed record ReportMetadata(string Key, string Title, IReadOnlyList<ReportParameter> Parameters);
public sealed record ReportRunResult(
    ReportRunOutcome Outcome, byte[]? Content = null, string? Error = null, string? Field = null);

public interface IReports
{
    Task<ReportMetadata?> FindAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        CancellationToken cancellationToken = default);

    Task<ReportRunResult> RunAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format,
        CancellationToken cancellationToken = default);
}

public static class ReportDefinitionParser
{
    private static readonly Regex KeyPattern = new("^[A-Za-z][A-Za-z0-9_-]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ParameterTypes = new(StringComparer.Ordinal) { "string", "number", "date", "boolean" };

    public static ReportContent? Parse(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("view", out var view) || view.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.String)
                return null;
            var parameters = new List<ReportParameter>();
            if (root.TryGetProperty("parameters", out var list))
            {
                if (list.ValueKind != JsonValueKind.Array) return null;
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                        || name.GetString() is not { } parameterName || !KeyPattern.IsMatch(parameterName)
                        || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                        || type.GetString() is not { } parameterType || !ParameterTypes.Contains(parameterType)
                        || !item.TryGetProperty("required", out var required)
                        || required.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return null;
                    parameters.Add(new ReportParameter(parameterName, parameterType, required.GetBoolean()));
                }
            }
            return new ReportContent(title.GetString()!, view.GetString()!, parameters, layout.GetString()!);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsReportingViewKey(string view) => KeyPattern.IsMatch(view);
}
