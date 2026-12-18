using System.Data;
using System.Globalization;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Npgsql;
#if TELERIK
using System.Collections;
using System.Xml;
using Telerik.Reporting;
using Telerik.Reporting.Processing;
using Telerik.Reporting.XmlSerialization;
#endif

namespace EgxGenesis.Reporting;

public sealed class TelerikReportingAdapter(IApplications applications, IReportingViews views,
    Func<string> reportingConnectionString, IPartnerScope? partnerScope = null) : IReports
{
    public async Task<ReportMetadata?> FindAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        CancellationToken cancellationToken = default)
    {
        var report = await LoadAsync(applicationId, reportKey, includeDraft: false, cancellationToken);
        if (report is null || !ReportDefinitionParser.IsReportingViewKey(report.Content.View))
            return null;
        var resolved = await views.ResolveAsync(applicationId, actorId, groups, report.Content.View,
            cancellationToken);
        return resolved.Outcome == ReportingViewOutcome.Ok
            ? new ReportMetadata(report.Key, report.Content.Title, report.Content.Parameters)
            : null;
    }

    public Task<ReportRunResult> RunAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(applicationId, actorId, groups, reportKey, parameters, format, includeDraft: false,
            cancellationToken);

    public Task<ReportRunResult> RunDraftAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(applicationId, actorId, groups, reportKey, parameters, format, includeDraft: true,
            cancellationToken);

    private async Task<ReportRunResult> RunCoreAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format, bool includeDraft,
        CancellationToken cancellationToken)
    {
        var (error, content, table) = await LoadAuthorizedDataAsync(applicationId, actorId, groups, reportKey,
            parameters, includeDraft, cancellationToken);
        if (error is not null) return error;
        if (format == ReportFormat.Xlsx)
        {
            var sheetName = System.Text.RegularExpressions.Regex.Replace(content!.Title, @"[\[\]:*?/\\]", "").Trim();
            return new ReportRunResult(ReportRunOutcome.Ok,
                EgxGenesis.Export.ExcelExport.ToXlsx(table!, sheetName.Length is > 0 and <= 31 ? sheetName : "Report"));
        }
        return Render(content!, table!, parameters, format);
    }

#if TELERIK
    public async Task<Telerik.Reporting.ReportSource> ResolveReportSourceAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey, IDictionary<string, object> parameters,
        CancellationToken cancellationToken)
    {
        var values = parameters.ToDictionary(pair => pair.Key,
            pair => pair.Value is null ? null : Convert.ToString(pair.Value, CultureInfo.InvariantCulture),
            StringComparer.Ordinal);
        var (error, content, table) = await LoadAuthorizedDataAsync(applicationId, actorId, groups, reportKey,
            values, includeDraft: false, cancellationToken);
        if (error is not null)
            throw new ArgumentException(error.Error, nameof(reportKey));
        return new InstanceReportSource { ReportDocument = BuildDocument(content!, table!, values) };
    }
#endif

    private async Task<(ReportRunResult? Error, ReportContent? Content, DataTable? Data)> LoadAuthorizedDataAsync(
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, bool includeDraft, CancellationToken cancellationToken)
    {
        var report = await LoadAsync(applicationId, reportKey, includeDraft, cancellationToken);
        if (report is null)
            return (new ReportRunResult(ReportRunOutcome.NotFound, Error: "report_not_found"), null, null);
        if (ReportLayoutValidator.Validate(report.Content.Layout) is { } unsafeLayout)
            return (new ReportRunResult(ReportRunOutcome.InvalidSource, Error: unsafeLayout), null, null);
        var viewExists = ReportDefinitionParser.IsReportingViewKey(report.Content.View)
            && (await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.ReportingView,
                    report.Content.View, cancellationToken) is not null
                || (includeDraft && await applications.GetDraftAsync(applicationId,
                    new DefinitionKey(DefinitionKind.ReportingView, report.Content.View), cancellationToken) is not null));
        if (!viewExists)
            return (new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "reporting_view_required"), null, null);

        var resolved = await views.ResolveAsync(applicationId, actorId, groups, report.Content.View,
            cancellationToken);
        if (resolved.Outcome == ReportingViewOutcome.Denied)
            return (new ReportRunResult(ReportRunOutcome.NotFound, Error: "report_not_found"), null, null);
        if (resolved.Outcome != ReportingViewOutcome.Ok)
            return (new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "reporting_view_required"), null, null);

        foreach (var parameter in report.Content.Parameters)
        {
            parameters.TryGetValue(parameter.Name, out var value);
            if (!ValidParameter(parameter, value))
                return (new ReportRunResult(ReportRunOutcome.InvalidParameter,
                    Error: "report_parameter_invalid", Field: parameter.Name), null, null);
        }

        var scope = partnerScope is null
            ? PartnerScope.Internal
            : await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        var table = await ApplicationScope.RunAsync(reportingConnectionString(), applicationId, actorId, scope,
            async conn =>
            {
                var data = new DataTable();
                await using (var select = new NpgsqlCommand(
                                 $"SELECT * FROM reports.{ManagedTables.QuoteIdentifier(resolved.ViewName!)}", conn))
                await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
                    data.Load(reader);
                await using var audit = new NpgsqlCommand(
                    """
                    SELECT audit.append('report.run', @actor_id::text,
                      jsonb_build_object('report_key', @report_key, 'parameters', @parameters::jsonb));
                    """, conn);
                audit.Parameters.AddWithValue("actor_id", actorId.ToString());
                audit.Parameters.AddWithValue("report_key", reportKey);
                audit.Parameters.AddWithValue("parameters", JsonSerializer.Serialize(parameters));
                await audit.ExecuteNonQueryAsync(cancellationToken);
                return data;
            }, groups);

        return (null, report.Content, table);
    }

    private async Task<ReportDefinition?> LoadAsync(Guid applicationId, string reportKey,
        bool includeDraft, CancellationToken cancellationToken)
    {
        if (includeDraft)
        {
            var draft = await applications.GetDraftAsync(applicationId,
                new DefinitionKey(DefinitionKind.Report, reportKey), cancellationToken);
            if (draft is not null)
            {
                var draftContent = ReportDefinitionParser.Parse(draft.Content);
                return draftContent is null ? null : new ReportDefinition(applicationId, draft.Key.Key, 0, draftContent);
            }
        }
        var definition = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Report, reportKey,
            cancellationToken);
        if (definition is null) return null;
        var content = ReportDefinitionParser.Parse(definition.Content);
        return content is null ? null : new ReportDefinition(applicationId, definition.Key, definition.Version, content);
    }

    private static bool ValidParameter(ReportParameter parameter, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return !parameter.Required;
        return parameter.Type switch
        {
            "date" => DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "number" => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
            "boolean" => bool.TryParse(value, out _),
            _ => true,
        };
    }

    private static ReportRunResult Render(ReportContent content, DataTable table,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format)
    {
#if TELERIK
        try
        {
            var report = BuildDocument(content, table, parameters);
            var rendered = new ReportProcessor().RenderReport(
                "PDF", new InstanceReportSource { ReportDocument = report }, new Hashtable());
            if (rendered.HasErrors || rendered.DocumentBytes is null)
                return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "report_render_failed");
            return new ReportRunResult(ReportRunOutcome.Ok, rendered.DocumentBytes);
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException
            || exception.GetType().FullName?.StartsWith("Telerik.Reporting.", StringComparison.Ordinal) == true)
        {
            return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "report_layout_invalid");
        }
#else
        _ = content;
        _ = table;
        _ = parameters;
        return format == ReportFormat.Viewer
            ? new ReportRunResult(ReportRunOutcome.Ok)
            : new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "telerik_mirror_unavailable");
#endif
    }

#if TELERIK
    private static Telerik.Reporting.Report BuildDocument(ReportContent content, DataTable table,
        IReadOnlyDictionary<string, string?> parameters)
    {
        if (new ReportXmlSerializer().Deserialize(new StringReader(content.Layout)) is not Telerik.Reporting.Report report)
            throw new ArgumentException("The Report layout is not a Telerik Report.", nameof(content));
        report.DataSource = table;
        foreach (var parameter in content.Parameters)
        {
            if (!parameters.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value))
                continue;
            var existing = report.ReportParameters.FirstOrDefault(p => p.Name == parameter.Name);
            var target = existing ?? new Telerik.Reporting.ReportParameter { Name = parameter.Name };
            target.Value = parameter.Type switch
            {
                "date" => DateOnly.Parse(value, CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue),
                "number" => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture),
                "boolean" => bool.Parse(value),
                _ => value,
            };
            if (existing is null) report.ReportParameters.Add(target);
        }
        return report;
    }
#endif
}
