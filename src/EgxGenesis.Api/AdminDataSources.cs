using System.Text.Json;
using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.Api;

/// <summary>
/// Data Sources (#246): the Admin registers an integration's mode, production flag, allowed
/// hosts and Secret Reference, tests it, and rotates its credential. Every route is Admin-only
/// (ADR-0015); the secret value never leaves <see cref="ISecretStore"/> into a response, log or
/// audit row.
/// </summary>
public static class AdminDataSources
{
    // The route-level bodies carry applicationId because the module request records do not.
    public sealed record CreateBody(
        Guid ApplicationId, string Key, string Name, string Kind, string Mode, bool IsProduction,
        string? SecretReference, string[]? AllowedHosts, string? Secret, JsonElement? Settings);
    public sealed record UpdateBody(
        Guid ApplicationId, string? Name, string? Mode, bool? IsProduction,
        string? SecretReference, string[]? AllowedHosts, string? Secret, JsonElement? Settings);
    public sealed record TestBody(Guid ApplicationId);

    public static IEndpointRouteBuilder MapDataSourcesEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapPost("/data-sources", async (CreateBody body, HttpContext context,
            IDataSources dataSources, ILoggerFactory loggers) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var settings = body.Settings is { } json ? json.GetRawText() : "{}";
            if (body.ApplicationId == Guid.Empty || !ValidKey(body.Key) || string.IsNullOrWhiteSpace(body.Name)
                || string.IsNullOrWhiteSpace(body.Kind) || body.Mode is not ("read_only" or "read_write")
                || body.Secret is { Length: 0 }
                || (body.Secret is null && string.IsNullOrWhiteSpace(body.SecretReference)))
                return Results.BadRequest(new { error = "invalid_data_source" });

            try
            {
                var created = await dataSources.CreateAsync(body.ApplicationId, actorId,
                    new CreateDataSourceRequest(body.Key, body.Name.Trim(), body.Kind.Trim(), body.Mode,
                        body.IsProduction, body.SecretReference, body.AllowedHosts ?? [], body.Secret, settings),
                    context.RequestAborted);
                return Results.Created($"/api/admin/data-sources/{created.Key}", Response(created));
            }
            catch (InvalidDataSourceSettingsException)
            {
                return Results.BadRequest(new { error = "invalid_data_source" });
            }
            catch (ConnectorKindDisabledException)
            {
                return Results.BadRequest(new { error = "connector_kind_disabled" });
            }
            catch (DataSourceKeyTakenException)
            {
                return Results.Conflict(new { error = "data_source_key_taken" });
            }
            catch (SecretStoreUnavailableException)
            {
                LogUnavailable(loggers, body.ApplicationId, body.Key);
                return Unavailable();
            }
        });

        admin.MapGet("/data-sources", async (Guid applicationId, HttpContext context,
            IDataSources dataSources) =>
        {
            if (applicationId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_data_source" });
            var items = await dataSources.ListAsync(applicationId, context.RequestAborted);
            return Results.Ok(new { items = items.Select(Response) });
        });

        // #468: the connector plugin kinds this Application may use, beside the built-in ones.
        admin.MapGet("/data-sources/kinds", async (Guid applicationId, HttpContext context,
            IConnectorPlugins connectorPlugins) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var items = await connectorPlugins.ListAsync(applicationId, actorId, context.RequestAborted);
            return Results.Ok(new { items });
        });

        admin.MapPatch("/data-sources/{key}", async (string key, UpdateBody body, HttpContext context,
            IDataSources dataSources, ILoggerFactory loggers) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (body.ApplicationId == Guid.Empty
                || (body.Name is not null && string.IsNullOrWhiteSpace(body.Name))
                || (body.SecretReference is not null && string.IsNullOrWhiteSpace(body.SecretReference))
                || body.Secret is { Length: 0 }
                || body.Mode is not (null or "read_only" or "read_write"))
                return Results.BadRequest(new { error = "invalid_data_source" });

            try
            {
                var updated = await dataSources.UpdateAsync(body.ApplicationId, actorId, key,
                    new UpdateDataSourceRequest(body.Name?.Trim(), body.Mode, body.IsProduction,
                        body.SecretReference, body.AllowedHosts, body.Secret,
                        body.Settings?.GetRawText()), context.RequestAborted);
                return updated is null
                    ? Results.NotFound(new { error = "unknown_data_source" })
                    : Results.Ok(Response(updated));
            }
            catch (InvalidDataSourceSettingsException)
            {
                return Results.BadRequest(new { error = "invalid_data_source" });
            }
            catch (ConnectorKindDisabledException)
            {
                return Results.BadRequest(new { error = "connector_kind_disabled" });
            }
            catch (SecretStoreUnavailableException)
            {
                LogUnavailable(loggers, body.ApplicationId, key);
                return Unavailable();
            }
        });

        // A Test run proves the source works before it is used. It refuses a production source
        // before touching the secret, and a read-only source whose account can write.
        admin.MapPost("/data-sources/{key}/test", async (string key, TestBody body, HttpContext context,
            IDataSources dataSources, ISecretStore secrets, IDataSourceProbe probe, ILoggerFactory loggers) =>
        {
            var source = await dataSources.FindAsync(body.ApplicationId, key, context.RequestAborted);
            if (source is null) return Results.NotFound(new { error = "unknown_data_source" });
            if (source.IsProduction) return Results.Conflict(new { error = "production_source" });
            // Only PostgreSQL has a probe (#485): the others say so before the secret is resolved.
            if (source.Kind != DataSourceKinds.Postgres)
                return Results.Conflict(new { error = "test_not_supported" });

            string secret;
            try
            {
                secret = await secrets.ResolveAsync(source.SecretReference, context.RequestAborted);
            }
            catch (SecretStoreUnavailableException)
            {
                // One error naming the Application and source key is the Incident sink's trigger
                // (#95); the secret and the reference never reach the log.
                LogUnavailable(loggers, source.ApplicationId, source.Key);
                return Unavailable();
            }

            var result = await probe.TestAsync(source, secret, context.RequestAborted);
            return result.Outcome switch
            {
                ProbeOutcome.WritesRefused => Results.Ok(new { result = "ok", writesRefused = true }),
                ProbeOutcome.Ok => Results.Ok(new { result = "ok", writesRefused = false }),
                ProbeOutcome.WritableAccount => Results.Conflict(new { error = "writable_account" }),
                ProbeOutcome.Refused => Results.Conflict(new { error = "host_not_allowed" }),
                ProbeOutcome.InvalidSettings => Results.Conflict(new { error = "invalid_settings" }),
                _ => Results.Conflict(new { error = "unreachable" }),
            };
        });

        return app;
    }

    private static object Response(DataSource source) => new
    {
        source.Id, source.ApplicationId, source.Key, source.Name, source.Kind, source.Mode,
        source.IsProduction, source.SecretReference, source.AllowedHosts, source.Settings,
    };

    private static bool ValidKey(string? key) =>
        key is { Length: > 0 and <= 100 }
        && key.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character)
            || character is '-' or '_');

    private static void LogUnavailable(ILoggerFactory loggers, Guid applicationId, string key) =>
        loggers.CreateLogger("EgxGenesis.Api.AdminDataSources").LogError(
            "The secret store is unavailable for Application {ApplicationId}, Data Source {Key}.",
            applicationId, key);

    private static IResult Unavailable() =>
        Results.Json(new { error = "secret_store_unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}
