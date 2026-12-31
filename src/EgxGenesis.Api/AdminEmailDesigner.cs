using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
namespace EgxGenesis.Api;

/// <summary>
/// The Email Approval designer (T11, user decision 2026-12-31): a Platform Admin composes the
/// approval email from fixed blocks in Arabic and English; every save, publish and test send is
/// audited in the same transaction (ADR-0023/0053). Test send goes only to the signed-in
/// Admin's own directory address — there is no recipient field (lead condition). The preview
/// and the stored design never carry a real token: the approval link placeholder is the literal
/// test URL until T9 injects the single-use URL at send time.
/// </summary>
public static class AdminEmailDesigner
{
    public static IEndpointRouteBuilder MapEmailDesignerEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/email-designer")
            .RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapGet("/", async (HttpContext context, EmailDesignStore store) =>
        {
            var rows = await store.GetAsync(context.RequestAborted);
            return Results.Ok(new
            {
                items = rows.Select(row => new
                {
                    row.Status,
                    document = JsonDocument.Parse(row.Document).RootElement,
                    row.UpdatedAt,
                }),
            });
        });

        admin.MapPut("/draft", async (SaveBody body, HttpContext context, EmailDesignStore store,
                IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await SaveAsync("email_design.saved", body, actorId, context, store, audit,
                publish: false);
        });

        admin.MapPost("/publish", async (SaveBody body, HttpContext context, EmailDesignStore store,
                IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await SaveAsync("email_design.published", body, actorId, context, store, audit,
                publish: true);
        });

        // The test email is a real, immediate send to the Admin's own address through the same
        // renderer as the approval email, with the harmless placeholder URL.
        admin.MapPost("/test-send", async (HttpContext context, EmailDesignStore store,
                IRelaySender relay, IDirectory directory, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var document = (await store.GetAsync(context.RequestAborted))
                .FirstOrDefault(row => row.Status == "Published");
            var errors = EmailDesigner.Validate(
                document?.Document ?? EmailDesigner.Serialize(EmailDesigner.DefaultDocument()));
            if (errors.Count > 0)
                return Results.BadRequest(new { error = "invalid_design", messages = errors });

            var to = await directory.FindEmailByIdAsync(actorId, context.RequestAborted);
            if (string.IsNullOrWhiteSpace(to))
                return Results.BadRequest(new { error = "no_directory_email" });
            var published = document is null
                ? EmailDesigner.DefaultDocument()
                : EmailDesigner.Parse(document.Document);
            var (html, text, images) = EmailDesigner.Render(published, EmailDesigner.TestApprovalUrl, "en");
            await relay.SendAsync(new RelayEmail(to, EmailDesigner.ApprovalSubjectEn, text, html, images),
                context.RequestAborted);
            await audit.Record(new AuditEvent("email_design.test_sent", actorId.ToString(),
                new Dictionary<string, string?> { ["to"] = "self" }));
            return Results.Accepted();
        });

        return app;
    }

    public sealed record SaveBody(string Document);

    private static async Task<IResult> SaveAsync(string eventType, SaveBody body, Guid actorId,
        HttpContext context, EmailDesignStore store, IAudit audit, bool publish)
    {
        try
        {
            if (publish)
                await store.PublishAsync(body.Document, actorId, context.RequestAborted);
            else
                await store.SaveDraftAsync(body.Document, actorId, context.RequestAborted);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = "invalid_design", message = exception.Message });
        }
        catch (JsonException)
        {
            return Results.BadRequest(new
            {
                error = "invalid_design",
                message = "The document is not valid JSON.",
            });
        }
        await audit.Record(new AuditEvent(eventType, actorId.ToString(),
            new Dictionary<string, string?> { ["blocks"] = publish ? "published" : "draft" }));
        return Results.NoContent();
    }
}
