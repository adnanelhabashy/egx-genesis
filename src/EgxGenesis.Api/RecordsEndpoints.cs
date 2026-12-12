using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Record Store Entities through Records (ADR-0009, ADR-0047, issue #63). Design time: a
/// Reviewer (or the Admin, ADR-0015) publishes an Entity as an immutable Data Model Version.
/// Runtime, on the Application's own subdomain (ADR-0020): Business Records are created and
/// queried through <see cref="IRecords"/> — the only path to Business Records — which
/// validates against the Version and applies field permissions. Constraint violations come
/// back as RFC 9457 validation problems; unwritable fields are rejected; unreadable fields
/// never leave the server.
/// </summary>
public static class RecordsEndpoints
{
    public static IEndpointRouteBuilder MapRecordsEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        // POST, not PUT: every call appends the next immutable Version (ADR-0009), so the
        // operation is deliberately not idempotent.
        app.MapPost("/api/design/applications/{slug}/entities/{entity}",
            async (string slug, string entity, JsonElement body, HttpContext context,
                IApplications applications, IAccess access, IRecords records) =>
            {
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
                if (application is null)
                    return Results.NotFound(new { error = "unknown_application" });
                // Publishing a Data Model Version is a publish act: Reviewer or Admin (ADR-0015).
                if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                    return Results.Forbid();

                int version;
                try
                {
                    version = await records.PublishDataModelAsync(
                        application.Id, actorId, entity, body.GetRawText(), context.RequestAborted);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = "invalid_data_model", message = ex.Message });
                }

                // ADR-0023 / ADR-0015: publishing a Data Model Version is audited.
                await BffEndpoints.RecordAuditAsync(context, context.User, "data_model.published",
                    new Dictionary<string, string?>
                    {
                        ["application"] = application.Slug,
                        ["entity"] = entity,
                        ["version"] = version.ToString(),
                    });
                return Results.Ok(new { entity, version });
            })
            .RequireAuthorization(sessionRequired);

        app.MapPost("/api/records/{entity}",
            async (string entity, JsonElement body, HttpContext context,
                IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                // ADR-0007: the server re-evaluates the active Release's Rules, so hidden
                // fields and calculations never rely on the browser.
                var form = await applications.GetActiveReleaseContentAsync(application.Id, context.RequestAborted);
                var result = await records.CreateAsync(application.Id, actorId, Groups(context), entity,
                    body.GetRawText(), form, context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Created($"/api/records/{entity}/{result.Id}",
                        new { id = result.Id, dataModelVersion = result.DataModelVersion }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.Denied when result.UnwritableFields is { Count: > 0 } fields => Results.Json(
                        new { error = "unwritable_fields", fields }, statusCode: StatusCodes.Status403Forbidden),
                    RecordOutcome.Denied => Results.Forbid(),
                    _ => Results.ValidationProblem(result.Errors!
                        .GroupBy(error => error.Field)
                        .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray())),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapGet("/api/records/{entity}",
            async (string entity, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var result = await records.QueryAsync(application.Id, actorId, Groups(context), entity,
                    context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Ok(result.Records!.Select(record =>
                        new { id = record.Id, dataModelVersion = record.DataModelVersion, data = record.Data })),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    _ => Results.Forbid(),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapGet("/api/records/{entity}/{id:guid}",
            async (string entity, Guid id, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var result = await records.GetAsync(application.Id, actorId, Groups(context), entity, id,
                    context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok when result.Record is { } record => Results.Ok(
                        new { id = record.Id, entity, data = record.Data, revision = record.Revision, dataModelVersion = record.DataModelVersion }),
                    RecordOutcome.NotFound => Results.NotFound(new { error = "record_not_found" }),
                    _ => Results.Forbid(),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapPut("/api/records/{entity}/{id:guid}",
            async (string entity, Guid id, JsonElement body, HttpContext context,
                IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (!body.TryGetProperty("revision", out var revisionElement)
                    || revisionElement.ValueKind != JsonValueKind.Number
                    || !revisionElement.TryGetInt32(out var revision))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["revision"] = ["Required integer."] });
                if (!body.TryGetProperty("data", out var data))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["data"] = ["Required object."] });

                var form = await applications.GetActiveReleaseContentAsync(application.Id, context.RequestAborted);
                var model = await applications.GetActiveDefinitionAsync(
                    application.Id, DefinitionKind.DataModel, entity, context.RequestAborted);
                var result = await records.UpdateAsync(application.Id, actorId, Groups(context), entity, id,
                    revision, data.GetRawText(), model?.Version ?? 0, form, cancellationToken: context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Ok(new { revision = result.Record!.Revision }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.NotFound => Results.NotFound(new { error = "record_not_found" }),
                    RecordOutcome.StaleRevision => Results.Json(
                        new { title = "stale_revision", status = 409, error = "stale_revision", currentRevision = result.CurrentRevision },
                        contentType: "application/problem+json", statusCode: StatusCodes.Status409Conflict),
                    RecordOutcome.Denied when result.UnwritableFields is { Count: > 0 } fields => Results.Json(
                        new { title = "unwritable_fields", status = 403, error = "unwritable_fields", fields },
                        contentType: "application/problem+json", statusCode: StatusCodes.Status403Forbidden),
                    RecordOutcome.Denied => Results.Forbid(),
                    _ => Results.ValidationProblem(result.Errors!
                        .GroupBy(error => error.Field)
                        .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray())),
                };
            })
            .RequireAuthorization(sessionRequired);

        return app;
    }

    // Runtime records APIs live on the Application's own subdomain (ADR-0020); the host
    // middleware already rejected unregistered slugs, so the platform domain itself is the
    // only host without an Application here.
    private static async Task<ApplicationInfo?> RuntimeApplicationAsync(
        HttpContext context, IApplications applications)
    {
        var slug = ApplicationHost.SlugOf(context);
        return slug is null ? null : await applications.FindBySlugAsync(slug, context.RequestAborted);
    }

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}
