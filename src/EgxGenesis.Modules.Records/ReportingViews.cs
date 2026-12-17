using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public enum ReportingViewOutcome { Ok, UnknownView, Denied, InvalidDefinition, DdlFailed }

public sealed record ReportingViewResult(ReportingViewOutcome Outcome, string? ViewName = null,
    IReadOnlyList<string>? Columns = null);

public sealed record ReportingViewDdlRequest(Guid ApplicationId, int ReleaseNo, string ViewName, string Sql);

public interface IReportingViews
{
    Task<ReportingViewResult> CreateAsync(Guid applicationId, Guid actorId, int releaseNo,
        string key, string definition, CancellationToken cancellationToken = default);

    Task<ReportingViewResult> ResolveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, CancellationToken cancellationToken = default);

    Task<ReportingViewResult> RemoveAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default);
}

public sealed record ReportingViewValidationError(string Code, string Message);

public sealed class ReportingViewValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class ReportingViews(
    Func<string> connectionString,
    IAccess access,
    Func<ReportingViewDdlRequest, CancellationToken, Task<bool>> sendDdl) : IReportingViews
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public static string ViewNamePrefix(Guid applicationId, int releaseNo) => $"v_{applicationId:N}_{releaseNo}_";

    public static string ViewName(Guid applicationId, int releaseNo, string entity, string role)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{entity}|{role}")))
            .ToLowerInvariant()[..12];
        return $"{ViewNamePrefix(applicationId, releaseNo)}{hash}";
    }

    public async Task<ReportingViewResult> CreateAsync(Guid applicationId, Guid actorId, int releaseNo,
        string key, string definition, CancellationToken cancellationToken = default)
    {
        if (ReportingViewDefinition.Validate(definition, out var view) is not null)
            return new ReportingViewResult(ReportingViewOutcome.InvalidDefinition);

        var readable = new HashSet<string>(await access.ReadableFieldsAsync(
            applicationId, view!.Role, view.Entity, cancellationToken), StringComparer.Ordinal);
        var columns = view.Fields.Where(readable.Contains).ToArray();
        var viewName = ViewName(applicationId, releaseNo, view.Entity, view.Role);
        var quotedView = ManagedTables.QuoteIdentifier(viewName);

        string sql;
        await using (var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_records",
                         applicationId, null, PartnerScope.Internal, cancellationToken))
        {
            string? managedSchema = null, managedTable = null;
            await using (var target = new NpgsqlCommand(
                "SELECT schema_name, table_name FROM records.managed_tables WHERE application_id = $1 AND entity = $2",
                scope.Connection, scope.Transaction))
            {
                target.Parameters.AddWithValue(applicationId);
                target.Parameters.AddWithValue(view.Entity);
                await using var reader = await target.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                    (managedSchema, managedTable) = (reader.GetString(0), reader.GetString(1));
            }

            // Validated identifiers contain no quote characters, so "..." and '...' are exact
            // format('%I') / format('%L') quoting; Creator text never reaches the view name.
            if (managedSchema is not null && managedTable is not null)
            {
                var managedColumns = await ManagedFieldColumnsAsync(scope, applicationId, view.Entity, columns,
                    cancellationToken);
                var selectList = string.Join(", ", new[] { "id", "data_model_version" }.Concat(
                    managedColumns.Select(ManagedTables.QuoteIdentifier)));
                sql = $"CREATE OR REPLACE VIEW reports.{quotedView} WITH (security_barrier = true) AS " +
                      $"SELECT {selectList} FROM {ManagedTables.QuoteSchemaName(managedSchema)}." +
                      $"{ManagedTables.QuoteIdentifier(managedTable)} " +
                      $"WHERE application_id = {Literal(applicationId.ToString())}";
            }
            else
            {
                var selectList = string.Join(", ", new[] { "id", "data_model_version" }.Concat(
                    columns.Select(field => $"data->>{Literal(field)} AS {ManagedTables.QuoteIdentifier(field)}")));
                sql = $"CREATE OR REPLACE VIEW reports.{quotedView} WITH (security_barrier = true) AS " +
                      $"SELECT {selectList} FROM records.business_records " +
                      $"WHERE application_id = {Literal(applicationId.ToString())} AND entity = {Literal(view.Entity)}";
            }
        }

        if (!await sendDdl(new ReportingViewDdlRequest(applicationId, releaseNo, viewName, sql), cancellationToken))
            return new ReportingViewResult(ReportingViewOutcome.DdlFailed);

        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            // egx_records has SELECT, INSERT, DELETE (no UPDATE): replace in one transaction.
            await using (var clear = new NpgsqlCommand(
                "DELETE FROM records.reporting_views WHERE application_id = $1 AND release_no = $2 " +
                "AND entity = $3 AND role_name = $4", conn))
            {
                clear.Parameters.AddWithValue(applicationId);
                clear.Parameters.AddWithValue(releaseNo);
                clear.Parameters.AddWithValue(view.Entity);
                clear.Parameters.AddWithValue(view.Role);
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO records.reporting_views
                    (application_id, release_no, definition_key, entity, role_name, view_name, columns)
                VALUES ($1, $2, $3, $4, $5, $6, $7)
                """, conn);
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(releaseNo);
            insert.Parameters.AddWithValue(key);
            insert.Parameters.AddWithValue(view.Entity);
            insert.Parameters.AddWithValue(view.Role);
            insert.Parameters.AddWithValue(viewName);
            insert.Parameters.AddWithValue(columns);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }, groups: null);
        return new ReportingViewResult(ReportingViewOutcome.Ok, viewName, columns);
    }

    public async Task<ReportingViewResult> ResolveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, CancellationToken cancellationToken = default)
    {
        var row = await ApplicationScope.RunAsync<(string ViewName, string[] Columns, string Role)?>(
            ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT view_name, columns, role_name FROM records.reporting_views
                    WHERE application_id = $1 AND definition_key = $2
                      AND release_no = (SELECT max(release_no) FROM records.reporting_views
                                        WHERE application_id = $1)
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(key);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return null;
                return (ViewName: reader.GetString(0),
                    Columns: (string[])reader.GetValue(1), Role: reader.GetString(2));
            });
        if (row is null)
            return new ReportingViewResult(ReportingViewOutcome.UnknownView);
        if (!await access.HasRoleAsync(applicationId, actorId, groups, row.Value.Role, cancellationToken))
            return new ReportingViewResult(ReportingViewOutcome.Denied);
        return new ReportingViewResult(ReportingViewOutcome.Ok, row.Value.ViewName, row.Value.Columns);
    }

    public async Task<ReportingViewResult> RemoveAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default)
    {
        var viewNames = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                var names = new List<string>();
                await using (var select = new NpgsqlCommand(
                    "SELECT view_name FROM records.reporting_views WHERE application_id = $1 AND release_no = $2", conn))
                {
                    select.Parameters.AddWithValue(applicationId);
                    select.Parameters.AddWithValue(releaseNo);
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        names.Add(reader.GetString(0));
                }
                foreach (var name in names)
                {
                    if (!await sendDdl(new ReportingViewDdlRequest(applicationId, releaseNo, name,
                            $"DROP VIEW IF EXISTS reports.{ManagedTables.QuoteIdentifier(name)}"), cancellationToken))
                        return (List<string>?)null;
                }
                await using var delete = new NpgsqlCommand(
                    "DELETE FROM records.reporting_views WHERE application_id = $1 AND release_no = $2", conn);
                delete.Parameters.AddWithValue(applicationId);
                delete.Parameters.AddWithValue(releaseNo);
                await delete.ExecuteNonQueryAsync(cancellationToken);
                return names;
            });
        return viewNames is null
            ? new ReportingViewResult(ReportingViewOutcome.DdlFailed)
            : new ReportingViewResult(ReportingViewOutcome.Ok);
    }

    private static async Task<IReadOnlyList<string>> ManagedFieldColumnsAsync(
        ApplicationTransaction scope, Guid applicationId, string entity, IReadOnlyList<string> fields,
        CancellationToken cancellationToken)
    {
        string? modelJson = null;
        await using (var model = new NpgsqlCommand(
            "SELECT definition::text FROM records.data_model_versions WHERE application_id = $1 AND entity = $2 " +
            "ORDER BY version DESC LIMIT 1", scope.Connection, scope.Transaction))
        {
            model.Parameters.AddWithValue(applicationId);
            model.Parameters.AddWithValue(entity);
            modelJson = await model.ExecuteScalarAsync(cancellationToken) as string;
        }
        var types = modelJson is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : DataModelDefinition.Parse(modelJson).ToDictionary(field => field.Name, field => field.Type,
                StringComparer.Ordinal);
        var columns = new List<string>();
        foreach (var field in fields)
        {
            if (types.GetValueOrDefault(field) == "localisedText")
                columns.AddRange([$"{field}_ar", $"{field}_en"]);
            else if (types.GetValueOrDefault(field) == "attachment")
                columns.Add($"{field}_id");
            else
                columns.Add(field);
        }
        return columns;
    }

    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}

public sealed record ReportingViewDefinition(string Entity, string Role, IReadOnlyList<string> Fields)
{
    private static readonly Regex Identifier = new("^[A-Za-z][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly string[] ReservedFields = ["id", "data_model_version"];
    private static readonly string[] AllowedKeys = ["entity", "role", "fields"];

    public static ReportingViewValidationError? Validate(string content, out ReportingViewDefinition? definition)
    {
        definition = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return new("reporting_view_invalid_field", "The Reporting View is not valid JSON.");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new("reporting_view_invalid_field", "A Reporting View is an object with entity, role and fields.");
            foreach (var property in root.EnumerateObject())
                if (!AllowedKeys.Contains(property.Name, StringComparer.Ordinal))
                    return new("reporting_view_definition_has_sql",
                        $"Unknown Reporting View property \"{property.Name}\"; SQL and raw view names are not accepted.");
            if (!TryString(root, "entity", out var entity) || !Identifier.IsMatch(entity))
                return new("reporting_view_invalid_field", "entity must match ^[A-Za-z][A-Za-z0-9_]{0,62}$.");
            if (!TryString(root, "role", out var role) || !Identifier.IsMatch(role))
                return new("reporting_view_invalid_field", "role must match ^[A-Za-z][A-Za-z0-9_]{0,62}$.");
            if (!root.TryGetProperty("fields", out var fieldsElement) || fieldsElement.ValueKind != JsonValueKind.Array)
                return new("reporting_view_invalid_field", "fields must be an array of field names.");
            var fields = new List<string>();
            foreach (var item in fieldsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } field
                    || !Identifier.IsMatch(field) || ReservedFields.Contains(field, StringComparer.Ordinal))
                    return new("reporting_view_invalid_field", "Every field must be a safe, non-reserved field name.");
                if (!fields.Contains(field, StringComparer.Ordinal))
                    fields.Add(field);
            }
            definition = new ReportingViewDefinition(entity, role, fields);
            return null;
        }
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? "";
        return true;
    }
}
