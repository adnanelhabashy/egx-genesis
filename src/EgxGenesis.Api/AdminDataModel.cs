using System.Globalization;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Api;

/// <summary>#99: Platform Admin read-only drift report for a Managed Table and explicit cleanup
/// of a Retired Field once no Release manifest or live row references it.</summary>
public static class AdminDataModel
{
    public sealed record DriftDifference(string Column, string Expected, string Actual);
    public sealed record DriftResponse(string Entity, int DataModelVersion, bool TableMissing,
        IReadOnlyList<DriftDifference> Differences);
    public sealed record CleanupResponse(string Field, bool Dropped);

    public static IEndpointRouteBuilder MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin/applications/{applicationId:guid}/entities/{entity}")
            .RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        group.MapGet("/drift", async (Guid applicationId, string entity, HttpContext context,
            IApplications applications, IConfiguration configuration) =>
        {
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            var connectionString = configuration["Records:ConnectionString"]!;
            var drift = await ApplicationScope.RunAsync(connectionString, applicationId, null, PartnerScope.Internal,
                async conn =>
                {
                    var model = await LatestModelAsync(conn, applicationId, entity, context.RequestAborted);
                    if (model is null)
                        return null;
                    var target = await ManagedTargetAsync(conn, applicationId, entity, context.RequestAborted);
                    if (target is null)
                        return new DriftResponse(entity, model.Value.Version, true, []);
                    var columns = await LiveColumnsAsync(conn, target.Value.Schema, target.Value.Table,
                        context.RequestAborted);
                    if (columns.Count == 0)
                        return new DriftResponse(entity, model.Value.Version, true, []);
                    return new DriftResponse(entity, model.Value.Version, false,
                        Compare(model.Value.Fields, columns));
                });
            return drift is null ? Results.NotFound(new { error = "unknown_entity" }) : Results.Ok(drift);
        });

        group.MapPost("/retired-fields/{field}/cleanup", async (Guid applicationId, string entity, string field,
            HttpContext context, IApplications applications, IConfiguration configuration, DdlClient ddl,
            IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            try
            {
                MigrationPlanner.QuoteIdentifier(field);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = "invalid_identifier", message = exception.Message });
            }

            var connectionString = configuration["Records:ConnectionString"]!;
            var model = await ApplicationScope.RunAsync(connectionString, applicationId, null, PartnerScope.Internal,
                conn => LatestModelAsync(conn, applicationId, entity, context.RequestAborted));
            var retired = model?.Fields.FirstOrDefault(candidate => candidate.Name == field);
            if (retired is not { Retired: true })
                return Results.NotFound(new { error = "retired_field_not_found" });

            var releases = new List<int>();
            foreach (var release in await applications.ListReleasesAsync(applicationId, context.RequestAborted))
            {
                var pinned = await applications.GetReleaseDefinitionsAsync(applicationId, release.ReleaseNo,
                    DefinitionKind.DataModel, context.RequestAborted);
                foreach (var definition in pinned.Where(pin => pin.Key == entity))
                {
                    if (DataModelDefinition.Parse(definition.Content)
                        .FirstOrDefault(candidate => candidate.Name == field) is { Retired: false })
                        releases.Add(release.ReleaseNo);
                }
            }

            var storage = DataModelDefinition.StorageMode(model!.Value.Definition);
            var liveRows = await ApplicationScope.RunAsync(connectionString, applicationId, null, PartnerScope.Internal,
                async conn =>
                {
                    if (storage == ManagedTables.ManagedStorage)
                    {
                        var target = await ManagedTargetAsync(conn, applicationId, entity, context.RequestAborted);
                        if (target is null)
                            return 0L;
                        await using var count = new NpgsqlCommand(
                            $"SELECT count(*) FROM {ManagedTables.QuoteSchemaName(target.Value.Schema)}." +
                            $"{ManagedTables.QuoteIdentifier(target.Value.Table)} " +
                            $"WHERE application_id = $1 AND {MigrationPlanner.QuoteIdentifier(field)} IS NOT NULL",
                            conn);
                        count.Parameters.AddWithValue(applicationId);
                        return (long)(await count.ExecuteScalarAsync(context.RequestAborted))!;
                    }
                    await using var records = new NpgsqlCommand(
                        "SELECT count(*) FROM records.business_records WHERE application_id = $1 AND entity = $2 AND data ? $3",
                        conn);
                    records.Parameters.AddWithValue(applicationId);
                    records.Parameters.AddWithValue(entity);
                    records.Parameters.AddWithValue(field);
                    return (long)(await records.ExecuteScalarAsync(context.RequestAborted))!;
                });

            if (releases.Count > 0 || liveRows > 0)
                return Results.Conflict(new { error = "field_in_use", releases, records = liveRows });

            if (storage == ManagedTables.ManagedStorage)
            {
                var dropped = await ddl.CleanupAsync(applicationId, entity, field, actorId, context.RequestAborted);
                if (!dropped.Success)
                    return Results.Json(new { error = "ddl_failed", message = dropped.Message ?? dropped.Error },
                        statusCode: StatusCodes.Status502BadGateway);
            }
            else
            {
                await using var scope = await ApplicationScope.BeginAsync(connectionString, "egx_records",
                    applicationId, actorId, PartnerScope.Internal, context.RequestAborted);
                await audit.RecordAsync(scope.Connection, scope.Transaction,
                    new AuditEvent("data_model.retired_field_dropped", actorId.ToString(),
                        new Dictionary<string, string?>
                        {
                            ["applicationId"] = applicationId.ToString(),
                            ["entity"] = entity,
                            ["field"] = field,
                        }), context.RequestAborted);
                await scope.Transaction.CommitAsync(context.RequestAborted);
            }
            return Results.Ok(new CleanupResponse(field, true));
        });

        return app;
    }

    private static async Task<(int Version, string Definition, IReadOnlyList<DataModelField> Fields)?> LatestModelAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT version, definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 ORDER BY version DESC LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var definition = reader.GetString(1);
        return (reader.GetInt32(0), definition, DataModelDefinition.Parse(definition));
    }

    private static async Task<(string Schema, string Table)?> ManagedTargetAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT schema_name, table_name FROM records.managed_tables WHERE application_id = $1 AND entity = $2",
            conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    private static async Task<Dictionary<string, (string Type, int? Precision, int? Scale, int? Length)>> LiveColumnsAsync(
        NpgsqlConnection conn, string schema, string table, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT column_name, data_type, numeric_precision, numeric_scale, character_maximum_length
            FROM information_schema.columns WHERE table_schema = $1 AND table_name = $2
            """, conn);
        cmd.Parameters.AddWithValue(schema);
        cmd.Parameters.AddWithValue(table);
        var columns = new Dictionary<string, (string, int?, int?, int?)>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns[reader.GetString(0)] = (reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4));
        }
        return columns;
    }

    private static IReadOnlyList<DriftDifference> Compare(IReadOnlyList<DataModelField> fields,
        Dictionary<string, (string Type, int? Precision, int? Scale, int? Length)> live)
    {
        var differences = new List<DriftDifference>();
        foreach (var field in fields.Where(field => !field.Retired))
        {
            foreach (var (column, expected) in ExpectedColumns(field))
            {
                if (!live.TryGetValue(column, out var actual))
                {
                    differences.Add(new DriftDifference(column, expected, "missing"));
                    continue;
                }
                var actualText = FormatType(actual);
                if (!Matches(field, expected, actual))
                    differences.Add(new DriftDifference(column, expected, actualText));
            }
        }
        return differences;
    }

    private static IEnumerable<(string Column, string Expected)> ExpectedColumns(DataModelField field)
    {
        switch (field.Type)
        {
            case "localisedText":
                yield return ($"{field.Name}_ar", "text");
                yield return ($"{field.Name}_en", "text");
                break;
            case "attachment":
                yield return ($"{field.Name}_id", "uuid");
                break;
            case "string":
                yield return (field.Name, "text");
                break;
            case "number":
                yield return (field.Name, "numeric");
                break;
            case "decimal":
                yield return (field.Name, $"numeric({field.Precision ?? 28},{field.Scale ?? 0})");
                break;
            case "integer":
                yield return (field.Name, "bigint");
                break;
            case "boolean":
                yield return (field.Name, "boolean");
                break;
            case "date":
                yield return (field.Name, "date");
                break;
            case "datetime":
                yield return (field.Name, "timestamp with time zone");
                break;
        }
    }

    private static bool Matches(DataModelField field, string expected,
        (string Type, int? Precision, int? Scale, int? Length) actual)
    {
        if (field.Type == "decimal")
            return actual.Type == "numeric"
                && actual.Precision == (field.Precision ?? 28) && actual.Scale == (field.Scale ?? 0);
        return expected switch
        {
            "numeric" => actual.Type == "numeric" && actual.Precision is null,
            "text" => actual.Type == "text"
                || (field.MaxLength is { } max && actual.Type == "character varying" && actual.Length == max),
            _ => actual.Type == expected,
        };
    }

    private static string FormatType((string Type, int? Precision, int? Scale, int? Length) column) =>
        column.Type switch
        {
            "numeric" when column.Precision is { } precision =>
                $"numeric({precision},{column.Scale ?? 0})",
            "character varying" when column.Length is { } length => $"character varying({length})",
            _ => column.Type,
        };
}
