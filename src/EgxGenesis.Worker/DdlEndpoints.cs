using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Npgsql;

namespace EgxGenesis.Worker;

// #98: the only DDL surface. It accepts a Data Model definition, never SQL: ManagedTables
// validates every identifier and generates the statements. Only the platform-internal
// Service Identity may call it, and only the worker holds Platform:DdlConnectionString.
internal static class DdlEndpoints
{
    private static readonly string[] RequestKeys = ["applicationId", "entityKey", "dataModelVersion", "definition"];
    private static readonly string[] ViewRequestKeys = ["applicationId", "releaseNo", "viewName", "sql"];

    public static void MapDdlEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/ddl", HandleAsync)
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);
        app.MapPost("/internal/ddl/plan", HandlePlanAsync)
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);
        app.MapPost("/internal/ddl/cleanup", HandleCleanupAsync)
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);
        app.MapPost("/internal/ddl/views", HandleViewAsync)
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);
    }

    // #99: drops a Retired Field's column and appends its audit row in one egx_ddl transaction.
    private static async Task<IResult> HandleCleanupAsync(HttpContext context, IConfiguration configuration)
    {
        if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
            return refused;

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_identifier", message = "The cleanup request is not valid JSON." });
        }
        using (document)
        {
            var root = document.RootElement;
            string[] keys = ["applicationId", "entityKey", "field", "actorId"];
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Any(p => !keys.Contains(p.Name, StringComparer.Ordinal))
                || !root.TryGetProperty("applicationId", out var appElement)
                || !Guid.TryParse(appElement.GetString(), out var applicationId)
                || !root.TryGetProperty("entityKey", out var entityElement)
                || entityElement.GetString() is not { } entityKey
                || !root.TryGetProperty("field", out var fieldElement)
                || fieldElement.GetString() is not { } field
                || !root.TryGetProperty("actorId", out var actorElement)
                || !Guid.TryParse(actorElement.GetString(), out var actorId))
                return Results.BadRequest(new { error = "invalid_identifier", message = "Invalid cleanup request." });
            try
            {
                MigrationPlanner.QuoteIdentifier(entityKey);
                MigrationPlanner.QuoteIdentifier(field);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = "invalid_identifier", message = exception.Message });
            }

            var application = await context.RequestServices.GetRequiredService<IApplications>()
                .GetAsync(applicationId, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            var connectionString = configuration["Platform:DdlConnectionString"];
            if (string.IsNullOrWhiteSpace(connectionString))
                return Results.Json(new { error = "ddl_unavailable" }, statusCode: StatusCodes.Status502BadGateway);

            var table = $"{ManagedTables.QuoteSchemaName(ManagedTables.SchemaName(application.Slug))}." +
                        ManagedTables.QuoteIdentifier(entityKey);
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(context.RequestAborted);
                await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted);
                await using (var setup = new NpgsqlCommand(
                    $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", connection, transaction))
                    await setup.ExecuteNonQueryAsync(context.RequestAborted);
                await using (var declare = new NpgsqlCommand(
                    "SELECT set_config('app.application_id', $1, true)", connection, transaction))
                {
                    declare.Parameters.AddWithValue(applicationId.ToString());
                    await declare.ExecuteNonQueryAsync(context.RequestAborted);
                }
                await using (var drop = new NpgsqlCommand(
                    $"ALTER TABLE {table} DROP COLUMN {MigrationPlanner.QuoteIdentifier(field)}", connection, transaction))
                    await drop.ExecuteNonQueryAsync(context.RequestAborted);
                await using (var audit = new NpgsqlCommand(
                    """
                    SELECT audit.append('data_model.retired_field_dropped', $1,
                        jsonb_build_object('applicationId', $2::text, 'entity', $3::text, 'field', $4::text))
                    """, connection, transaction))
                {
                    audit.Parameters.AddWithValue(actorId.ToString());
                    audit.Parameters.AddWithValue(applicationId.ToString());
                    audit.Parameters.AddWithValue(entityKey);
                    audit.Parameters.AddWithValue(field);
                    await audit.ExecuteScalarAsync(context.RequestAborted);
                }
                await transaction.CommitAsync(context.RequestAborted);
            }
            catch (PostgresException exception)
            {
                return Results.Json(new { error = "ddl_failed", message = exception.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Ok(new { status = "ok" });
        }
    }

    // #99: the API sends the previous and next Data Model definitions (never SQL); the worker
    // plans the ADR-0018 diff and runs it as egx_ddl with journal/resume.
    private static async Task<IResult> HandlePlanAsync(HttpContext context, IConfiguration configuration)
    {
        if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
            return refused;

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_identifier", message = "The plan request is not valid JSON." });
        }
        using (document)
        {
            var root = document.RootElement;
            string[] keys = ["applicationId", "entityKey", "dataModelVersion", "definition", "previousDefinition"];
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Any(p => !keys.Contains(p.Name, StringComparer.Ordinal))
                || !root.TryGetProperty("applicationId", out var appElement)
                || !Guid.TryParse(appElement.GetString(), out var applicationId)
                || !root.TryGetProperty("entityKey", out var entityElement)
                || entityElement.GetString() is not { } entityKey
                || !root.TryGetProperty("dataModelVersion", out var versionElement)
                || !versionElement.TryGetInt32(out var dataModelVersion) || dataModelVersion <= 0
                || !root.TryGetProperty("definition", out var definitionElement)
                || definitionElement.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("previousDefinition", out var previousElement)
                || previousElement.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "invalid_identifier", message = "Invalid plan request." });

            var definition = definitionElement.GetRawText();
            var previous = previousElement.GetRawText();
            if (ManagedTables.ValidateDefinition(entityKey, definition) is { } invalid)
                return Results.BadRequest(new { error = invalid.Code, message = invalid.Message });
            if (DataModelDefinition.Validate(previous).FirstOrDefault() is { } previousError)
                return Results.BadRequest(new { error = "invalid_type", message = previousError.Message });

            var application = await context.RequestServices.GetRequiredService<IApplications>()
                .GetAsync(applicationId, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (ManagedTables.ValidateSlug(application.Slug) is { } slugError)
                return Results.BadRequest(new { error = slugError.Code, message = slugError.Message });
            var connectionString = configuration["Platform:DdlConnectionString"];
            if (string.IsNullOrWhiteSpace(connectionString))
                return Results.Json(new { error = "ddl_unavailable" }, statusCode: StatusCodes.Status502BadGateway);

            var table = DataModelDefinition.StorageMode(definition) == ManagedTables.ManagedStorage
                ? $"{ManagedTables.SchemaName(application.Slug)}.{entityKey}"
                : "records.business_records";
            try
            {
                var steps = MigrationPlanner.Plan(table, previous, definition);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(context.RequestAborted);
                await EgxGenesis.Modules.Records.MigrationRunner.ExecutePlanAsync(connection, applicationId,
                    entityKey, dataModelVersion, steps, context.RequestAborted);
            }
            catch (AllowlistViolationException exception)
            {
                return Results.BadRequest(new { error = "invalid_data_model_change", message = exception.Message });
            }
            catch (PostgresException exception)
            {
                return Results.Json(new { error = "ddl_failed", message = exception.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Ok(new { status = "ok" });
        }
    }

    // #117: Reporting Views are generated by ReportingViews; the worker executes only the
    // derived view's CREATE OR REPLACE / DROP as egx_ddl and grants egx_reporting SELECT.
    private static async Task<IResult> HandleViewAsync(HttpContext context, IConfiguration configuration)
    {
        if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
            return refused;

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_view", message = "The view request is not valid JSON." });
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "invalid_view", message = "The view request must be an object." });
            foreach (var property in root.EnumerateObject())
                if (!ViewRequestKeys.Contains(property.Name, StringComparer.Ordinal))
                    return Results.BadRequest(new { error = "invalid_view", message = $"Unknown property \"{property.Name}\"." });
            if (!root.TryGetProperty("applicationId", out var appElement)
                || appElement.ValueKind != JsonValueKind.String
                || !Guid.TryParse(appElement.GetString(), out var applicationId)
                || !root.TryGetProperty("releaseNo", out var releaseElement)
                || releaseElement.ValueKind != JsonValueKind.Number
                || !releaseElement.TryGetInt32(out var releaseNo)
                || releaseNo <= 0
                || !root.TryGetProperty("viewName", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String
                || nameElement.GetString() is not { } viewName
                || !IsDerivedViewName(applicationId, releaseNo, viewName)
                || !root.TryGetProperty("sql", out var sqlElement)
                || sqlElement.ValueKind != JsonValueKind.String
                || sqlElement.GetString() is not { } sql)
                return Results.BadRequest(new { error = "invalid_view", message = "Invalid view request." });

            var qualified = $"reports.{ManagedTables.QuoteIdentifier(viewName)}";
            var dropSql = $"DROP VIEW IF EXISTS {qualified}";
            var createPrefix = $"CREATE OR REPLACE VIEW {qualified} WITH (security_barrier = true) AS SELECT ";
            if (sql != dropSql && (!sql.StartsWith(createPrefix, StringComparison.Ordinal)
                || sql.Contains(';') || sql.Contains("security_invoker", StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "invalid_view", message = "The SQL is not a Reporting View statement." });

            var connectionString = configuration["Platform:DdlConnectionString"];
            if (string.IsNullOrWhiteSpace(connectionString))
                return Results.Json(
                    new { error = "ddl_unavailable", message = "Platform:DdlConnectionString is not configured." },
                    statusCode: StatusCodes.Status502BadGateway);

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(context.RequestAborted);
                await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted);
                foreach (var statement in sql == dropSql
                             ? new[] { sql }
                             : new[]
                             {
                                 sql,
                                 $"REVOKE ALL ON {qualified} FROM PUBLIC",
                                 $"GRANT SELECT ON {qualified} TO egx_reporting",
                                 "GRANT USAGE ON SCHEMA reports TO egx_reporting",
                             })
                {
                    await using var cmd = new NpgsqlCommand(statement, connection, transaction);
                    await cmd.ExecuteNonQueryAsync(context.RequestAborted);
                }
                await transaction.CommitAsync(context.RequestAborted);
            }
            catch (PostgresException exception)
            {
                return Results.Json(new { error = "ddl_failed", message = exception.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            return Results.Ok(new { status = "ok" });
        }
    }

    private static bool IsDerivedViewName(Guid applicationId, int releaseNo, string viewName)
    {
        var prefix = ReportingViews.ViewNamePrefix(applicationId, releaseNo);
        return viewName.Length == prefix.Length + 12
            && viewName.StartsWith(prefix, StringComparison.Ordinal)
            && viewName[^12..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    private static async Task<IResult> HandleAsync(HttpContext context, IConfiguration configuration)
    {
        if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
            return refused;

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_identifier", message = "The DDL request is not valid JSON." });
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "invalid_identifier", message = "The DDL request must be a JSON object." });
            foreach (var property in root.EnumerateObject())
                if (!RequestKeys.Contains(property.Name, StringComparer.Ordinal))
                    return Results.BadRequest(new
                    {
                        error = "invalid_identifier",
                        message = "The DDL route accepts only applicationId, entityKey, dataModelVersion and definition; raw SQL is not accepted.",
                    });
            if (!root.TryGetProperty("applicationId", out var applicationElement)
                || applicationElement.ValueKind != JsonValueKind.String
                || !Guid.TryParse(applicationElement.GetString(), out var applicationId)
                || !root.TryGetProperty("entityKey", out var entityElement)
                || entityElement.ValueKind != JsonValueKind.String
                || entityElement.GetString() is not { } entityKey
                || !root.TryGetProperty("dataModelVersion", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out var dataModelVersion)
                || dataModelVersion <= 0
                || !root.TryGetProperty("definition", out var definitionElement)
                || definitionElement.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new
                {
                    error = "invalid_identifier",
                    message = "The DDL request needs applicationId, entityKey, dataModelVersion and an object definition.",
                });

            var definition = definitionElement.GetRawText();
            if (ManagedTables.ValidateDefinition(entityKey, definition) is { } invalid)
                return Results.BadRequest(new { error = invalid.Code, message = invalid.Message });

            var applications = context.RequestServices.GetRequiredService<IApplications>();
            var application = await applications.GetAsync(applicationId, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (ManagedTables.ValidateSlug(application.Slug) is { } slugError)
                return Results.BadRequest(new { error = slugError.Code, message = slugError.Message });

            var connectionString = configuration["Platform:DdlConnectionString"];
            if (string.IsNullOrWhiteSpace(connectionString))
                return Results.Json(
                    new { error = "ddl_unavailable", message = "Platform:DdlConnectionString is not configured." },
                    statusCode: StatusCodes.Status502BadGateway);

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(context.RequestAborted);
                await ManagedTables.CreateAsync(connection, applicationId, application.Slug, entityKey,
                    dataModelVersion, definition, context.RequestAborted);
            }
            catch (NotAdditiveException exception)
            {
                return Results.Conflict(new { error = "not_additive", message = exception.Message });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = "invalid_identifier", message = exception.Message });
            }

            return Results.Ok(new
            {
                applicationId,
                entityKey,
                dataModelVersion,
                schema = ManagedTables.SchemaName(application.Slug),
                table = entityKey,
            });
        }
    }
}
