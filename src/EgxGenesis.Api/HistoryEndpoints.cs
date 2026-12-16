using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>The Record page's step history (#239): completion events only, never field values.
/// The record's read permission and the caller's Partner scope are checked before any event is
/// read, so a record the caller may not see looks exactly like one that does not exist.</summary>
public static class HistoryEndpoints
{
    public static IEndpointRouteBuilder MapHistoryEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/records/{entity}/{id:guid}/history",
            async (string entity, Guid id, HttpContext context, IRecords records,
                IWorkflowHistory history) =>
            {
                var application = ApplicationHost.ApplicationOf(context);
                if (application is null)
                    return Results.NotFound(new { error = "unknown_application" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
                var read = await records.GetAsync(application.Id, actorId, groups, entity, id,
                    context.RequestAborted);
                if (read.Outcome != RecordOutcome.Ok)
                    return Results.NotFound(new { error = "record_not_found" });

                var steps = await history.RecordStepsAsync(application.Id, id, actorId, groups,
                    context.RequestAborted);
                return Results.Ok(new
                {
                    entries = steps.Select(step => new
                    {
                        at = step.At.ToUniversalTime(),
                        step = step.Step,
                        actor = step.ActorId,
                        outcome = step.Outcome,
                        comment = step.Comment,
                    }),
                });
            })
            .RequireAuthorization(sessionRequired);

        // #241: every Submission of the record with its Receipt and the Attachments the caller
        // may download, newest first. The record's read permission and Partner scope decide
        // first, so another Partner's record looks exactly like one that does not exist.
        app.MapGet("/api/records/{entity}/{id:guid}/submissions",
            async (string entity, Guid id, HttpContext context, IApplications applications, IRecords records,
                ISubmissions submissions) =>
            {
                if (await RecordsEndpoints.RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var groups = RecordsEndpoints.Groups(context);
                var read = await records.GetAsync(application.Id, actorId, groups, entity, id,
                    context.RequestAborted);
                if (read.Outcome != RecordOutcome.Ok)
                    return Results.NotFound(new { error = "record_not_found" });

                var receipts = await submissions.ListAsync(application.Id, actorId, groups, entity, id,
                    take: 100, context.RequestAborted);
                return Results.Ok(new
                {
                    items = receipts.Select(receipt => new SubmissionSummary(
                        receipt.SubmissionNo, receipt.SubmittedAt,
                        new ReceiptSummary(receipt.ReceiptRef, receipt.ContentSha256),
                        receipt.Attachments.Select(attachment =>
                        {
                            var attachmentId = attachment!["id"]!.GetValue<Guid>();
                            return new AttachmentLink(attachmentId,
                                attachment["name"]!.GetValue<string>(),
                                attachment["size"]!.GetValue<long>(),
                                attachment["contentType"]!.GetValue<string>(),
                                $"/api/attachments/{attachmentId}");
                        }).ToList())),
                });
            })
            .RequireAuthorization(sessionRequired);

        return app;
    }
}

public sealed record SubmissionSummary(
    int SubmissionNo, DateTimeOffset SubmittedAt, ReceiptSummary Receipt,
    IReadOnlyList<AttachmentLink> Attachments);

public sealed record ReceiptSummary(string ReceiptRef, string ContentSha256);

public sealed record AttachmentLink(
    Guid Id, string FileName, long Size, string ContentType, string DownloadUrl);
