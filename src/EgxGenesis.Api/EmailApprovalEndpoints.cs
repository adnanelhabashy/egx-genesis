using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Api;

/// <summary>T9 Email Approval (ADR-0061): the public confirm/sign/receipt API is its own
/// narrow session (host-only HttpOnly Secure SameSite=Strict cookie + same-origin CSRF),
/// shares no cookie or session with the normal sign-in, and never accepts the raw token for
/// document/outcome/receipt access. GET/HEAD /sign/{token} only serves the static shell.</summary>
public static class EmailApprovalEndpoints
{
    public const string CookieName = "egx_sign";
    public const string CsrfHeader = "X-Sign-CSRF";
    public const string VerifyPolicy = "email-approval-verify";
    public const string SessionCookiePath = "/api/sign";

    public static IEndpointRouteBuilder MapEmailApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        // Public, anonymous confirm/sign/receipt API. Never uses the BFF session cookie.
        app.MapPost("/api/sign/{token}/verify", VerifyAsync).AllowAnonymous()
            .RequireRateLimiting(VerifyPolicy);
        // Admin-assisted enrollment setup link: the approver supplies their own generated seed
        // and a current code on their device; the seed stays pending until an Admin enters the
        // short confirmation code returned here after phone confirmation (ADR-0061, T23).
        app.MapPost("/api/sign/enroll/{setupToken}/confirm", ConfirmSetupAsync).AllowAnonymous()
            .RequireRateLimiting(VerifyPolicy);
        app.MapGet("/api/sign/session", SessionAsync).AllowAnonymous();
        app.MapGet("/api/sign/session/pages/{page:int}", PageAsync).AllowAnonymous();
        app.MapPost("/api/sign/session/decision", DecisionAsync).AllowAnonymous();
        app.MapGet("/api/sign/session/receipt", ReceiptAsync).AllowAnonymous();

        // Signed-in self-service TOTP enrollment/re-enrollment/reset (never role-queue).
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var self = app.MapGroup("/api/account/totp").RequireAuthorization(sessionRequired);
        self.MapGet("", async (HttpContext context, EmailApprovals approvals) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            return Results.Ok(new { confirmed = await approvals.IsConfirmedAsync(actorId, context.RequestAborted) });
        });
        self.MapPost("/enroll", async (TotpEnrollRequest? body, HttpContext context, EmailApprovals approvals,
            IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            string? clientSecret = null;
            if (!string.IsNullOrWhiteSpace(body?.Secret))
            {
                try
                {
                    if (Totp.Base32Decode(body.Secret).Length is < 16 or > 64)
                        return Results.BadRequest(new { error = "invalid_secret" });
                }
                catch (FormatException)
                {
                    return Results.BadRequest(new { error = "invalid_secret" });
                }
                clientSecret = body.Secret.Trim();
            }
            var applicationId = ApplicationHost.ApplicationOf(context)?.Id ?? Guid.Empty;
            var enrollment = await approvals.StartEnrollmentAsync(actorId, applicationId,
                context.RequestAborted,
                (conn, tx) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_enroll_started", actorId.ToString(),
                        Details(applicationId, null, actorId, "self", "enroll")),
                    context.RequestAborted),
                clientSecret);
            return Results.Ok(new { enrollment.Secret, enrollment.Uri, enrollment.Revision });
        });
        self.MapPost("/confirm", async (TotpCodeRequest body, HttpContext context, EmailApprovals approvals,
            IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var applicationId = ApplicationHost.ApplicationOf(context)?.Id ?? Guid.Empty;
            var status = await approvals.ConfirmEnrollmentAsync(actorId, body.Code, context.RequestAborted,
                (conn, tx) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_enrolled", actorId.ToString(),
                        Details(applicationId, null, actorId, "self", "confirm")),
                    context.RequestAborted));
            if (status != TotpConfirmStatus.Confirmed)
            {
                await SafeAuditAsync(audit, new AuditEvent("email_approval.totp_failed", actorId.ToString(),
                    Details(applicationId, null, actorId, "self", "confirm")));
                return Results.BadRequest(new { error = "invalid_code" });
            }
            return Results.NoContent();
        });
        self.MapPost("/reset", async (HttpContext context, EmailApprovals approvals, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var applicationId = ApplicationHost.ApplicationOf(context)?.Id ?? Guid.Empty;
            await approvals.ResetAsync(actorId, context.RequestAborted,
                (conn, tx) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_reset", actorId.ToString(),
                        Details(applicationId, null, actorId, "self", "reset")),
                    context.RequestAborted));
            return Results.NoContent();
        });

        // Admin-assisted enrollment for an approver who will not log in (T23, ADR-0061): the
        // Admin starts a pending enrollment and the system emails a setup link only to the
        // approver's directory email. The Admin receives no link, seed or code; after the
        // approver's phone confirmation the Admin activates the pending seed with the short
        // confirmation code the approver reads to them.
        var admin = app.MapGroup("/api/admin/applications/{applicationId:guid}/users/{userId:guid}/totp")
            .RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);
        admin.MapGet("", async (Guid applicationId, Guid userId, EmailApprovals approvals,
            HttpContext context) => Results.Ok(new
            {
                confirmed = await approvals.IsConfirmedAsync(userId, context.RequestAborted),
                pending = await approvals.IsSetupPendingAsync(userId, context.RequestAborted),
                revision = await approvals.CurrentEnrollmentRevisionAsync(userId, context.RequestAborted),
            }));
        admin.MapPost("/enroll", async (Guid applicationId, Guid userId, IWorkflows workflows,
            IAudit audit, HttpContext context) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } adminId) return Results.Forbid();
            var started = await workflows.StartAdminTotpEnrollmentAsync(applicationId, userId, adminId,
                context.RequestAborted,
                (conn, tx) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_enroll_started", adminId.ToString(),
                        Details(applicationId, adminId, userId, "admin-assisted", "enroll")),
                    context.RequestAborted));
            return Results.Ok(new { started.Revision, started.ExpiresAt });
        });
        admin.MapPost("/activate", async (Guid applicationId, Guid userId, TotpCodeRequest body,
            EmailApprovals approvals, IAudit audit, HttpContext context) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } adminId) return Results.Forbid();
            var status = await approvals.ActivateAdminEnrollmentAsync(userId, body.Code,
                applicationId, adminId, context.RequestAborted,
                (conn, tx, activatedUserId, actingAdminId) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_activated", activatedUserId.ToString(),
                        Details(applicationId, actingAdminId ?? adminId, activatedUserId,
                            "admin-assisted-activation", "activate")),
                    context.RequestAborted));
            if (status != TotpConfirmStatus.Confirmed)
            {
                await SafeAuditAsync(audit, new AuditEvent("email_approval.totp_activation_failed",
                    adminId.ToString(),
                    Details(applicationId, adminId, userId, "admin-assisted-activation", "activate")));
                return Results.BadRequest(new { error = "invalid_code" });
            }
            return Results.NoContent();
        });
        admin.MapPost("/reset", async (Guid applicationId, Guid userId, EmailApprovals approvals,
            IAudit audit, HttpContext context) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } adminId) return Results.Forbid();
            await approvals.ResetAsync(userId, context.RequestAborted,
                (conn, tx) => audit.RecordAsync(conn, tx,
                    new AuditEvent("email_approval.totp_reset", adminId.ToString(),
                        Details(applicationId, adminId, userId, "admin-assisted", "reset")),
                    context.RequestAborted));
            return Results.NoContent();
        });

        return app;
    }

    public sealed record VerifyRequest(string? Code);
    public sealed record TotpCodeRequest(string? Code);
    public sealed record TotpEnrollRequest(string? Secret);
    public sealed record SetupConfirmRequest(string? Secret, string? Code);
    public sealed record RejectRequest(string? Outcome, string? Comment, SignSignature? Signature);
    public sealed record SignSignature(string? Method, string? ImageBase64, string? SavedImageId,
        int? Page, double? X, double? Y, string? IntentId);

    private static async Task<IResult> ConfirmSetupAsync(string setupToken, SetupConfirmRequest body,
        HttpContext context, EmailApprovals approvals, IAudit audit)
    {
        if (ApplicationHost.ApplicationOf(context) is not { } application)
            return GenericFailure();
        var result = await approvals.ConfirmAdminEnrollmentSetupAsync(setupToken, body.Secret, body.Code,
            application.Id, context.RequestAborted,
            (conn, tx, userId, adminId) => audit.RecordAsync(conn, tx,
                new AuditEvent("email_approval.totp_setup_completed", userId.ToString(),
                    Details(application.Id, adminId, userId, "admin-assisted-setup", "setup")),
                context.RequestAborted));
        if (result.Status == TotpConfirmStatus.Confirmed)
        {
            context.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new { confirmationCode = result.ConfirmationCode });
        }
        if (result.Status == TotpConfirmStatus.InvalidCode)
            await SafeAuditAsync(audit, new AuditEvent("email_approval.totp_failed",
                result.UserId == Guid.Empty ? "anonymous" : result.UserId.ToString(),
                Details(application.Id, result.AdminId, result.UserId, "admin-assisted-setup", "setup")));
        return GenericFailure();
    }

    private static async Task<IResult> VerifyAsync(string token, VerifyRequest body, HttpContext context,
        EmailApprovals approvals, IWorkflows workflows, IAudit audit, IConfiguration configuration)
    {
        var now = DateTimeOffset.UtcNow;
        if (!LooksLikeToken(token))
        {
            await SafeAuditAsync(audit, RefusalEvent("forged", Guid.Empty, Guid.Empty, Guid.Empty));
            return GenericFailure();
        }
        var found = await approvals.FindTokenAsync(token, context.RequestAborted);
        if (found is null)
        {
            await SafeAuditAsync(audit, RefusalEvent("unknown", Guid.Empty, Guid.Empty, Guid.Empty));
            return GenericFailure();
        }
        // T16: the confirmation link is only valid on the token's own Application host.
        if (!HostMatches(context, found.ApplicationId))
        {
            await SafeAuditAsync(audit, RefusalEvent("wrong_host", found.ApplicationId,
                found.HumanTaskId, found.ApproverId));
            return GenericFailure();
        }
        var pre = TokenRefusalReason(found, now);
        if (pre is not null)
        {
            await SafeAuditAsync(audit, RefusalEvent(pre, found.ApplicationId, found.HumanTaskId,
                found.ApproverId));
            return GenericFailure();
        }
        var source = await workflows.ValidateEmailApprovalAsync(found.ApplicationId, found.HumanTaskId,
            found.ApproverId, found.AssignmentRevision, found.Binding, context.RequestAborted);
        if (source != EmailApprovalSourceStatus.Ok)
        {
            if (source != EmailApprovalSourceStatus.Unavailable)
                await approvals.InvalidateTokenAsync(found.Id, SourceReason(source), context.RequestAborted);
            await SafeAuditAsync(audit, RefusalEvent(SourceReason(source), found.ApplicationId,
                found.HumanTaskId, found.ApproverId));
            return source == EmailApprovalSourceStatus.Unavailable
                ? Results.Json(new { error = "document_store_unavailable" }, statusCode: 503)
                : GenericFailure();
        }

        var lifetime = TimeSpan.FromMinutes(configuration.GetValue("EmailApproval:TicketMinutes", 15));
        var result = await approvals.VerifyAndIssueTicketAsync(found, token, body.Code, lifetime,
            context.RequestAborted);
        switch (result.Status)
        {
            case TotpVerifyStatus.Ok:
                SetTicketCookie(context, result.TicketSecret!, result.ExpiresAt!.Value, now);
                await SafeAuditAsync(audit, new AuditEvent("email_approval.totp_verified", found.ApproverId.ToString(),
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = found.ApplicationId.ToString(),
                        ["humanTaskId"] = found.HumanTaskId.ToString(),
                        ["approverId"] = found.ApproverId.ToString(),
                    }));
                return Results.Ok(new { csrfToken = result.CsrfToken, expiresAt = result.ExpiresAt });
            case TotpVerifyStatus.Locked:
                await SafeAuditAsync(audit, new AuditEvent("email_approval.locked", found.ApproverId.ToString(),
                    Details(found.ApplicationId, found.HumanTaskId, found.ApproverId, "email",
                        result.Replayed ? "replay_lockout" : "wrong_code_lockout")));
                return GenericFailure();
            case TotpVerifyStatus.Failed or TotpVerifyStatus.NotEnrolled:
                await SafeAuditAsync(audit, new AuditEvent("email_approval.totp_failed", found.ApproverId.ToString(),
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = found.ApplicationId.ToString(),
                        ["humanTaskId"] = found.HumanTaskId.ToString(),
                        ["approverId"] = found.ApproverId.ToString(),
                        ["reason"] = result.Status == TotpVerifyStatus.NotEnrolled
                            ? "not_enrolled"
                            : result.Replayed ? "replay" : "wrong_code",
                    }));
                return GenericFailure();
            default:
                await SafeAuditAsync(audit, RefusalEvent(result.Status.ToString().ToLowerInvariant(),
                    found.ApplicationId, found.HumanTaskId, found.ApproverId));
                return GenericFailure();
        }
    }

    private static async Task<IResult> SessionAsync(HttpContext context, EmailApprovals approvals,
        IWorkflows workflows, ISignatures signatures, IAudit audit)
    {
        var (ticket, error) = await ResolveActiveAsync(context, approvals, workflows, audit);
        if (error is not null) return error;
        if (ticket is null) return Unauthorized();
        var step = await workflows.GetTaskAsync(ticket.ApplicationId, ticket.HumanTaskId, ticket.ApproverId, [],
            context.RequestAborted);
        if (step is null) return Unauthorized();
        var allowed = step.Task.AllowedOutcomes;
        var approval = ResolveApprovalOutcome(allowed);
        var saved = new List<object>();
        if (step.Task.Signature is { Enabled: true } snapshot && signatures.Enabled)
            foreach (var image in await signatures.ListImagesAsync(ticket.ApplicationId, ticket.ApproverId,
                         context.RequestAborted))
                saved.Add(new
                {
                    id = image.Id, contentType = image.ContentType, width = image.Width,
                    height = image.Height,
                });
        return Results.Ok(new
        {
            taskName = step.Task.Name,
            signature = step.Task.Signature is { Enabled: true } sig
                ? new
                {
                    methods = sig.Methods.Length > 0 ? sig.Methods : SignatureMethods.All,
                    placementMode = sig.PlacementMode,
                    page = sig.Page, x = sig.X, y = sig.Y,
                }
                : null,
            signatureState = step.SignatureState is { } state
                ? new { state = state.State, pageCount = state.PageCount, error = state.Error }
                : null,
            outcomes = new[] { approval is null ? null : "Approve", allowed.Contains("Reject", StringComparer.Ordinal) ? "Reject" : null }
                .Where(outcome => outcome is not null).ToArray(),
            savedImages = saved,
            csrfToken = ticket.CsrfToken,
            expiresAt = ticket.ExpiresAt,
        });
    }

    private static async Task<IResult> PageAsync(int page, HttpContext context, EmailApprovals approvals,
        IWorkflows workflows, IAudit audit)
    {
        if (page < 1) return Results.NotFound(new { error = "not_found" });
        var (ticket, error) = await ResolveActiveAsync(context, approvals, workflows, audit);
        if (error is not null) return error;
        if (ticket is null) return Unauthorized();
        var result = await workflows.GetSignaturePageAsync(ticket.ApplicationId, ticket.HumanTaskId,
            ticket.ApproverId, [], page, context.RequestAborted, ticket.Token.Binding);
        if (result.Outcome == AttachmentOutcome.Unavailable)
            return Results.Json(new { error = "document_store_unavailable" }, statusCode: 503);
        if (result.Outcome != AttachmentOutcome.Ok || result.Bytes is null)
            return Results.NotFound(new { error = "not_found" });
        await SafeAuditAsync(audit, new AuditEvent("email_approval.document_viewed", ticket.ApproverId.ToString(),
            new Dictionary<string, string?>
            {
                ["applicationId"] = ticket.ApplicationId.ToString(),
                ["humanTaskId"] = ticket.HumanTaskId.ToString(),
                ["approverId"] = ticket.ApproverId.ToString(),
                ["page"] = page.ToString(),
            }));
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'";
        if (result.IntentId is { } intentId)
            context.Response.Headers["X-Signature-Intent"] = intentId.ToString();
        return Results.Bytes(result.Bytes, result.ContentType ?? "image/png");
    }

    private static async Task<IResult> DecisionAsync(RejectRequest body, HttpContext context,
        EmailApprovals approvals, IWorkflows workflows, IAudit audit)
    {
        var rawTicket = context.Request.Cookies[CookieName];
        var ticket = await approvals.ResolveTicketAsync(rawTicket ?? "", context.RequestAborted);
        if (ticket is null) return Unauthorized();
        if (!HostMatches(context, ticket.ApplicationId)) return Unauthorized();
        if (!CsrfMatches(context, ticket.CsrfToken)) return Forbidden("csrf_required");
        if (!OriginMatches(context)) return Forbidden("origin_mismatch");
        var now = DateTimeOffset.UtcNow;

        // A retried POST from the same still-valid session returns the existing receipt.
        if (ticket.Token.ConsumedAt is not null && ticket.Token.ConsumedTicketId == ticket.Id
            && ticket.DecidedAt is not null && ticket.ExpiresAt > now)
            return await ReceiptResultAsync(ticket, workflows, audit, context);

        var (active, error) = await ResolveActiveAsync(context, approvals, workflows, audit);
        if (error is not null) return error;
        if (active is null || active.Id != ticket.Id) return Unauthorized();

        var decision = body.Outcome?.Trim().ToLowerInvariant();
        var reject = decision == "reject";
        if (!reject && decision != "approve" && decision != "accept")
            return Results.BadRequest(new { error = "invalid_outcome" });
        var step = await workflows.GetTaskAsync(ticket.ApplicationId, ticket.HumanTaskId, ticket.ApproverId, [],
            context.RequestAborted);
        if (step is null) return InvalidSession();

        string outcome;
        string? comment = null;
        SignatureSubmission? signature = null;
        if (reject)
        {
            if (!step.Task.AllowedOutcomes.Contains(HumanTaskOutcomes.Reject, StringComparer.Ordinal))
                return Results.BadRequest(new { error = "invalid_outcome" });
            comment = string.IsNullOrWhiteSpace(body.Comment) ? null : body.Comment.Trim();
            if (comment is null) return Results.BadRequest(new { error = "comment_required" });
            outcome = HumanTaskOutcomes.Reject;
        }
        else
        {
            if (ResolveApprovalOutcome(step.Task.AllowedOutcomes) is not { } approval)
                return Results.BadRequest(new { error = "invalid_outcome" });
            outcome = approval;
            if (body.Signature is not { } submitted || string.IsNullOrWhiteSpace(submitted.Method))
                return Results.BadRequest(new { error = "signature_required" });
            Guid? savedImageId = null;
            if (!string.IsNullOrWhiteSpace(submitted.SavedImageId))
            {
                if (!Guid.TryParse(submitted.SavedImageId, out var parsed)) return Results.BadRequest(new { error = "invalid_signature" });
                savedImageId = parsed;
            }
            Guid? intentId = null;
            if (!string.IsNullOrWhiteSpace(submitted.IntentId))
            {
                if (!Guid.TryParse(submitted.IntentId, out var parsedIntent)) return Results.BadRequest(new { error = "invalid_signature" });
                intentId = parsedIntent;
            }
            signature = new SignatureSubmission(submitted.Method, submitted.ImageBase64, savedImageId,
                submitted.Page, submitted.X, submitted.Y, intentId);
        }

        var decisionContext = new EmailApprovalDecision(ticket.TokenId, ticket.Token.TokenHash, ticket.Id,
            ticket.ApproverId, ticket.Token.AssignmentRevision, ticket.Token.Binding);
        var completed = await workflows.CompleteTask(ticket.ApplicationId, ticket.HumanTaskId,
            ticket.ApproverId, [], ticket.Token.AssignmentRevision, outcome, data: null, comment,
            context.RequestAborted, transaction: null, signature, ticket.ApproverId.ToString(), decisionContext);
        switch (completed.Status)
        {
            case TaskCompletionStatus.Completed:
                return await ReceiptResultAsync(ticket, workflows, audit, context);
            case TaskCompletionStatus.EmailApprovalRefused:
                await SafeAuditAsync(audit, RefusalEvent("invalid_link", ticket.ApplicationId,
                    ticket.HumanTaskId, ticket.ApproverId));
                return InvalidSession();
            case TaskCompletionStatus.SignatureRequired:
                return Results.BadRequest(new { error = "signature_required" });
            case TaskCompletionStatus.SignatureRefused:
                return Results.BadRequest(new { error = "signature_refused", code = completed.Error });
            case TaskCompletionStatus.SignatureUnavailable:
                return Results.Json(new { error = "document_store_unavailable" }, statusCode: 503);
            case TaskCompletionStatus.CommentRequired:
                return Results.BadRequest(new { error = "comment_required" });
            case TaskCompletionStatus.CommentTooLong:
                return Results.BadRequest(new { error = "comment_too_long" });
            default:
                if (completed.Status is TaskCompletionStatus.StaleRevision or TaskCompletionStatus.Denied
                    or TaskCompletionStatus.Excluded or TaskCompletionStatus.NotFound)
                {
                    await approvals.InvalidateTokenAsync(ticket.TokenId, "task_changed", context.RequestAborted);
                    await approvals.InvalidateTicketAsync(ticket.Id, "task_changed", context.RequestAborted);
                    await SafeAuditAsync(audit, RefusalEvent("task_changed", ticket.ApplicationId,
                        ticket.HumanTaskId, ticket.ApproverId));
                }
                return InvalidSession();
        }
    }

    private static async Task<IResult> ReceiptAsync(HttpContext context, EmailApprovals approvals,
        IWorkflows workflows, IAudit audit)
    {
        var rawTicket = context.Request.Cookies[CookieName];
        var ticket = await approvals.ResolveTicketAsync(rawTicket ?? "", context.RequestAborted);
        if (ticket is null) return Unauthorized();
        if (!HostMatches(context, ticket.ApplicationId)) return Unauthorized();
        var now = DateTimeOffset.UtcNow;
        if (ticket.ExpiresAt <= now) return Unauthorized();
        if (ticket.InvalidationReason != "decision" || ticket.Token.ConsumedTicketId != ticket.Id)
            return Unauthorized();
        return await ReceiptResultAsync(ticket, workflows, audit, context);
    }

    private static async Task<IResult> ReceiptResultAsync(EmailApprovalTicketContext ticket,
        IWorkflows workflows, IAudit audit, HttpContext context)
    {
        var receipt = await workflows.GetEmailApprovalReceiptAsync(ticket.ApplicationId, ticket.HumanTaskId,
            ticket.ApproverId, context.RequestAborted);
        if (receipt is null) return InvalidSession();
        await SafeAuditAsync(audit, new AuditEvent("email_approval.receipt_viewed", ticket.ApproverId.ToString(),
            new Dictionary<string, string?>
            {
                ["applicationId"] = receipt.ApplicationId.ToString(),
                ["humanTaskId"] = receipt.HumanTaskId.ToString(),
                ["approverId"] = receipt.ApproverId.ToString(),
            }));
        return Results.Ok(new
        {
            outcome = receipt.Outcome,
            decision = receipt.Decision,
            completedAt = receipt.CompletedAt,
            approverId = receipt.ApproverId,
            method = receipt.Method,
            originalSha256 = receipt.OriginalSha256,
            signedSha256 = receipt.SignedSha256,
            signedDocumentId = receipt.SignedDocumentId,
            signedFileId = receipt.SignedFileId,
            commentRef = receipt.CommentRef,
        });
    }

    // Revalidate the ticket lineage on every document/outcome/receipt request: expiry,
    // active token, enrollment revision and the exact task/source binding.
    private static async Task<(EmailApprovalTicketContext? Ticket, IResult? Error)> ResolveActiveAsync(
        HttpContext context, EmailApprovals approvals, IWorkflows workflows, IAudit audit)
    {
        var rawTicket = context.Request.Cookies[CookieName];
        var ticket = await approvals.ResolveTicketAsync(rawTicket ?? "", context.RequestAborted);
        if (ticket is null) return (null, Unauthorized());
        if (!HostMatches(context, ticket.ApplicationId))
        {
            await SafeAuditAsync(audit, RefusalEvent("wrong_host", ticket.ApplicationId,
                ticket.HumanTaskId, ticket.ApproverId));
            return (null, Unauthorized());
        }
        var now = DateTimeOffset.UtcNow;
        if (ticket.ExpiresAt <= now)
        {
            await approvals.InvalidateTicketAsync(ticket.Id, "expired", context.RequestAborted);
            return (null, Unauthorized());
        }
        if (ticket.InvalidatedAt is not null)
            return (null, Unauthorized());
        var reason = TokenRefusalReason(ticket.Token, now);
        if (reason is not null)
        {
            await approvals.InvalidateTicketAsync(ticket.Id, reason, context.RequestAborted);
            await SafeAuditAsync(audit, RefusalEvent(reason, ticket.ApplicationId, ticket.HumanTaskId,
                ticket.ApproverId));
            return (null, Unauthorized());
        }
        if (!await approvals.IsEnrollmentCurrentAsync(ticket.ApproverId, ticket.EnrollmentRevision,
                context.RequestAborted))
        {
            await approvals.InvalidateTicketAsync(ticket.Id, "seed_rotated", context.RequestAborted);
            await SafeAuditAsync(audit, RefusalEvent("seed_rotated", ticket.ApplicationId,
                ticket.HumanTaskId, ticket.ApproverId));
            return (null, Unauthorized());
        }
        var source = await workflows.ValidateEmailApprovalAsync(ticket.ApplicationId, ticket.HumanTaskId,
            ticket.ApproverId, ticket.Token.AssignmentRevision, ticket.Token.Binding, context.RequestAborted);
        if (source != EmailApprovalSourceStatus.Ok)
        {
            if (source != EmailApprovalSourceStatus.Unavailable)
            {
                var sourceReason = SourceReason(source);
                await approvals.InvalidateTicketAsync(ticket.Id, sourceReason, context.RequestAborted);
                await approvals.InvalidateTokenAsync(ticket.TokenId, sourceReason,
                    context.RequestAborted);
                await SafeAuditAsync(audit, RefusalEvent(sourceReason, ticket.ApplicationId,
                    ticket.HumanTaskId, ticket.ApproverId));
            }
            return (null, source == EmailApprovalSourceStatus.Unavailable
                ? Results.Json(new { error = "document_store_unavailable" }, statusCode: 503)
                : Unauthorized());
        }
        return (ticket, null);
    }

    private static string? TokenRefusalReason(EmailApprovalToken token, DateTimeOffset now)
    {
        if (token.ConsumedAt is not null) return "reused";
        if (token.InvalidatedAt is not null) return "invalidated";
        if (token.ExpiresAt <= now) return "expired";
        return null;
    }

    private static string SourceReason(EmailApprovalSourceStatus status) => status switch
    {
        EmailApprovalSourceStatus.SourceChanged => "source_changed",
        EmailApprovalSourceStatus.AssignmentChanged => "assignment_changed",
        EmailApprovalSourceStatus.ApproverChanged => "wrong_user",
        EmailApprovalSourceStatus.TaskNotOpen => "task_changed",
        EmailApprovalSourceStatus.NotEnabled => "not_enabled",
        EmailApprovalSourceStatus.Unavailable => "document_store_unavailable",
        _ => "refused",
    };

    private static string? ResolveApprovalOutcome(IReadOnlyList<string> allowed)
    {
        if (allowed.Contains("Approve", StringComparer.Ordinal)) return "Approve";
        if (allowed.Contains("Accept", StringComparer.Ordinal)) return "Accept";
        return allowed.FirstOrDefault(outcome =>
            outcome is not (HumanTaskOutcomes.Reject or HumanTaskOutcomes.Return));
    }

    // T16: an approval token/ticket is only honoured on its own Application's host, never on
    // another Application's host or the platform domain.
    private static bool HostMatches(HttpContext context, Guid applicationId) =>
        ApplicationHost.ApplicationOf(context)?.Id == applicationId;

    private static bool LooksLikeToken(string? token) =>
        token is { Length: 43 } && token.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static void SetTicketCookie(HttpContext context, string ticket, DateTimeOffset expires,
        DateTimeOffset now) =>
        context.Response.Cookies.Append(CookieName, ticket, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = SessionCookiePath,
            IsEssential = true,
            MaxAge = expires - now,
            Domain = null,
        });

    private static bool CsrfMatches(HttpContext context, string expected)
    {
        var header = context.Request.Headers[CsrfHeader].ToString();
        if (string.IsNullOrEmpty(header)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header),
            Encoding.UTF8.GetBytes(expected));
    }

    private static bool OriginMatches(HttpContext context)
    {
        if (!context.Request.Headers.Origin.Any()) return true;
        var origin = context.Request.Headers.Origin.ToString();
        return Uri.TryCreate(origin, UriKind.Absolute, out var parsed)
            && Uri.TryCreate($"{context.Request.Scheme}://{context.Request.Host}", UriKind.Absolute,
                out var expected)
            && parsed.UserInfo.Length == 0 && parsed.PathAndQuery == "/" && parsed.Fragment.Length == 0
            && parsed.Scheme == expected.Scheme
            && parsed.IdnHost.Equals(expected.IdnHost, StringComparison.OrdinalIgnoreCase)
            && parsed.Port == expected.Port;
    }

    private static Dictionary<string, string?> Details(Guid applicationId, Guid? adminId, Guid userId,
        string path, string action) => new()
    {
        ["applicationId"] = applicationId == Guid.Empty ? null : applicationId.ToString(),
        ["adminId"] = adminId?.ToString(),
        ["userId"] = userId.ToString(),
        ["path"] = path,
        ["action"] = action,
    };

    private static AuditEvent RefusalEvent(string reason, Guid applicationId, Guid taskId, Guid approverId) =>
        new("email_approval.token_refused", approverId == Guid.Empty ? "anonymous" : approverId.ToString(),
            new Dictionary<string, string?>
            {
                ["applicationId"] = applicationId == Guid.Empty ? null : applicationId.ToString(),
                ["humanTaskId"] = taskId == Guid.Empty ? null : taskId.ToString(),
                ["approverId"] = approverId == Guid.Empty ? null : approverId.ToString(),
                ["reason"] = reason,
            });

    private static async Task SafeAuditAsync(IAudit audit, AuditEvent auditEvent)
    {
        try
        {
            await audit.Record(auditEvent);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A refusal audit failure must never turn a refusal into an acceptance.
        }
    }

    private static IResult GenericFailure() => Results.BadRequest(new { error = "verification_failed" });
    private static IResult Unauthorized() => Results.Json(new { error = "invalid_session" }, statusCode: 401);
    private static IResult Forbidden(string error) => Results.Json(new { error }, statusCode: 403);
    private static IResult InvalidSession() => Results.BadRequest(new { error = "invalid_session" });

    public static string VerifyPartitionKey(HttpContext context)
    {
        var segments = (context.Request.Path.Value ?? "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        // /api/sign/{token}/verify -> the token is the segment before "verify"; never keep it
        // in the limiter key in clear text.
        var token = segments.Length >= 2 && segments[^1] is "verify" or "confirm"
            ? segments[^2]
            : segments.LastOrDefault() ?? "";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16];
        var client = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"{client}:{hash}";
    }
}
