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

    public static void MapDdlEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/ddl", HandleAsync)
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);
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
