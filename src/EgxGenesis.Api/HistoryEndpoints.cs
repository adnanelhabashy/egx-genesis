using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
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
                IWorkflowHistory history, IPartnerScope partnerScope) =>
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
                var scope = await partnerScope.ResolveAsync(application.Id, actorId, groups,
                    context.RequestAborted);
                // #530: a Partner learns no EGX staff names; its people see only their own.
                var names = await ActorNamesAsync(context, steps.Select(step => step.ActorId).OfType<Guid>()
                    .Where(id => scope.Mode == PartnerScope.Internal.Mode || id == actorId));
                return Results.Ok(new
                {
                    entries = steps.Select(step => new
                    {
                        at = step.At.ToUniversalTime(),
                        step = step.Step,
                        actor = step.ActorId,
                        actorName = step.ActorId is { } stepActor ? names.GetValueOrDefault(stepActor) : null,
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

    // A user the directory no longer knows, or a directory that is down, leaves the name out:
    // the history itself must still open.
    private static async Task<Dictionary<Guid, string?>> ActorNamesAsync(HttpContext context, IEnumerable<Guid> ids)
    {
        var names = await Task.WhenAll(ids.Distinct().Select(async id =>
        {
            DirectoryUser? user = null;
            try
            {
                // Resolving the directory itself fails where none is configured.
                if (context.RequestServices.GetService<IDirectory>() is { } directory)
                    user = await directory.FindUserByIdAsync(id, context.RequestAborted);
            }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested) { }
            return (Id: id, Name: user?.Name ?? user?.Username);
        }));
        return names.ToDictionary(entry => entry.Id, entry => entry.Name);
    }
}

public sealed record SubmissionSummary(
    int SubmissionNo, DateTimeOffset SubmittedAt, ReceiptSummary Receipt,
    IReadOnlyList<AttachmentLink> Attachments);

public sealed record ReceiptSummary(string ReceiptRef, string ContentSha256);

public sealed record AttachmentLink(
    Guid Id, string FileName, long Size, string ContentType, string DownloadUrl);
