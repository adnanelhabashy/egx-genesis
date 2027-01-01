using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Records;
using EgxGenesis.Pages;
using EgxGenesis.Plugins;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Design-time Release operations (ADR-0006, issue #61). A Creator saves Drafts; a Reviewer
/// (or the platform-wide Admin, ADR-0015) Publishes them and rolls Releases back. Every
/// Publish and Rollback refreshes the hosts (ADR-0045) and lands in the tamper-evident audit
/// (ADR-0023). Authorization is deny by default: the Membership's per-Application design-time
/// roles, checked server-side on every call.
/// </summary>
public static class ReleaseEndpoints
{
    public sealed record DraftRequest(string Content);
    public sealed record DefinitionPutRequest(string Content, int? ExpectedRevision);
    public sealed record ReviewReturnRequest(string Kind, string Key, string Note);
    public sealed record RollbackRequest(int ReleaseNo, string Reason);
    public sealed record RefreshRequest(Guid ApplicationId, int ReleaseNo);

    public static IEndpointRouteBuilder MapReleaseEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var design = app.MapGroup("/api/design/applications/{slug}").RequireAuthorization(sessionRequired);

        // The Studio's Application picker (#214, ADR-0015): Admin sees every Application;
        // everyone else sees only where they hold Creator or Reviewer Membership.
        app.MapGet("/api/design/applications", async (HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var visible = new List<object>();
            var activeReleases = await applications.GetActiveReleasesAsync(context.RequestAborted);
            foreach (var application in (await applications.ListAsync(context.RequestAborted))
                         .OrderBy(application => application.Name, StringComparer.Ordinal))
            {
                if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId,
                        membership => membership.Creator || membership.Reviewer))
                    continue;
                var membership = await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted);
                // An Admin who also holds a plain Membership is still an Admin (checkpoint 3 C3).
                var isAdmin = membership is null || DesignTimeAuthorization.IsAdmin(context.User);
                string[] roles = new[]
                    {
                        membership?.Creator == true ? "creator" : null,
                        membership?.Reviewer == true ? "reviewer" : null,
                        isAdmin ? "admin" : null,
                    }.OfType<string>().ToArray();
                visible.Add(new
                {
                    id = application.Id,
                    slug = application.Slug,
                    name = application.Name,
                    roles,
                    apiMajor = application.ApiMajor,
                    hasActiveRelease = activeReleases.ContainsKey(application.Id),
                });
            }
            return Results.Ok(new { applications = visible });
        }).RequireAuthorization(sessionRequired);

        design.MapPut("/draft", async (string slug, DraftRequest body, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (string.IsNullOrWhiteSpace(body.Content))
                return Results.BadRequest(new { error = "empty_draft", message = "A Draft needs content." });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Creator))
                return Results.Forbid();

            var current = await applications.GetDraftAsync(application.Id,
                new DefinitionKey(DefinitionKind.Form, "main"), context.RequestAborted);
            try
            {
                await applications.SaveDraftAsync(application.Id, actorId, DefinitionKind.Form, "main",
                    body.Content, current?.Revision ?? 0, context.RequestAborted);
            }
            catch (RevisionConflictException)
            {
                return Results.Conflict(new { error = "stale_revision" });
            }
            return Results.NoContent();
        });

        design.MapGet("/draft", async (string slug, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId,
                    m => m.Creator || m.Reviewer))
                return Results.Forbid();

            var draft = await applications.GetDraftAsync(application.Id,
                new DefinitionKey(DefinitionKind.Form, "main"), context.RequestAborted);
            return draft is null
                ? Results.NotFound(new { error = "no_draft" })
                : Results.Ok(new { content = draft.Content });
        });

        // #238: the Studio palette offers only the Form component plugins this Application
        // has enabled; the same Creator/Reviewer authority as the Draft it edits.
        design.MapGet("/plugins", async (string slug, string? kind, HttpContext context,
            IApplications applications, IAccess access, FormComponentAdapter components) =>
        {
            var (application, _, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null)
                return failure;
            if (!string.Equals(kind, nameof(PluginKind.FormComponent), StringComparison.Ordinal))
                return Results.BadRequest(new { error = "invalid_plugin_kind" });
            var keys = await components.EnabledComponentsAsync(application.Id, context.RequestAborted);
            return Results.Ok(new { keys = keys.OrderBy(key => key, StringComparer.Ordinal).ToArray() });
        });

        // Per-Definition Drafts (#209, ADR-0006): an Application holds several Forms, models,
        // workflows and role sets, each addressed by kind and a stable key, with an optimistic
        // revision so two Creators cannot silently overwrite each other. Creators save and
        // discard; Creators and Reviewers read. /draft above aliases Form/main for the Studio.
        design.MapGet("/definitions", async (string slug, string? kind, HttpContext context,
            IApplications applications, IDefinitions definitions, IAccess access) =>
        {
            var (application, _, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null)
                return failure;
            DefinitionKind? filter = null;
            if (kind is not null)
            {
                if (!DefinitionKinds.TryParse(kind, out var parsed))
                    return Results.BadRequest(new { error = "invalid_definition" });
                filter = parsed;
            }

            var drafts = await definitions.ListDraftsAsync(application.Id, filter, context.RequestAborted);
            return Results.Ok(new
            {
                definitions = drafts.Select(draft => new
                {
                    kind = draft.Key.Kind.ToString(),
                    key = draft.Key.Key,
                    draftRevision = draft.DraftRevision,
                    activeVersion = draft.ActiveVersion,
                    differsFromActive = draft.DiffersFromActive,
                    updatedAt = draft.UpdatedAt,
                }),
            });
        });

        design.MapGet("/definitions/{kind}/{key}", async (string slug, string kind, string key,
            HttpContext context, IApplications applications, IDefinitions definitions, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null)
                return failure;
            if (!ValidDefinition(kind, key, out var parsed))
                return Results.BadRequest(new { error = "invalid_definition" });

            var draft = await definitions.GetDraftAsync(application.Id, new DefinitionKey(parsed, key),
                context.RequestAborted);
            if (draft is null)
                return Results.NotFound(new { error = "no_draft" });
            var canEdit = DesignTimeAuthorization.IsAdmin(context.User)
                || (await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted))?.Creator == true;
            return Results.Ok(new { kind, key, revision = draft.Revision, content = Compact(draft.Content), canEdit });
        });

        design.MapGet("/definitions/{kind}/{key}/active", async (string slug, string kind, string key,
            HttpContext context, IApplications applications, IDefinitions definitions, IAccess access) =>
        {
            var (application, _, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null)
                return failure;
            if (!ValidDefinition(kind, key, out var parsed))
                return Results.BadRequest(new { error = "invalid_definition" });

            var version = await definitions.GetActiveVersionAsync(application.Id, new DefinitionKey(parsed, key),
                context.RequestAborted);
            return version is null
                ? Results.NotFound(new { error = "no_active_version" })
                : Results.Ok(new { kind, key, version = version.Version, content = Compact(version.Content) });
        });

        design.MapPut("/definitions/{kind}/{key}", async (string slug, string kind, string key,
            DefinitionPutRequest body, HttpContext context, IApplications applications,
            IDefinitions definitions, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null)
                return failure;
            if (!ValidDefinition(kind, key, out var parsed) || !IsJsonObject(body.Content)
                || body.ExpectedRevision is not { } expectedRevision || expectedRevision < 0)
                return Results.BadRequest(new { error = "invalid_definition" });
            if (parsed == DefinitionKind.DataModel && DataModelDefinition.Validate(body.Content) is { Count: > 0 } errors)
                return Results.ValidationProblem(errors.ToDictionary(error => error.Path,
                    error => new[] { error.Message }));
            if (parsed == DefinitionKind.Report && ReportAuthoringEndpoints.ValidateReportContent(body.Content) is { } reportError)
                return Results.BadRequest(new { error = reportError });

            Draft saved;
            try
            {
                saved = await definitions.SaveDraftAsync(application.Id, actorId, parsed, key, body.Content,
                    expectedRevision, context.RequestAborted);
            }
            catch (RevisionConflictException conflict)
            {
                return Results.Conflict(new { error = "stale_revision", currentRevision = conflict.CurrentRevision });
            }

            await BffEndpoints.RecordAuditAsync(context, context.User, "definition.draft_saved",
                new Dictionary<string, string?>
                {
                    ["kind"] = parsed.ToString(),
                    ["key"] = key,
                    ["revision"] = saved.Revision.ToString(CultureInfo.InvariantCulture),
                });
            return Results.Ok(new { revision = saved.Revision });
        });

        design.MapDelete("/definitions/{kind}/{key}", async (string slug, string kind, string key,
            HttpContext context, IApplications applications, IDefinitions definitions, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null)
                return failure;
            if (!ValidDefinition(kind, key, out var parsed))
                return Results.BadRequest(new { error = "invalid_definition" });

            int revision;
            try
            {
                revision = await definitions.DeleteDraftAsync(application.Id, actorId, parsed, key,
                    context.RequestAborted);
            }
            catch (DefinitionNotFoundException)
            {
                return Results.NotFound(new { error = "no_draft" });
            }

            // ADR-0023: discarding is audited with the revision it restored, or removed.
            await BffEndpoints.RecordAuditAsync(context, context.User, "definition.draft_discarded",
                new Dictionary<string, string?>
                {
                    ["kind"] = parsed.ToString(),
                    ["key"] = key,
                    ["revision"] = revision.ToString(CultureInfo.InvariantCulture),
                });
            return Results.NoContent();
        });

        // The Review screen (#216): a Creator submits its Draft; a Reviewer reads every
        // Definition's Draft beside the active content, returns one with a note and publishes.
        design.MapGet("/review", async (string slug, HttpContext context,
            IApplications applications, IAccess access, WorkflowReleaseClient workflowReleases,
            ILoggerFactory loggers) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId,
                    membership => membership.Creator || membership.Reviewer))
                return Results.Forbid();

            // Admin is a Reviewer everywhere (ADR-0015); Review wins when a member holds both.
            var isReviewer = DesignTimeAuthorization.IsAdmin(context.User)
                || (await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted))?.Reviewer == true;
            var review = await applications.GetReviewAsync(application.Id, context.RequestAborted);

            // #527: Creators design Workflows in Elsa Studio, which stores their Drafts itself. When
            // it cannot be read the Reviewer is told; silence would look like "nothing changed".
            IReadOnlyList<WorkflowReleaseClient.WorkflowReview> workflows = [];
            var workflowsUnavailable = false;
            try
            {
                workflows = await workflowReleases.ReviewAsync(application.Id, context.RequestAborted);
            }
            catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested
                && exception is HttpRequestException or TaskCanceledException)
            {
                loggers.CreateLogger(typeof(ReleaseEndpoints)).LogWarning(exception,
                    "Review could not read the Workflows of {Application}.", slug);
                workflowsUnavailable = true;
            }
            return Results.Ok(new
            {
                workflowsUnavailable,
                role = isReviewer ? "reviewer" : "creator",
                // Elsa's Version is the one that runs, so it stands for a platform row with the same key,
                // unless only the platform row changed.
                definitions = review.Definitions
                    .Where(definition => !workflows.Any(workflow => SameWorkflow(workflow, definition)
                        && !OnlyPlatformRowChanged(workflow, definition)))
                    .Select(definition => new
                    {
                        kind = definition.Kind.ToString(),
                        key = definition.Key,
                        name = definition.Key,
                        draft = definition.Draft,
                        active = definition.Active,
                    })
                    .Concat(workflows.Where(workflow => !review.Definitions.Any(definition =>
                        SameWorkflow(workflow, definition) && OnlyPlatformRowChanged(workflow, definition)))
                    .Select(workflow => new
                    {
                        kind = nameof(DefinitionKind.Workflow),
                        key = workflow.DefinitionId,
                        name = workflow.Name,
                        draft = workflow.Draft,
                        active = workflow.Active,
                    })),
                returns = review.Returns.Select(entry => new
                {
                    kind = entry.Kind.ToString(),
                    key = entry.Key,
                    note = entry.Note,
                    returnedBy = entry.ReturnedBy,
                    returnedAt = entry.ReturnedAt,
                }),
                submittedBy = review.SubmittedBy,
                submittedAt = review.SubmittedAt,
            });
        });

        design.MapPost("/review/return", async (string slug, ReviewReturnRequest body, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Reviewer);
            if (failure is not null)
                return failure;
            if (string.IsNullOrWhiteSpace(body.Note))
                return Results.BadRequest(new { error = "empty_note" });
            if (!ValidDefinition(body.Kind, body.Key, out var kind))
                return Results.BadRequest(new { error = "invalid_definition" });

            await applications.ReturnAsync(application.Id, actorId, kind, body.Key, body.Note.Trim(),
                context.RequestAborted);
            return Results.NoContent();
        });

        design.MapPost("/review/submit", async (string slug, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null)
                return failure;

            await applications.SubmitAsync(application.Id, actorId, context.RequestAborted);
            return Results.NoContent();
        });

        design.MapPost("/publish", async (string slug, HttpContext context,
            IApplications applications, IRecords records, IAccess access, ActiveReleaseCache cache,
            ActiveRouteCache routes, ReleaseRefreshClient refresh, WorkflowReleaseClient workflowReleases,
            IConfiguration configuration, ComponentRegistry pageComponents, DdlClient ddl,
            IDataOperationValidator dataOperations, IReportingViews reportingViews,
            RuleFunctionAdapter ruleFunctions, FormComponentAdapter formComponents) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                return Results.Forbid();
            if (StepUp.Refuse(context) is { } stale)
                return stale;

            int? releaseNo;
            try
            {
                // Every changed Draft is validated before any Elsa Version is published (#210).
                var drafts = await applications.GetChangedDraftsAsync(application.Id, context.RequestAborted);
                var knownPluginTypes = formComponents.KnownComponents();
                var enabledPluginTypes = await formComponents.EnabledComponentsAsync(application.Id,
                    context.RequestAborted);
                var errors = await DefinitionValidator.ValidateAsync(
                    application.Id, drafts, records, applications, pageComponents, context.RequestAborted,
                    dataOperations, ruleFunctions, enabledPluginTypes, knownPluginTypes);
                DefinitionValidator.ThrowIfInvalid(errors);

                // #98: a Managed Table is provisioned by the worker's DDL login before any
                // Version or Release row is written.
                var managedDrafts = drafts.Where(draft => draft.Kind == DefinitionKind.DataModel
                    && DataModelDefinition.StorageMode(draft.Content) == ManagedTables.ManagedStorage).ToArray();
                if (managedDrafts.Length > 0)
                {
                    if (ManagedTables.ValidateSlug(application.Slug) is { } slugError)
                        throw new ArgumentException(slugError.Message);
                    foreach (var draft in managedDrafts)
                    {
                        var version = await applications.GetNextDataModelVersionAsync(application.Id, draft.Key,
                            context.RequestAborted);
                        if (await records.GetLatestDefinitionAsync(application.Id, draft.Key, context.RequestAborted)
                                is { } previous)
                        {
                            var planned = await ddl.PlanAsync(application.Id, draft.Key, version, draft.Content,
                                previous, context.RequestAborted);
                            if (!planned.Success)
                                return Results.Json(new
                                {
                                    error = "ddl_failed",
                                    message = planned.Message ?? planned.Error
                                        ?? "The DDL worker did not apply the migration plan.",
                                }, statusCode: StatusCodes.Status502BadGateway);
                        }
                        var applied = await ddl.ApplyAsync(application.Id, draft.Key, version, draft.Content,
                            context.RequestAborted);
                        if (applied.Success)
                            continue;
                        if (applied.StatusCode is 400 or 409)
                            throw new ArgumentException(applied.Message ?? applied.Error ?? "Invalid Data Model.");
                        return Results.Json(new
                        {
                            error = "ddl_failed",
                            message = applied.Message ?? applied.Error
                                ?? "The DDL worker did not apply the Data Model.",
                        }, statusCode: StatusCodes.Status502BadGateway);
                    }
                }

                var workflows = await workflowReleases.PublishAsync(application.Id, context.RequestAborted);
                var plugins = (await applications.GetEnabledPluginsAsync(application.Id, context.RequestAborted))
                    .Select(plugin => new PluginPin(plugin.PluginId, plugin.PluginVersion))
                    .ToArray();
                var username = context.User.FindFirst("preferred_username")?.Value ?? "unknown";
                releaseNo = await applications.PublishAsync(application.Id, actorId, username, drafts, workflows,
                    plugins, context.RequestAborted,
                    (nextReleaseNo, endpoints) => OpenApiDocument.Build(application.Id, nextReleaseNo,
                        application.Name, application.ApiMajor,
                        endpoints.Select(endpoint => new RouteEntry(application.Id, endpoint.Key,
                            endpoint.Method, endpoint.PathTemplate, endpoint.Mode, endpoint.Target, endpoint.Async,
                            endpoint.Idempotent))
                            .ToArray()));
            }
            catch (WorkflowReleaseClient.InvalidWorkflowException exception)
            {
                return Results.BadRequest(new { error = exception.Error, workflow = exception.Workflow, errors = exception.Errors });
            }
            catch (DefinitionValidationException exception)
            {
                // ADR-0017 / ADR-0026: the invalid Definition stays a Draft; nothing was released.
                return Results.BadRequest(new
                {
                    error = exception.Kind switch
                    {
                        DefinitionKind.Form => "invalid_form",
                        DefinitionKind.Workflow => "invalid_workflow",
                        DefinitionKind.EntryPoint => "entry_point_invalid",
                        DefinitionKind.Theme => "invalid_theme",
                        DefinitionKind.DataOperation => "invalid_data_operation",
                        _ => "invalid_definition",
                    },
                    kind = exception.Kind.ToString(),
                    key = exception.Key,
                    errors = exception.Errors,
                });
            }
            catch (InvalidPageSchemaException exception)
            {
                // #203: an unknown Component, a forbidden prop or an undefined role released nothing.
                return Results.BadRequest(new { error = "invalid_page", errors = exception.Errors });
            }
            catch (InvalidPermissionException exception)
            {
                // A RolePermissions Definition named an Entity or field the Release lacks (#174).
                return Results.BadRequest(new { error = "invalid_permission", detail = exception.Detail });
            }
            catch (ReportingViewValidationException exception)
            {
                return Results.BadRequest(new { error = exception.Code, message = exception.Message });
            }
            catch (ArgumentException exception)
            {
                // #98: unsafe identifiers or a Storage Mode change release nothing.
                return Results.BadRequest(new { error = "invalid_data_model", message = exception.Message });
            }
            catch (StorageSwitchStartedException exception)
            {
                // #503: the Managed Table cannot follow a new Version yet; nothing was released.
                return Results.BadRequest(new
                {
                    error = "storage_switch_started",
                    kind = nameof(DefinitionKind.DataModel),
                    key = exception.Entity,
                    errors = new[] { exception.Message },
                });
            }
            catch (InvalidDataModelChangeException exception)
            {
                return Results.BadRequest(new { error = "invalid_data_model_change", errors = exception.Errors });
            }
            catch (AllowlistViolationException exception)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_data_model_change",
                    errors = new[]
                    {
                        new DataModelChangeError(exception.Field ?? "fields", exception.Rule ?? "allowlist",
                            exception.Message),
                    },
                });
            }
            catch (DuplicateReleaseNumberException)
            {
                return Results.Conflict(new { error = "duplicate_release_number" });
            }
            catch (HttpRequestException exception)
            {
                return Results.Json(new { error = "workflow_publish_failed", message = exception.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { error = "workflow_publish_failed", message = "Studio Publish timed out." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            if (releaseNo is null)
                return Results.Conflict(new { error = "no_draft", message = "Save a Draft before Publishing." });

            // #117: the Release and #174's role_permissions have committed, so the views see them.
            var viewFailure = await CreateReportingViewsAsync(application.Id, actorId, releaseNo.Value,
                reportingViews, applications, context.RequestAborted);
            if (viewFailure is not null)
                return viewFailure;

            return await RefreshHostsAsync(application.Id, releaseNo.Value, applications, cache, routes, refresh,
                configuration, context.RequestAborted)
                ?? Results.Ok(new { release = releaseNo.Value });
        });

        design.MapPost("/rollback", async (string slug, RollbackRequest body, HttpContext context,
            IApplications applications, IAccess access, IAudit audit, ActiveReleaseCache cache,
            ActiveRouteCache routes, ReleaseRefreshClient refresh, IConfiguration configuration,
            IReportingViews reportingViews) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                return Results.Forbid();
            if (StepUp.Refuse(context) is { } staleLogin)
                return staleLogin;
            // #217: a Rollback without a reason changes nothing; the audit row carries it.
            var reason = body.Reason?.Trim();
            if (string.IsNullOrWhiteSpace(reason))
                return Results.BadRequest(new { error = "reason_required", message = "A Rollback needs a reason." });

            // ADR-0053 / #181: the registry row lock, the switch and its audit row commit together.
            await using var scope = await applications.BeginAsync(application.Id, context.RequestAborted);
            var result = await applications.RollbackAsync(application.Id, body.ReleaseNo, scope, context.RequestAborted);
            if (!result.Found)
                return Results.NotFound(new { error = "unknown_release" });

            await audit.RecordAsync(scope.Connection, scope.Transaction,
                new AuditEvent("release.rolled_back", actorId.ToString(), new Dictionary<string, string?>
                {
                    ["application"] = application.Id.ToString(),
                    ["application_slug"] = application.Slug,
                    ["release"] = body.ReleaseNo.ToString(CultureInfo.InvariantCulture),
                    ["previous"] = result.Previous?.ToString(CultureInfo.InvariantCulture),
                    ["reason"] = reason,
                    ["username"] = context.User.FindFirst("preferred_username")?.Value ?? "unknown",
                }), context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);

            // #117: drop the superseded Releases' views, then recreate the target Release's views.
            foreach (var release in (await applications.ListReleasesAsync(application.Id, context.RequestAborted))
                         .Where(release => release.ReleaseNo > body.ReleaseNo))
            {
                if (await reportingViews.RemoveAsync(application.Id, release.ReleaseNo,
                        context.RequestAborted) is { Outcome: ReportingViewOutcome.DdlFailed })
                    return Results.Json(new { error = "ddl_failed", message = "The DDL worker did not drop a Reporting View." },
                        statusCode: StatusCodes.Status502BadGateway);
            }
            if (await CreateReportingViewsAsync(application.Id, actorId, body.ReleaseNo,
                    reportingViews, applications, context.RequestAborted) is { } recreateFailure)
                return recreateFailure;

            return await RefreshHostsAsync(application.Id, body.ReleaseNo, applications, cache, routes, refresh,
                configuration, context.RequestAborted)
                ?? Results.Ok(new { release = body.ReleaseNo });
        });

        // The Releases screen (#217): every Release with its publisher, time and Manifest v2.
        design.MapGet("/releases", async (string slug, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            var (application, _, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Reviewer);
            if (failure is not null)
                return failure;
            return Results.Ok(new { releases = await applications.ListReleasesAsync(application.Id, context.RequestAborted) });
        });

        // ADR-0045 / ADR-0032 / #89: hosts refresh each other through this internal Endpoint,
        // authenticated as the platform-internal Service Identity. It sits outside the
        // Application host middleware — peers call it by private address, not by an
        // Application subdomain.
        app.MapPost("/internal/releases/refresh", async (
            RefreshRequest body, HttpContext context, ActiveReleaseCache cache, ActiveRouteCache routes,
            IConfiguration configuration, ReleaseRefreshClient refresh, IApplications applications) =>
        {
            if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
                return refused;
            var failure = await ConfirmLocalAsync(body.ApplicationId, body.ReleaseNo, applications, cache, routes,
                refresh, configuration, context.RequestAborted);
            return failure is null ? Results.NoContent() : Results.StatusCode(StatusCodes.Status502BadGateway);
        }).RequireAuthorization(ServiceIdentityAuthentication.Policy);

        // #217: a peer asks this host what it has confirmed, so the Admin's host table shows a
        // host that missed a refresh before the safety net catches it up.
        app.MapGet("/internal/releases/status", (Guid application, HttpContext context,
            ActiveReleaseCache cache, IConfiguration configuration) =>
            ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused
                ? refused
                : Results.Ok(new { hosts = cache.GetHostStatuses(application) }))
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);

        return app;
    }

    private static async Task<IResult?> CreateReportingViewsAsync(Guid applicationId, Guid actorId,
        int releaseNo, IReportingViews reportingViews, IApplications applications,
        CancellationToken cancellationToken)
    {
        foreach (var view in await applications.GetReleaseDefinitionsAsync(applicationId, releaseNo,
                     DefinitionKind.ReportingView, cancellationToken))
        {
            var created = await reportingViews.CreateAsync(applicationId, actorId, releaseNo, view.Key,
                view.Content, cancellationToken);
            if (created.Outcome == ReportingViewOutcome.DdlFailed)
                return Results.Json(new { error = "ddl_failed",
                    message = $"The DDL worker did not create Reporting View \"{view.Key}\"." },
                    statusCode: StatusCodes.Status502BadGateway);
        }
        return null;
    }

    // This host confirms itself; every configured peer must confirm too, or the operation
    // reports 502 naming the hosts that did not (the Release is active regardless — ADR-0045).
    private static async Task<IResult?> RefreshHostsAsync(Guid applicationId, int releaseNo,
        IApplications applications, ActiveReleaseCache cache, ActiveRouteCache routes,
        ReleaseRefreshClient refresh, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var local = ConfirmLocalAsync(applicationId, releaseNo, applications, cache, routes, refresh, configuration,
            cancellationToken);
        var peers = refresh.RefreshAllAsync(applicationId, releaseNo, cancellationToken);
        await Task.WhenAll(local, peers);
        var failures = (await peers).ToList();
        if (await local is { } failure)
            failures.Add(failure);
        return failures.Count == 0
            ? null
            : Results.Json(
                new { error = "host_refresh_failed", hosts = failures, release = releaseNo },
                statusCode: StatusCodes.Status502BadGateway);
    }

    private static async Task<string?> ConfirmLocalAsync(Guid applicationId, int releaseNo,
        IApplications applications, ActiveReleaseCache cache, ActiveRouteCache routes,
        ReleaseRefreshClient refresh, IConfiguration configuration, CancellationToken cancellationToken)
    {
        // #152: the database, not the request, says which Release is active, and the cache
        // keeps the highest activation sequence, so overlapping Publish/Rollback refreshes
        // converge on the newest activation in any arrival order.
        if (await applications.GetActiveReleaseAsync(applicationId, cancellationToken) is { } active)
        {
            cache.Set(applicationId, active);
            await routes.RefreshAsync(applicationId, active, cancellationToken);
        }
        var failure = await refresh.RefreshWorkerAsync(applicationId, releaseNo, cancellationToken);
        // #217: this host's own result, recorded under its authority — whether the refresh was
        // this host's own Publish/Rollback or a peer's push.
        cache.RecordHostStatus(applicationId, HostAuthority.Name(configuration), cache.Get(applicationId),
            failure is null, DateTimeOffset.UtcNow);
        return failure;
    }

    private static readonly Regex DefinitionKeyPattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);

    private static bool ValidDefinition(string kind, string key, out DefinitionKind parsed) =>
        DefinitionKinds.TryParse(kind, out parsed) && DefinitionKeyPattern.IsMatch(key);

    // jsonb normalizes whitespace; the browser gets the compact text it sent (#209).
    private static string Compact(string json) => JsonNode.Parse(json)!.ToJsonString();

    // A Definition's content is a JSON object: the routes pass the text through as stored.
    private static bool IsJsonObject(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;
        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Deny by default: a session, a known Application and the membership role, in that order.
    private static async Task<(ApplicationInfo? Application, Guid ActorId, IResult? Failure)> AuthorizeAsync(
        HttpContext context, string slug, IApplications applications, IAccess access,
        Func<Membership, bool> role)
    {
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return (null, Guid.Empty, Results.Forbid());
        var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
        if (application is null)
            return (null, actorId, Results.NotFound(new { error = "unknown_application" }));
        return await ActorAuthorization.MayAsync(context, access, application.Id, actorId, role)
            ? (application, actorId, null)
            : (null, actorId, Results.Forbid());
    }

    private static bool SameWorkflow(WorkflowReleaseClient.WorkflowReview workflow, ReviewDefinition definition) =>
        definition.Kind == DefinitionKind.Workflow && definition.Key == workflow.DefinitionId;

    private static bool OnlyPlatformRowChanged(WorkflowReleaseClient.WorkflowReview workflow,
        ReviewDefinition definition) =>
        workflow.Draft == workflow.Active && definition.Draft != definition.Active;
}
