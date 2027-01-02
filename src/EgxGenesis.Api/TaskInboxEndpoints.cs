using System.Text.Json;
using Npgsql;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;
public static class TaskInboxEndpoints
{
    public static IEndpointRouteBuilder MapTaskInboxEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        // #177: the Runtime's Task Inbox. On an Application host only that Application's
        // tasks are listed (ADR-0012); the platform host lists every Application the caller
        // belongs to, which is the cross-Application read the audit records once per session.
        app.MapGet("/api/tasks", async (HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var takeText = context.Request.Query["take"].ToString();
            var skipText = context.Request.Query["skip"].ToString();
            var stateText = context.Request.Query["state"].ToString();
            var take = takeText.Length == 0 ? 50 : int.TryParse(takeText, out var t) ? t : 0;
            var skip = skipText.Length == 0 ? 0 : int.TryParse(skipText, out var s) ? s : -1;
            string? state = stateText.Length == 0 ? null : stateText;
            if (take is < 1 or > 50 || skip < 0
                || (state is not null && state is not ("Pending" or "Queued" or "Claimed" or "Escalated")))
                return Results.BadRequest(new { error = "invalid_query" });

            var application = ApplicationHost.ApplicationOf(context);
            var tasks = await workflows.Inbox(actorId, Groups(context), application?.Id, take, skip, state,
                context.RequestAborted);
            if (application is null)
                await AuditCrossApplicationReadAsync(context, tasks);
            return Results.Ok(tasks);
        }).RequireAuthorization(sessionRequired);

        // The Runtime shell's header (#177): the Application it is served for, or a 404 on the
        // platform host. Partner scoping arrives with #77; internal until then.
        app.MapGet("/api/runtime/context", async (HttpContext context, IPartnerScope partnerScope,
            IAccess access, IApplications applications, ActiveRouteCache routes) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = ApplicationHost.ApplicationOf(context);
            if (application is null)
                return Results.NotFound(new { error = "not_an_application_host" });
            // ADR-0022 / #77: the Partner scope is resolved server-side on every request.
            var partner = await partnerScope.ResolveAsync(application.Id, actorId, Groups(context),
                context.RequestAborted);
            // The shell shows Studio only to people who can design here (Creator or Reviewer, ADR-0015).
            var membership = await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted);
            // #402: the Runtime shows the API docs link only when at least one invoke grant exists.
            var canInvoke = false;
            if (await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted) is { } active)
            {
                var table = await routes.GetOrRefreshAsync(application.Id, active, context.RequestAborted);
                foreach (var entry in table.Entries)
                {
                    if (await access.CanEndpointAsync(application.Id, actorId, Groups(context),
                            entry.EndpointKey, context.RequestAborted))
                    {
                        canInvoke = true;
                        break;
                    }
                }
            }
            return Results.Ok(new
            {
                applicationId = application.Id,
                userId = actorId,
                slug = application.Slug,
                name = application.Name,
                apiMajor = application.ApiMajor,
                partnerMode = partner.Mode,
                canDesign = membership is { Creator: true } or { Reviewer: true },
                canInvoke,
            });
        }).RequireAuthorization(sessionRequired);

        // One step as its assignee or claimer sees it (#176): the pinned Form Version's
        // schema, the record with unreadable fields stripped, the caller's writable fields,
        // the allowed outcomes and, once done, the completion facts.
        app.MapGet("/api/tasks/{id:guid}", async (Guid id, Guid applicationId, HttpContext context,
            IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var step = await workflows.GetTaskAsync(applicationId, id, actorId, Groups(context),
                context.RequestAborted);
            if (step is null)
                return Results.NotFound(new { error = "task_not_found" });
            // ADR-0012: opening a task outside its own Application host is audited once per
            // BFF session and task, so a refresh never repeats the record.
            if (ApplicationHost.ApplicationOf(context)?.Id != step.Task.ApplicationId)
                await AuditOpenedAsync(context, step.Task.Id, step.Task.ApplicationId);
            using var form = JsonDocument.Parse(step.FormSchema);
            return Results.Ok(new
            {
                task = step.Task,
                formSchema = form.RootElement.Clone(),
                record = new
                {
                    id = step.Record.Id,
                    entity = step.Entity,
                    revision = step.Record.Revision,
                    dataModelVersion = step.Record.DataModelVersion,
                    data = step.Record.Data,
                },
                allowedOutcomes = step.Task.AllowedOutcomes,
                commentRequiredOutcomes = step.Task.CommentRequiredOutcomes,
                writableFields = step.WritableFields,
                completedFacts = step.CompletedFacts,
                previousCompletion = step.PreviousCompletion,
                processing = step.Processing,
                signature = step.Task.Signature,
                signatureState = step.SignatureState,
            });
        }).RequireAuthorization(sessionRequired);

        // T9/ADR-0061: the named approver reissues the link-only email; any old token and
        // queued delivery are superseded. The raw token is never returned.
        app.MapPost("/api/tasks/{id:guid}/email-approval/reissue", async (Guid id,
            EmailApprovalReissueRequest request, HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await workflows.IssueEmailApprovalAsync(request.ApplicationId, id, actorId,
                Groups(context), context.RequestAborted);
            if (!result.Issued)
                return Results.Json(new { error = "email_approval_not_available", code = result.ErrorCode },
                    statusCode: result.ErrorCode == "denied" ? 403 : 409);
            await BffEndpoints.RecordAuditAsync(context, context.User, "email_approval.link_reissued",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Accepted(value: new { status = "queued" });
        }).RequireAuthorization(sessionRequired);

        // One role holder wins the claim; the module does the authorization and the state
        // change in the same UPDATE (issue #67).
        app.MapPost("/api/tasks/{id:guid}/claim", async (Guid id, TaskRevisionRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var result = await workflows.ClaimTask(request.ApplicationId, id, actorId,
                Groups(context), request.Revision, context.RequestAborted);
            if (result.Status == TaskActionStatus.Excluded)
            {
                await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.claim_refused",
                    RefusalDetails(id, request.ApplicationId));
                return DistinctActorRefusal();
            }
            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.claimed",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Ok(new { id, revision = result.Revision, state = "Claimed" });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/tasks/{id:guid}/release", async (Guid id, TaskRevisionRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var result = await workflows.ReleaseTask(request.ApplicationId, id, actorId,
                request.Revision, context.RequestAborted);
            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.released",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Ok(new { id, revision = result.Revision, state = "Queued" });
        }).RequireAuthorization(sessionRequired);

        // Reassignment is explicit (ADR-0016), so it needs the platform Admin, the
        // Application's 'reassign' permission on HumanTask, or the Escalated task's
        // Escalation Application Role (#447); every change is audited.
        app.MapPost("/api/tasks/{id:guid}/reassign", async (Guid id, ReassignHumanTaskRequest request,
            HttpContext context, IWorkflows workflows, IAccess access) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            if (!await CanReassignAsync(context, request.ApplicationId, access, workflows, id))
                return Results.Forbid();
            // The permission is checked first, then the reason: a refusal is still a 403.
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Results.BadRequest(new { error = "invalid_reason" });

            var role = string.IsNullOrWhiteSpace(request.AssignmentRole) ? null : request.AssignmentRole;
            if ((request.AssigneeId is null) == (role is null))
                return Results.BadRequest(new
                {
                    error = "invalid_assignment",
                    message = "Exactly one Assignment target (user or Application Role) is required.",
                });
            var rule = string.IsNullOrWhiteSpace(request.AssignmentRule) ? (role is null ? "user" : "role")
                : request.AssignmentRule;

            HumanTaskActionResult result;
            try
            {
                result = await workflows.ReassignTask(request.ApplicationId, id, actorId, request.AssigneeId,
                    role, rule, request.Revision, context.RequestAborted);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = "invalid_assignment", message = error.Message });
            }

            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.reassigned",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = id.ToString(),
                    ["revision"] = result.Revision.ToString(),
                    ["assigneeId"] = request.AssigneeId?.ToString(),
                    ["assignmentRole"] = role,
                    ["assignmentRule"] = rule,
                    ["reason"] = request.Reason.Trim(),
                });
            return Results.Ok(new
            {
                id,
                revision = result.Revision,
                state = role is null ? "Pending" : "Queued",
                assignmentRule = rule,
            });
        }).RequireAuthorization(sessionRequired);

        // People the Reassign dialog may offer: holders of the requested Application Role (or
        // the task's own role), minus the task's current assignee, claimant and Distinct-Actor
        // exclusions. Same permission as reassign (#447 included); another Application's task is 404.
        app.MapGet("/api/tasks/{id:guid}/assignable", async (Guid id, Guid? applicationId, string? role,
            HttpContext context, IWorkflows workflows, IAccess access) =>
        {
            if (applicationId is null || applicationId.Value == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_query" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (!await CanReassignAsync(context, applicationId.Value, access, workflows, id))
                return Results.Forbid();

            var roles = await access.ListRoleNamesAsync(applicationId.Value, context.RequestAborted);
            var selected = role is not null && roles.Contains(role, StringComparer.Ordinal) ? role : null;
            var assignment = await workflows.ListAssignableHoldersAsync(applicationId.Value, id, actorId,
                Groups(context), selected, context.RequestAborted);
            if (assignment is null)
                return Results.NotFound(new { error = "unknown_task" });

            // Names are display sugar: an unconfigured or unreachable directory falls back to the id.
            var users = assignment.Holders.Count == 0
                ? Array.Empty<AssignableUser>()
                : await Task.WhenAll(assignment.Holders.Take(200).Select(ResolveUserAsync));
            return Results.Ok(new
            {
                taskRole = assignment.TaskRole,
                roles,
                role = assignment.Role,
                users = users.OrderBy(user => user.DisplayName, StringComparer.Ordinal).ToArray(),
            });

            async Task<AssignableUser> ResolveUserAsync(Guid userId)
            {
                DirectoryUser? user = null;
                try
                {
                    var directory = context.RequestServices.GetService<IDirectory>();
                    if (directory is not null)
                        user = await directory.FindUserByIdAsync(userId, context.RequestAborted);
                }
                catch (Exception) when (!context.RequestAborted.IsCancellationRequested) { }
                return new AssignableUser(userId, user?.Name ?? user?.Username ?? userId.ToString(),
                    user?.Username ?? "", user?.Department);
            }
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/tasks/{id:guid}/complete", async (Guid id, CompleteHumanTaskRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            HumanTaskCompletion completion;
            try
            {
                var actorName = context.User.FindFirst("preferred_username")?.Value
                    ?? context.User.Identity?.Name ?? actorId.ToString();
                completion = await workflows.CompleteTask(request.ApplicationId, id, actorId,
                    Groups(context), request.Revision, request.Outcome, request.Data, request.Comment,
                    context.RequestAborted, signature: request.Signature, actorDisplayName: actorName);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = "invalid_completion", message = error.Message });
            }

            if (completion.Status == TaskCompletionStatus.Excluded)
            {
                await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.completion_refused",
                    RefusalDetails(id, request.ApplicationId));
                return DistinctActorRefusal();
            }
            if (completion.Status != TaskCompletionStatus.Completed)
                return completion.Status switch
                {
                    TaskCompletionStatus.NotFound => Results.NotFound(new { error = "task_not_found" }),
                    TaskCompletionStatus.Denied => Results.Forbid(),
                    TaskCompletionStatus.OutcomeNotAllowed => Results.BadRequest(new
                    {
                        error = "outcome_not_allowed",
                        outcome = completion.Outcome ?? request.Outcome,
                    }),
                    TaskCompletionStatus.CommentRequired => Results.BadRequest(new
                    {
                        error = "comment_required",
                        outcome = completion.Outcome ?? request.Outcome,
                    }),
                    TaskCompletionStatus.CommentTooLong => Results.BadRequest(new
                    {
                        error = "comment_too_long",
                        outcome = completion.Outcome ?? request.Outcome,
                    }),
                    TaskCompletionStatus.FieldNotOnForm => Results.BadRequest(new
                    {
                        error = "field_not_on_step_form",
                        field = completion.Field,
                    }),
                    TaskCompletionStatus.FieldNotWritable => Results.BadRequest(new
                    {
                        error = "field_not_writable_on_step",
                        field = completion.Field,
                    }),
                    TaskCompletionStatus.Invalid => InvalidStepData(completion.Errors),
                    TaskCompletionStatus.RecordConflict => Results.Conflict(new { error = "stale_record" }),
                    TaskCompletionStatus.SignatureRequired => Results.BadRequest(new
                    {
                        error = "signature_required",
                        outcome = completion.Outcome ?? request.Outcome,
                    }),
                    TaskCompletionStatus.SignatureRefused => Results.BadRequest(new
                    {
                        error = completion.Error ?? "signature_refused",
                        outcome = completion.Outcome ?? request.Outcome,
                    }),
                    TaskCompletionStatus.SignatureUnavailable => Results.Json(new
                    {
                        error = completion.Error ?? "document_store_unavailable",
                    }, statusCode: StatusCodes.Status503ServiceUnavailable),
                    _ => Results.Conflict(new { error = "stale_revision", revision = completion.Revision }),
                };

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.completed",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = id.ToString(),
                    ["revision"] = completion.Revision.ToString(),
                    ["outcome"] = completion.Outcome,
                });
            if (completion.Receipt is { } receipt)
                return Results.Ok(new
                {
                    id,
                    revision = completion.Revision,
                    outcome = completion.Outcome,
                    state = "Completed",
                    processing = true,
                    receipt = new
                    {
                        id = receipt.Id,
                        submissionNo = receipt.SubmissionNo,
                        receiptRef = receipt.ReceiptRef,
                        submittedAt = receipt.SubmittedAt,
                        contentSha256 = receipt.ContentSha256,
                        submittedBy = receipt.SubmittedBy,
                        recordId = receipt.RecordId,
                    },
                });
            return Results.Ok(new
            {
                id,
                revision = completion.Revision,
                outcome = completion.Outcome,
                state = "Completed",
                processing = true,
            });
        }).RequireAuthorization(sessionRequired);

        // T8: one server-authorized page of the Signature Step's PDF (the document store proxied
        // through the same task pin; the browser never receives a store URL). Local same-origin
        // asset for the tap-to-place preview.
        app.MapGet("/api/tasks/{id:guid}/signature/page/{page:int}", async (Guid id, int page,
            Guid applicationId, HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await workflows.GetSignaturePageAsync(applicationId, id, actorId, Groups(context),
                page, context.RequestAborted);
            if (result.Outcome == AttachmentOutcome.Unavailable)
                return Results.Json(new { error = "document_store_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (result.Outcome != AttachmentOutcome.Ok || result.Bytes is null)
                return Results.NotFound(new { error = "signature_page_not_found" });
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            if (result.IntentId is { } intentId)
                context.Response.Headers["X-Signature-Intent"] = intentId.ToString();
            return Results.Bytes(result.Bytes, result.ContentType ?? "image/png");
        }).RequireAuthorization(sessionRequired);

        // T8: the Signed Copy (a new document) is reachable only after the completion
        // committed, by someone who may open the task; bytes are hash-verified on read.
        app.MapGet("/api/tasks/{id:guid}/signed-copy", async (Guid id, Guid applicationId,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await workflows.GetSignedCopyAsync(applicationId, id, actorId, Groups(context),
                context.RequestAborted);
            if (result.Outcome == AttachmentOutcome.Unavailable)
                return Results.Json(new { error = "document_store_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (result.Outcome != AttachmentOutcome.Ok || result.Bytes is null)
                return Results.NotFound(new { error = "signed_copy_not_found" });
            context.Response.Headers.ContentDisposition =
                $"attachment; filename*=UTF-8''{Uri.EscapeDataString(result.FileName ?? "signed.pdf")}";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Bytes(result.Bytes, result.ContentType ?? "application/pdf");
        }).RequireAuthorization(sessionRequired);

        // #176: save progress on the record without completing the step. The record write and
        // the task revision commit together and no resume request is written.
        app.MapPost("/api/tasks/{id:guid}/save", async (Guid id, SaveHumanTaskProgressRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var result = await workflows.SaveTaskProgress(request.ApplicationId, id, actorId,
                Groups(context), request.Revision, request.Data, context.RequestAborted);
            if (result.Status == TaskActionStatus.Excluded)
            {
                await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.progress_refused",
                    RefusalDetails(id, request.ApplicationId));
                return DistinctActorRefusal();
            }
            if (result.Status != TaskActionStatus.Applied)
                return result.Status switch
                {
                    TaskActionStatus.NotFound => Results.NotFound(new { error = "task_not_found" }),
                    TaskActionStatus.Denied => Results.Forbid(),
                    TaskActionStatus.FieldNotOnForm => Results.BadRequest(new
                    {
                        error = "field_not_on_step_form",
                        field = result.Field,
                    }),
                    TaskActionStatus.FieldNotWritable => Results.BadRequest(new
                    {
                        error = "field_not_writable_on_step",
                        field = result.Field,
                    }),
                    TaskActionStatus.Invalid => InvalidStepData(result.Errors),
                    TaskActionStatus.RecordConflict => Results.Conflict(new { error = "stale_record" }),
                    _ => Results.Conflict(new { error = "stale_revision", revision = result.Revision }),
                };

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.progress_saved",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Ok(new { id, revision = result.Revision, state = result.State });
        }).RequireAuthorization(sessionRequired);

        // #177: a leaver's tasks, found by assignee and state, force-released or bulk
        // reassigned with a reason. Admin or the Application's 'reassign' permission only.
        var admin = app.MapGroup("/api/admin/tasks").RequireAuthorization(sessionRequired);

        admin.MapGet("", async (Guid? application, Guid? assignee, string? state, HttpContext context,
            IWorkflows workflows, IAccess access) =>
        {
            if (application is null)
                return Results.BadRequest(new { error = "invalid_query" });
            if (state is not null && state is not ("Pending" or "Queued" or "Claimed" or "Escalated"))
                return Results.BadRequest(new { error = "invalid_query" });
            if (!await CanReassignAsync(context, application.Value, access, workflows))
                return Results.Forbid();

            var tasks = await workflows.ListTasksAsync(application.Value,
                ActorAuthorization.ActorId(context)!.Value, Groups(context), assignee, state, null,
                context.RequestAborted);
            return Results.Ok(tasks.Select(task => new
            {
                id = task.Id,
                applicationId = task.ApplicationId,
                assigneeId = task.AssigneeId,
                state = task.State,
                revision = task.Revision,
                name = task.Name,
                assignmentRole = task.AssignmentRole,
            }));
        });

        admin.MapPost("/{id:guid}/force-release", async (Guid id, ForceReleaseTaskRequest request,
            HttpContext context, IWorkflows workflows, IAccess access) =>
        {
            if (!await CanReassignAsync(context, request.ApplicationId, access, workflows))
                return Results.Forbid();
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Results.BadRequest(new { error = "invalid_reason" });

            var result = await workflows.ForceReleaseTaskAsync(request.ApplicationId, id,
                ActorAuthorization.ActorId(context)!.Value, Groups(context), request.Revision,
                context.RequestAborted);
            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.force_released",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = id.ToString(),
                    ["revision"] = result.Revision.ToString(),
                    ["reason"] = request.Reason.Trim(),
                });
            return Results.Ok(new { id, revision = result.Revision, state = "Queued" });
        });

        admin.MapPost("/reassign", async (BulkReassignTasksRequest request, HttpContext context,
            IWorkflows workflows, IAccess access) =>
        {
            if (!await CanReassignAsync(context, request.ApplicationId, access, workflows))
                return Results.Forbid();
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Results.BadRequest(new { error = "invalid_reason" });
            var role = string.IsNullOrWhiteSpace(request.AssignmentRole) ? null : request.AssignmentRole;
            if ((request.AssigneeId is null) == (role is null))
                return Results.BadRequest(new { error = "invalid_assignment" });

            var actor = ActorAuthorization.ActorId(context)!.Value;
            var rule = role is null ? "user" : "role";
            var tasks = await workflows.ListTasksAsync(request.ApplicationId, actor, Groups(context),
                null, null, request.TaskIds, context.RequestAborted);
            var reassigned = new List<Guid>();
            foreach (var task in tasks.Where(task => task.State != "Completed"))
            {
                var result = await workflows.ReassignTask(request.ApplicationId, task.Id, actor,
                    request.AssigneeId, role, rule, task.Revision, context.RequestAborted);
                if (result.Status == TaskActionStatus.Applied)
                    reassigned.Add(task.Id);
            }

            // Audit only the ids the action changed; a completed or unknown id is not a reassignment.
            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.reassigned",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = string.Join(',', reassigned),
                    ["count"] = reassigned.Count.ToString(),
                    ["assigneeId"] = request.AssigneeId?.ToString(),
                    ["assignmentRole"] = role,
                    ["reason"] = request.Reason.Trim(),
                });
            return Results.Ok(new { reassigned = reassigned.Count });
        });

        return app;
    }

    /// <summary>Platform Admin, the 'reassign' permission on the Application's HumanTask, or
    /// the holder of an Escalated task's Escalation Application Role (#447).</summary>
    private static async Task<bool> CanReassignAsync(HttpContext context, Guid applicationId, IAccess access,
        IWorkflows workflows, Guid? taskId = null)
    {
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return false;
        if (context.User.Claims.Any(claim =>
                claim.Type == "groups" && claim.Value == AdminEndpoints.PlatformAdminGroup))
            return true;
        if (await access.CanAsync(applicationId, actorId, Groups(context), "reassign", "HumanTask",
                context.RequestAborted))
            return true;
        return taskId is not null && await workflows.IsEscalationRoleHolderAsync(applicationId,
            taskId.Value, actorId, Groups(context), context.RequestAborted);
    }

    // ADR-0012: listing tasks across Applications is a deliberate, audited policy. One row per
    // (BFF session, Application), deduped through the SELECT-only audit reader: the runtime
    // writer holds INSERT only, and audit.chain_insert takes a global advisory lock.
    // shortcut: two concurrent first reads in one session can both audit; the UI lists
    // once per navigation, so a unique index waits for a migration when a poll lists too.
    private static async Task AuditCrossApplicationReadAsync(HttpContext context,
        IReadOnlyList<HumanTaskInfo> tasks)
    {
        if (tasks.Count == 0 || context.User.FindFirst("sid")?.Value is not { Length: > 0 } sid)
            return;
        foreach (var application in tasks.GroupBy(task => task.ApplicationId))
        {
            if (await AuditRecordExistsAsync(context,
                    "SELECT EXISTS (SELECT 1 FROM audit.audit_records WHERE event_type = $1 AND details->>'sessionId' = $2 AND details->>'applicationId' = $3)",
                    "task_inbox.cross_application_read", sid, application.Key.ToString()))
                continue;
            await BffEndpoints.RecordAuditAsync(context, context.User, "task_inbox.cross_application_read",
                new Dictionary<string, string?>
                {
                    ["sessionId"] = sid,
                    ["applicationId"] = application.Key.ToString(),
                    ["count"] = application.Count().ToString(),
                });
        }
    }

    private static async Task AuditOpenedAsync(HttpContext context, Guid taskId, Guid applicationId)
    {
        if (context.User.FindFirst("sid")?.Value is not { Length: > 0 } sid)
            return;
        if (await AuditRecordExistsAsync(context,
                "SELECT EXISTS (SELECT 1 FROM audit.audit_records WHERE event_type = $1 AND details->>'sessionId' = $2 AND details->>'humanTaskId' = $3)",
                "human_task.opened", sid, taskId.ToString()))
            return;
        await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.opened",
            new Dictionary<string, string?>
            {
                ["sessionId"] = sid,
                ["applicationId"] = applicationId.ToString(),
                ["humanTaskId"] = taskId.ToString(),
            });
    }

    private static async Task<bool> AuditRecordExistsAsync(HttpContext context, string sql,
        string eventType, string sessionId, string detailValue)
    {
        var reader = context.RequestServices.GetRequiredService<IConfiguration>()["Audit:ReaderConnectionString"]
            ?? throw new InvalidOperationException(
                "Audit:ReaderConnectionString is required for the Task Inbox audit (ADR-0023).");
        await using var conn = new NpgsqlConnection(reader);
        await conn.OpenAsync(context.RequestAborted);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue(eventType);
        cmd.Parameters.AddWithValue(sessionId);
        cmd.Parameters.AddWithValue(detailValue);
        return (bool)(await cmd.ExecuteScalarAsync(context.RequestAborted))!;
    }

    // RFC 9457 validation problem for data the Form, the Data Model or field permissions refuse.
    private static IResult InvalidStepData(IReadOnlyList<RecordError>? errors) =>
        Results.Problem(
            type: "https://egx.example/problems/validation",
            title: "The step data is invalid",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            extensions: new Dictionary<string, object?>
            {
                ["errors"] = (errors ?? [])
                    .GroupBy(error => error.Field)
                    .ToDictionary(group => group.Key, group => group.Select(error => error.Message).ToArray()),
            });

    private static IResult ActionFailure(HumanTaskActionResult result) =>
        result.Status switch
        {
            TaskActionStatus.NotFound => Results.NotFound(new { error = "task_not_found" }),
            TaskActionStatus.StaleRevision => Results.Conflict(new { error = "stale_revision", revision = result.Revision }),
            TaskActionStatus.Invalid => Results.BadRequest(new { error = "invalid_assignment" }),
            TaskActionStatus.Excluded => DistinctActorRefusal(),
            _ => Results.Forbid(),
        };

    private static IResult DistinctActorRefusal() =>
        Results.Json(new
        {
            error = "distinct_actor",
            message = "The Distinct-Actor Rule excludes this person from the task.",
        }, statusCode: StatusCodes.Status403Forbidden);

    private static IReadOnlyDictionary<string, string?> RefusalDetails(Guid id, Guid applicationId) =>
        new Dictionary<string, string?>
        {
            ["applicationId"] = applicationId.ToString(),
            ["humanTaskId"] = id.ToString(),
            ["reason"] = "distinct_actor",
        };

    private static IReadOnlyDictionary<string, string?> Details(Guid id, Guid applicationId, int revision) =>
        new Dictionary<string, string?>
        {
            ["applicationId"] = applicationId.ToString(),
            ["humanTaskId"] = id.ToString(),
            ["revision"] = revision.ToString(),
        };

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}

public sealed record TaskRevisionRequest(Guid ApplicationId, int Revision);
public sealed record EmailApprovalReissueRequest(Guid ApplicationId);
public sealed record CompleteHumanTaskRequest(Guid ApplicationId, int Revision, string Outcome,
    JsonElement? Data = null, string? Comment = null, SignatureSubmission? Signature = null);
public sealed record SaveHumanTaskProgressRequest(Guid ApplicationId, int Revision, JsonElement Data);
public sealed record ReassignHumanTaskRequest(Guid ApplicationId, int Revision, Guid? AssigneeId,
    string? AssignmentRole, string? AssignmentRule = null, string? Reason = null);
public sealed record ForceReleaseTaskRequest(Guid ApplicationId, int Revision, string Reason);
public sealed record BulkReassignTasksRequest(Guid ApplicationId, Guid[] TaskIds, Guid? AssigneeId,
    string? AssignmentRole, string Reason);
internal sealed record AssignableUser(Guid Id, string DisplayName, string Username, string? Department);
