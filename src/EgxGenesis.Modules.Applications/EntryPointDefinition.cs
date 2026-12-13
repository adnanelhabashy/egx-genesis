using System.Text.Json;
using System.Text.RegularExpressions;

namespace EgxGenesis.Modules.Applications;

/// <summary>One EntryPoint Definition (#178): the Form a Business User submits, the Workflow
/// it starts, the entity its Business Record belongs to, and, when scheduled, the five-field
/// UTC cron that fires it. Publishing validates it; the Runtime reads only published ones.</summary>
public sealed partial record EntryPointDefinition(string FormKey, string WorkflowKey, string RecordEntity,
    string? Cron)
{
    /// <summary>The first problem with a Draft's content, or null when it is a valid EntryPoint.</summary>
    public static string? Validate(string content) => TryParse(content, out _, out var error) ? null : error;

    public static EntryPointDefinition Parse(string content) =>
        TryParse(content, out var entryPoint, out var error)
            ? entryPoint!
            : throw new ArgumentException(error, nameof(content));

    public static bool TryParse(string content, out EntryPointDefinition? entryPoint, out string? error)
    {
        entryPoint = null;
        error = null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "EntryPoint is a JSON object.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "EntryPoint is a JSON object.";
            return false;
        }

        var formKey = RequiredString(root, "formKey");
        var workflowKey = RequiredString(root, "workflowKey");
        var recordEntity = RequiredString(root, "recordEntity");
        if (formKey is null || workflowKey is null || recordEntity is null)
        {
            error = """formKey, workflowKey and recordEntity are required.""";
            return false;
        }

        string? cron = null;
        if (root.TryGetProperty("cron", out var cronValue))
        {
            if (cronValue.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(cronValue.GetString())
                || !CronField().IsMatch(cronValue.GetString()!.Trim()))
            {
                error = """cron is a five-field UTC cron expression.""";
                return false;
            }
            cron = cronValue.GetString()!.Trim();
        }

        entryPoint = new EntryPointDefinition(formKey, workflowKey, recordEntity, cron);
        return true;
    }

    /// <summary>The five cron fields, minute first (the worker schedules seconds at 0).</summary>
    public static bool IsValidCron(string cron) => CronField().IsMatch(cron);

    [GeneratedRegex("""^[0-9*,/-]+( [0-9*,/-]+){4}$""", RegexOptions.CultureInvariant)]
    private static partial Regex CronField();

    private static string? RequiredString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;
}
