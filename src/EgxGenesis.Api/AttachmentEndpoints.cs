using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace EgxGenesis.Api;

/// <summary>
/// Attachments over HTTP (ADR-0028, issue #79): an upload lands in quarantine and the Form
/// keeps its id; the scanner's Clean verdict — nothing else — opens the authorized download.
/// A pending, infected or failed file is 404 to everyone, exactly like a foreign Partner's.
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
            IAttachments attachments) =>
        {
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { code = "not_an_application_host" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await attachments.DownloadAsync(application.Id, actorId, Groups(context), id,
                context.RequestAborted);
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
        // are reported here so the uploader is told, while the download stays a 404.
        app.MapGet("/api/attachments/{id:guid}/status", async (Guid id, HttpContext context,
            IAttachments attachments) =>
        {
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { code = "not_an_application_host" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await attachments.GetStateAsync(application.Id, actorId, Groups(context), id,
                context.RequestAborted);
            return result.Outcome == AttachmentOutcome.Ok
                ? Results.Ok(new { id, scanState = result.ScanState })
                : Results.NotFound(new { code = "attachment_not_found" });
        }).RequireAuthorization(sessionRequired);

        return app;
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
