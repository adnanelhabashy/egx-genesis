using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace EgxGenesis.Api;

/// <summary>
/// Attachments over HTTP (ADR-0028, issue #79): an upload lands in quarantine and the Form
/// keeps its id; the scanner's Clean verdict — nothing else — opens the authorized download.
/// A pending, infected or failed file is 404 to everyone, exactly like a foreign Partner's.
/// ADR-0059: once Mayan is configured, every read (download, preview, OCR, versions, details,
/// search) runs the same Genesis authorization first and is fetched from Mayan server-side;
/// a task-scoped request carries the task pin resolved by Workflows.
/// </summary>
public static class AttachmentEndpoints
{
    public const string UploadPolicy = "attachments-upload";

    public static IEndpointRouteBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapPost("/api/attachments", async (HttpContext context, IAttachments attachments) =>
            {
                if (ApplicationHost.ApplicationOf(context) is not { } application)
                    return Results.NotFound(new { code = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var field = context.Request.Query["field"].ToString();
                var recordId = Parse(context.Request.Query["recordId"]);
                var startId = Parse(context.Request.Query["startId"]);
                // A start-Form upload must name the Entry Point's Entity so the module can
                // require create and the field write before anything is quarantined.
                var entity = context.Request.Query["entity"].ToString();
                if (string.IsNullOrWhiteSpace(field) || (recordId is null) == (startId is null)
                    || (startId is not null && string.IsNullOrWhiteSpace(entity)))
                    return Results.BadRequest(new { code = "invalid_request" });
                if (!context.Request.HasFormContentType)
                    return Results.BadRequest(new { code = "invalid_request" });

                IFormCollection form;
                try
                {
                    form = await context.Request.ReadFormAsync(context.RequestAborted);
                }
                catch (InvalidDataException)
                {
                    return Results.BadRequest(new { code = "invalid_request" });
                }

                var file = form.Files.GetFile("file");
                if (file is null || file.Length == 0)
                    return Results.BadRequest(new { code = "invalid_file" });
                if (file.Length > AttachmentContent.MaxBytes)
                    return Results.Json(new { code = "payload_too_large" },
                        statusCode: StatusCodes.Status413PayloadTooLarge);

                await using var content = file.OpenReadStream();
                var result = await attachments.UploadAsync(application.Id, actorId, Groups(context),
                    entity, recordId, startId, field, file.FileName, file.ContentType, content,
                    context.RequestAborted);
                return UploadResult(result);
            })
            .RequireAuthorization(sessionRequired)
            .RequireRateLimiting(UploadPolicy);

        app.MapGet("/api/attachments/{id:guid}", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.DownloadAsync(scope.ApplicationId, scope.ActorId,
                scope.Groups, id, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok || result.Content is null)
                return Results.NotFound(new { code = "attachment_not_found" });

            // The stored type (from the bytes) and the attachment disposition are the whole
            // point (#79 step 4): nosniff, no inline rendering, no caching.
            context.Response.Headers.ContentDisposition =
                $"attachment; filename*=UTF-8''{Uri.EscapeDataString(result.FileName ?? "attachment")}";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(result.Content, result.ContentType ?? "application/octet-stream",
                enableRangeProcessing: false);
        }).RequireAuthorization(sessionRequired);

        // The Form component polls this while an upload is quarantined; Infected and Failed
        // are reported here so the uploader is told, while the download stays a 404. With
        // Mayan configured, documentState reports Stored / Processing / Failed (ADR-0059).
        app.MapGet("/api/attachments/{id:guid}/status", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.GetStateAsync(scope.ApplicationId, scope.ActorId,
                scope.Groups, id, context.RequestAborted, pin);
            return result.Outcome == AttachmentOutcome.Ok
                ? Results.Ok(new { id, scanState = result.ScanState, documentState = result.DocumentState })
                : Results.NotFound(new { code = "attachment_not_found" });
        }).RequireAuthorization(sessionRequired);

        app.MapGet("/api/attachments/{id:guid}/preview", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.PreviewAsync(scope.ApplicationId, scope.ActorId, scope.Groups,
                id, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok || result.Content is null)
                return Results.NotFound(new { code = "attachment_not_found" });
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Bytes(result.Content,
                result.ContentType ?? "application/octet-stream", enableRangeProcessing: false);
        }).RequireAuthorization(sessionRequired);

        app.MapGet("/api/attachments/{id:guid}/versions", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.VersionsAsync(scope.ApplicationId, scope.ActorId, scope.Groups,
                id, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok)
                return Results.NotFound(new { code = "attachment_not_found" });
            NoStore(context);
            return Results.Ok(new
            {
                versions = result.Versions!.Select(version => new
                {
                    id = version.Id,
                    timestamp = version.Timestamp,
                    comment = version.Comment,
                    active = version.Active,
                }),
            });
        }).RequireAuthorization(sessionRequired);

        app.MapGet("/api/attachments/{id:guid}/ocr", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.OcrAsync(scope.ApplicationId, scope.ActorId, scope.Groups,
                id, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok)
                return Results.NotFound(new { code = "attachment_not_found" });
            NoStore(context);
            return Results.Ok(new { text = result.Text ?? "" });
        }).RequireAuthorization(sessionRequired);

        // Metadata, tags, retention fields (as stored in Mayan) and GPG file signature state.
        app.MapGet("/api/attachments/{id:guid}/details", async (Guid id, HttpContext context,
            IAttachments attachments, IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var (pin, pinOk) = await ResolvePinAsync(context, scope.ApplicationId, scope.ActorId,
                workflows, id, scope.Groups);
            if (!pinOk) return NotFound();
            var result = await attachments.DetailsAsync(scope.ApplicationId, scope.ActorId, scope.Groups,
                id, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok || result.Details is null)
                return Results.NotFound(new { code = "attachment_not_found" });
            var details = result.Details;
            NoStore(context);
            return Results.Ok(new
            {
                label = details.Label,
                language = details.Language,
                documentTypeId = details.DocumentTypeId,
                versions = details.Versions.Select(version => new
                {
                    id = version.Id,
                    timestamp = version.Timestamp,
                    comment = version.Comment,
                    active = version.Active,
                }),
                metadata = details.Metadata.Select(value => new
                {
                    name = value.Name,
                    label = value.Label,
                    value = value.Value,
                }),
                tags = details.Tags.Select(tag => new { label = tag.Label, color = tag.Color }),
                retention = new
                {
                    trashTimePeriod = details.Retention.TrashPeriod,
                    trashTimeUnit = details.Retention.TrashUnit,
                    deleteTimePeriod = details.Retention.DeletePeriod,
                    deleteTimeUnit = details.Retention.DeleteUnit,
                },
                fileSignatures = details.Signatures.Select(signature => new
                {
                    signatureId = signature.SignatureId,
                    fileName = signature.FileName,
                    status = signature.Status,
                }),
            });
        }).RequireAuthorization(sessionRequired);

        // Full-text search over this Application's stored Attachments; each hit is
        // re-authorized through the same Record/field/Partner/step rule before returning.
        app.MapGet("/api/attachments/search", async (HttpContext context, IAttachments attachments,
            IWorkflows workflows) =>
        {
            if (RequestScope(context) is not { } scope) return Results.Forbid();
            var query = context.Request.Query["q"].ToString();
            if (string.IsNullOrWhiteSpace(query) || query.Length > 200)
                return Results.BadRequest(new { code = "invalid_query" });
            TaskAttachmentPin? pin = null;
            var taskText = context.Request.Query["taskId"].ToString();
            if (!string.IsNullOrWhiteSpace(taskText))
            {
                if (!Guid.TryParse(taskText, out var taskId))
                    return Results.NotFound(new { code = "attachment_not_found" });
                pin = await workflows.ResolveTaskScopeAsync(scope.ApplicationId, taskId, scope.ActorId,
                    scope.Groups, context.RequestAborted);
                if (pin is null) return NotFound();
            }
            var result = await attachments.SearchAsync(scope.ApplicationId, scope.ActorId, scope.Groups,
                query, 20, context.RequestAborted, pin);
            if (result.Outcome == AttachmentOutcome.Unavailable) return Unavailable();
            if (result.Outcome != AttachmentOutcome.Ok)
                return Results.Ok(new { hits = Array.Empty<object>() });
            NoStore(context);
            return Results.Ok(new
            {
                hits = result.Hits!.Select(hit => new
                {
                    attachmentId = hit.AttachmentId,
                    fileName = hit.FileName,
                    contentType = hit.ContentType,
                }),
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private sealed record RequestScopeValue(Guid ApplicationId, Guid ActorId, string[] Groups);

    private static RequestScopeValue? RequestScope(HttpContext context)
    {
        if (ApplicationHost.ApplicationOf(context) is not { } application) return null;
        if (ActorAuthorization.ActorId(context) is not { } actorId) return null;
        return new RequestScopeValue(application.Id, actorId, Groups(context));
    }

    private static async Task<(TaskAttachmentPin? Pin, bool Ok)> ResolvePinAsync(HttpContext context,
        Guid applicationId, Guid actorId, IWorkflows workflows, Guid attachmentId, string[] groups)
    {
        var taskText = context.Request.Query["taskId"].ToString();
        if (string.IsNullOrWhiteSpace(taskText)) return (null, true);
        if (!Guid.TryParse(taskText, out var taskId)) return (null, false);
        var pin = await workflows.ResolveTaskAttachmentAsync(applicationId, taskId, actorId, groups,
            attachmentId, context.RequestAborted);
        return pin is null ? (null, false) : (pin, true);
    }

    private static IResult NotFound() => Results.NotFound(new { code = "attachment_not_found" });

    private static IResult Unavailable() => Results.Json(new { code = "document_store_unavailable" },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.CacheControl = "private, no-store";
    }

    private static IResult UploadResult(AttachmentUploadResult result) => result.Outcome switch
    {
        AttachmentOutcome.Ok => Results.Created($"/api/attachments/{result.Id}",
            new { id = result.Id, scanState = "Quarantined" }),
        AttachmentOutcome.NotFound => Results.NotFound(new { code = "record_not_found" }),
        AttachmentOutcome.Denied => Results.Json(new { code = "forbidden" },
            statusCode: StatusCodes.Status403Forbidden),
        _ => result.ErrorCode is "payload_too_large" or "quota_exceeded"
            ? Results.Json(new { code = result.ErrorCode }, statusCode: StatusCodes.Status413PayloadTooLarge)
            : result.ErrorCode == "unsupported_type"
                ? Results.Json(new { code = result.ErrorCode },
                    statusCode: StatusCodes.Status415UnsupportedMediaType)
                : Results.BadRequest(new { code = result.ErrorCode ?? "invalid_request" }),
    };

    private static Guid? Parse(string value) =>
        Guid.TryParse(value, out var id) ? id : null;

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}
