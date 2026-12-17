using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Record Store Entities through Records (ADR-0009, ADR-0047, issue #63). Runtime, on the
/// Application's own subdomain (ADR-0020): Business Records are created and queried through
/// <see cref="IRecords"/> — the only path to Business Records — which validates against the
/// active Release's pinned Data Model Version and applies field permissions. Constraint
/// violations come back as RFC 9457 validation problems; unwritable fields are rejected;
/// unreadable fields never leave the server. Publishing a Data Model is a Release Publish.
/// </summary>
public static class RecordsEndpoints
{
    public sealed record WithdrawRequest(string? Reason);

    public static IEndpointRouteBuilder MapRecordsEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapPost("/api/records/{entity}",
            async (string entity, JsonElement body, HttpContext context,
                IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                // ADR-0006/#211: the active Release pins the Data Model Version the write is
                // validated against; there is no published entity without a Release.
                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                // ADR-0007: the server re-evaluates the active Release's Rules, so hidden
                // fields and calculations never rely on the browser.
                var form = await PinnedFormContentAsync(applications, application.Id, entity, context.RequestAborted);
                var result = await records.CreateAsync(application.Id, actorId, Groups(context), entity,
                    model.Version, body.GetRawText(), form, cancellationToken: context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Created($"/api/records/{entity}/{result.Id}",
                        new { id = result.Id, dataModelVersion = result.DataModelVersion }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.Denied when result.UnwritableFields is { Count: > 0 } fields => Results.Json(
                        new { error = "unwritable_fields", fields }, statusCode: StatusCodes.Status403Forbidden),
                    RecordOutcome.Denied => Results.Forbid(),
                    RecordOutcome.PartnerOwnerNotSettable => Results.BadRequest(new { error = "partner_owner_not_settable" }),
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

                // ADR-0006/#211: reads use the same Release-pinned Version as writes.
                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                var result = await records.QueryAsync(application.Id, actorId, Groups(context), entity,
                    model.Version, new RecordQuery(), context.RequestAborted);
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
                IApplications applications, IRecords records, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                // #176: a record a Workflow owns changes only through a Human Task step, a
                // Step Endpoint or an Endpoint — while the instance runs and after it ends.
                if (await workflows.HasOpenTaskForRecordAsync(application.Id, id, actorId,
                        context.RequestAborted))
                    return Results.Conflict(new { error = "record_in_workflow" });
                if (!body.TryGetProperty("revision", out var revisionElement)
                    || revisionElement.ValueKind != JsonValueKind.Number
                    || !revisionElement.TryGetInt32(out var revision))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["revision"] = ["Required integer."] });
                if (!body.TryGetProperty("data", out var data))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["data"] = ["Required object."] });

                // ADR-0006/#211: updates validate against the Release-pinned Version and Form.
                var model = await applications.GetActiveDefinitionAsync(
                    application.Id, DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });
                var form = await PinnedFormContentAsync(applications, application.Id, entity, context.RequestAborted);
                var result = await records.UpdateAsync(application.Id, actorId, Groups(context), entity, id,
                    revision, data.GetRawText(), model.Version, form, cancellationToken: context.RequestAborted);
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
                    RecordOutcome.PartnerOwnerNotSettable => Results.BadRequest(new { error = "partner_owner_not_settable" }),
                    _ => Results.ValidationProblem(result.Errors!
                        .GroupBy(error => error.Field)
                        .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray())),
                };
            })
            .RequireAuthorization(sessionRequired);

        // #80: one frozen Form Submission and its Receipt. The submitter or a caller who
        // may read the Business Record gets it; another Partner, an unreadable record or a
        // missing number is the same 404.
        app.MapGet("/api/records/{entity}/{id:guid}/submissions/{submissionNo:int}",
            async (string entity, Guid id, int submissionNo, HttpContext context,
                IApplications applications, ISubmissions submissions, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                var receipt = await submissions.GetAsync(application.Id, actorId, Groups(context), entity, id,
                    submissionNo, context.RequestAborted);
                if (receipt is null)
                    return Results.NotFound(new { error = "submission_not_found" });
                if (receipt.HumanTaskId is { } stepId)
                    receipt = receipt.WithoutFields(await workflows.StepHiddenFieldsAsync(application.Id,
                        stepId, context.RequestAborted));
                return Results.Ok(receipt);
            })
            .RequireAuthorization(sessionRequired);

        // #74, ADR-0054: the requester withdraws their own run; audited. Once a Submission
        // Point has frozen a Submission, withdrawing is refused (#80).
        app.MapPost("/api/runtime/records/{entity}/{id:guid}/withdraw",
            async (string entity, Guid id, WithdrawRequest? body, HttpContext context,
                IApplications applications, ISubmissions submissions, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (await submissions.HasSubmissionsAsync(application.Id, actorId, Groups(context), id,
                        context.RequestAborted))
                    return Results.Json(new { error = "withdraw_after_submission" },
                        statusCode: StatusCodes.Status409Conflict);
                var outcome = await workflows.WithdrawAsync(application.Id, actorId, entity, id,
                    body?.Reason?.Trim() ?? "", context.RequestAborted);
                return outcome switch
                {
                    // Unknown record and another caller's run are indistinguishable.
                    InstanceActionOutcome.Withdrawn => Results.Json(new { state = "withdrawn" },
                        statusCode: StatusCodes.Status202Accepted),
                    _ => Results.NotFound(new { error = "record_not_found" }),
                };
            })
            .RequireAuthorization(sessionRequired);

        return app;
    }

    // Runtime records APIs live on the Application's own subdomain (ADR-0020); the host
    // middleware already rejected unregistered slugs, so the platform domain itself is the
    // only host without an Application here.
    internal static async Task<ApplicationInfo?> RuntimeApplicationAsync(
        HttpContext context, IApplications applications)
    {
        var slug = ApplicationHost.SlugOf(context);
        return slug is null ? null : await applications.FindBySlugAsync(slug, context.RequestAborted);
    }

    // ADR-0007/#211: only the active Release's pinned Form bound to this Entity applies;
    // another Entity's Form must never filter this payload.
    private static async Task<string?> PinnedFormContentAsync(
        IApplications applications, Guid applicationId, string entity, CancellationToken cancellationToken) =>
        (await applications.GetActiveDefinitionsAsync(applicationId, DefinitionKind.Form, cancellationToken))
        .FirstOrDefault(definition => string.Equals(
            FormioSchema.Binding(definition.Content).Entity, entity, StringComparison.Ordinal))
        ?.Content;

    internal static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}
