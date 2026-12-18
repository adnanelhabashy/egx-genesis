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
        var report = await LoadAsync(applicationId, reportKey, cancellationToken);
        if (report is null || !ReportDefinitionParser.IsReportingViewKey(report.Content.View))
            return null;
        var resolved = await views.ResolveAsync(applicationId, actorId, groups, report.Content.View,
            cancellationToken);
        return resolved.Outcome == ReportingViewOutcome.Ok
            ? new ReportMetadata(report.Key, report.Content.Title, report.Content.Parameters)
            : null;
    }

    public async Task<ReportRunResult> RunAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string reportKey,
        IReadOnlyDictionary<string, string?> parameters, ReportFormat format,
        CancellationToken cancellationToken = default)
    {
        var report = await LoadAsync(applicationId, reportKey, cancellationToken);
        if (report is null)
            return new ReportRunResult(ReportRunOutcome.NotFound, Error: "report_not_found");
        if (!ReportDefinitionParser.IsReportingViewKey(report.Content.View)
            || await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.ReportingView,
                report.Content.View, cancellationToken) is null)
            return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "reporting_view_required");

        var resolved = await views.ResolveAsync(applicationId, actorId, groups, report.Content.View,
            cancellationToken);
        if (resolved.Outcome == ReportingViewOutcome.Denied)
            return new ReportRunResult(ReportRunOutcome.NotFound, Error: "report_not_found");
        if (resolved.Outcome != ReportingViewOutcome.Ok)
            return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "reporting_view_required");

        foreach (var parameter in report.Content.Parameters)
        {
            parameters.TryGetValue(parameter.Name, out var value);
            if (!ValidParameter(parameter, value))
                return new ReportRunResult(ReportRunOutcome.InvalidParameter,
                    Error: "report_parameter_invalid", Field: parameter.Name);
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

        return Render(report.Content, table, parameters, format);
    }

    private async Task<ReportDefinition?> LoadAsync(Guid applicationId, string reportKey,
        CancellationToken cancellationToken)
    {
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
            if (new ReportXmlSerializer().Deserialize(new StringReader(content.Layout)) is not Telerik.Reporting.Report report)
                return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "report_layout_invalid");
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
            var rendered = new ReportProcessor().RenderReport(
                format == ReportFormat.Pdf ? "PDF" : "XLSX",
                new InstanceReportSource { ReportDocument = report }, new Hashtable());
            if (rendered.HasErrors || rendered.DocumentBytes is null)
                return new ReportRunResult(ReportRunOutcome.InvalidSource, Error: "report_render_failed");
            return new ReportRunResult(ReportRunOutcome.Ok, rendered.DocumentBytes);
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            return new ReportRunResult(ReportRunOutcome.UnreadableField, Error: "report_field_unreadable");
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
}
