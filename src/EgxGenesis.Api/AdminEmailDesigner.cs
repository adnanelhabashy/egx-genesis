using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Api;

/// <summary>
/// The Email Approval designer (T11, user decision 2026-12-31): a Platform Admin composes the
/// approval email from fixed blocks in Arabic and English; every save, publish and test send is
/// audited. The design change and its audit row commit in ONE transaction (T17: a published
/// design must never serve without its audit record). Test send goes only to the signed-in
/// Admin's own directory address — there is no recipient field (lead condition) — and renders
/// the Admin's current editor document and selected locale, with the harmless placeholder URL.
/// The CSRF middleware protects every write; the PlatformAdmin policy gates the group.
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
                IConfiguration configuration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await SaveAsync("email_design.saved", "Draft", body, actorId, context, store,
                configuration);
        });

        admin.MapPost("/publish", async (SaveBody body, HttpContext context, EmailDesignStore store,
                IConfiguration configuration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await SaveAsync("email_design.published", "Published", body, actorId, context,
                store, configuration);
        });

        // The test email is an immediate, non-durable send for layout checking: the Admin's own
        // current editor document and selected locale, the placeholder URL, self address only.
        // The audit row commits BEFORE the send so an email can never leave unrecorded (T17);
        // a send that fails after the committed audit is surfaced to the Admin as an error.
        admin.MapPost("/test-send", async (HttpContext context, TestSendBody body, EmailDesignStore store,
                IRelaySender relay, IDirectory directory, IAudit audit, IConfiguration configuration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var language = body.Locale == "ar" ? "ar" : "en";
            var document = (await store.GetAsync(context.RequestAborted))
                .FirstOrDefault(row => row.Status == "Published");
            var documentJson = body.Document ?? document?.Document
                ?? EmailDesigner.Serialize(EmailDesigner.DefaultDocument());
            var errors = EmailDesigner.Validate(documentJson);
            if (errors.Count > 0)
                return Results.BadRequest(new { error = "invalid_design", messages = errors });

            var to = await directory.FindEmailByIdAsync(actorId, context.RequestAborted);
            if (string.IsNullOrWhiteSpace(to))
                return Results.BadRequest(new { error = "no_directory_email" });
            var rendered = EmailDesigner.Parse(documentJson);
            var (html, text, images) = EmailDesigner.Render(
                rendered, EmailDesigner.TestApprovalUrl, language);
            var subject = language == "ar"
                ? EmailDesigner.ApprovalSubjectAr : EmailDesigner.ApprovalSubjectEn;

            await audit.Record(new AuditEvent("email_design.test_sent", actorId.ToString(),
                new Dictionary<string, string?> { ["to"] = "self", ["language"] = language }));
            await relay.SendAsync(new RelayEmail(to, subject, text, html, images),
                context.RequestAborted);
            return Results.Accepted();
        });

        return app;
    }

    public sealed record SaveBody(string Document);
    public sealed record TestSendBody(string? Document, string? Locale);

    /// <summary>The one-transaction design write (T17): the upsert and the audit INSERT share
    /// the connection's transaction, so an audit-store failure rolls the design change back
    /// and nothing serves unaudited. <paramref name="auditAppend"/> is a seam the tests use to
    /// prove the rollback.</summary>
    public static async Task<IResult> SaveAsync(string eventType, string status, SaveBody body,
        Guid actorId, HttpContext context, EmailDesignStore store, IConfiguration configuration,
        Func<NpgsqlConnection, CancellationToken, Task>? auditAppend = null)
    {
        try
        {
            var connectionString = configuration["Audit:ConnectionString"]
                ?? throw new InvalidOperationException("Audit:ConnectionString is required.");
            await ApplicationScope.RunAsync(connectionString, null, null, PartnerScope.Internal,
                async connection =>
                {
                    await store.UpsertAsync(status, body.Document, actorId, connection,
                        context.RequestAborted);
                    if (auditAppend is not null)
                    {
                        await auditAppend(connection, context.RequestAborted);
                    }
                    else
                    {
                        await using var audit = new NpgsqlCommand(
                            """
                            INSERT INTO audit.audit_records (event_type, actor, details)
                            VALUES ($1, $2, $3::jsonb)
                            """, connection);
                        audit.Parameters.AddWithValue(eventType);
                        audit.Parameters.AddWithValue(actorId.ToString());
                        audit.Parameters.AddWithValue(JsonSerializer.Serialize(
                            new Dictionary<string, string?> { ["blocks"] = status == "Published" ? "published" : "draft" }));
                        await audit.ExecuteNonQueryAsync(context.RequestAborted);
                    }
                    return 0;
                });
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
        return Results.NoContent();
    }
}
