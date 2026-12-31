using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace EgxGenesis.Api;

/// <summary>T8 Saved Signature Images: owner-only store, encrypted at rest with a key by
/// Secret Reference. The owner (the authenticated user of the Application host) lists,
/// uploads, previews and deletes only their own images; another user's id is a uniform 404.</summary>
public static class SignatureEndpoints
{
    public static IEndpointRouteBuilder MapSignatureEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var group = app.MapGroup("/api/signatures/images").RequireAuthorization(sessionRequired);

        group.MapGet("", async (HttpContext context, ISignatures signatures) =>
        {
            if (Scope(context) is not { } scope) return Results.Forbid();
            var images = await signatures.ListImagesAsync(scope.ApplicationId, scope.ActorId,
                context.RequestAborted);
            return Results.Ok(new
            {
                images = images.Select(image => new
                {
                    id = image.Id,
                    contentType = image.ContentType,
                    width = image.Width,
                    height = image.Height,
                    sizeBytes = image.SizeBytes,
                    createdAt = image.CreatedAt,
                }),
            });
        });

        group.MapPost("", async (HttpContext context, ISignatures signatures) =>
        {
            if (Scope(context) is not { } scope) return Results.Forbid();
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { error = "invalid_request" });
            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "invalid_image" });
            if (file.Length > SignatureImages.MaxInputBytes)
                return Results.Json(new { error = "payload_too_large" },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            using var buffer = new MemoryStream();
            await using (var stream = file.OpenReadStream())
                await stream.CopyToAsync(buffer, context.RequestAborted);
            if (buffer.Length > SignatureImages.MaxInputBytes)
                return Results.Json(new { error = "payload_too_large" },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            try
            {
                var result = await signatures.SaveImageAsync(scope.ApplicationId, scope.ActorId,
                    buffer.ToArray(), context.RequestAborted);
                if (!result.Ok || result.Image is null)
                    return Results.BadRequest(new { error = result.ErrorCode ?? "invalid_image" });
                var image = result.Image;
                return Results.Created($"/api/signatures/images/{image.Id}", new
                {
                    id = image.Id,
                    contentType = image.ContentType,
                    width = image.Width,
                    height = image.Height,
                    sizeBytes = image.SizeBytes,
                    createdAt = image.CreatedAt,
                });
            }
            catch (InvalidOperationException)
            {
                return Results.Json(new { error = "signature_image_store_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireRateLimiting(AttachmentEndpoints.UploadPolicy);

        group.MapGet("/{imageId:guid}", async (Guid imageId, HttpContext context, ISignatures signatures) =>
        {
            if (Scope(context) is not { } scope) return Results.Forbid();
            var image = await signatures.GetImageAsync(scope.ApplicationId, scope.ActorId, imageId,
                context.RequestAborted);
            if (image is null) return Results.NotFound(new { error = "signature_image_not_found" });
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Bytes(image.Bytes, image.Info.ContentType);
        });

        group.MapDelete("/{imageId:guid}", async (Guid imageId, HttpContext context, ISignatures signatures) =>
        {
            if (Scope(context) is not { } scope) return Results.Forbid();
            var deleted = await signatures.DeleteImageAsync(scope.ApplicationId, scope.ActorId, imageId,
                context.RequestAborted);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { error = "signature_image_not_found" });
        });

        return app;
    }

    private sealed record RequestScopeValue(Guid ApplicationId, Guid ActorId);

    private static RequestScopeValue? Scope(HttpContext context)
    {
        if (ApplicationHost.ApplicationOf(context) is not { } application) return null;
        if (ActorAuthorization.ActorId(context) is not { } actorId) return null;
        return new RequestScopeValue(application.Id, actorId);
    }
}
