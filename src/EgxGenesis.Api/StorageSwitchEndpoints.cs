using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api;

/// <summary>#100 / ADR-0009: a Reviewer (or Admin) requests and approves a one-way Record Store →
/// Managed Table switch; the platform Admin starts, resumes and cuts it over. Reverse switches
/// and unapproved starts are refused with the contract's error codes.</summary>
public static class StorageSwitchEndpoints
{
    public static IEndpointRouteBuilder MapStorageSwitchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/design/applications/{slug}/entities/{entity}/storage-switch",
            async (string slug, string entity, HttpContext context, IApplications applications,
                IAccess access, IStorageSwitches switches) =>
            {
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (await applications.FindBySlugAsync(slug, context.RequestAborted) is not { } application)
                    return Results.NotFound(new { error = "unknown_application" });
                if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                    return Results.Forbid();
                return await RunAsync(async () =>
                    Results.Created($"/api/admin/storage-switches/{application.Id}/{entity}",
                        await switches.RequestAsync(application.Id, actorId, entity, context.RequestAborted)));
            });

        // #503: the Admin area lists an Application's switches; a Reviewer reads one at a time, below.
        app.MapGet("/api/admin/storage-switches/{applicationId:guid}", async (Guid applicationId,
            HttpContext context, IApplications applications, IStorageSwitches switches) =>
        {
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            var items = await switches.ListAsync(applicationId, context.RequestAborted);
            return Results.Ok(new { items = items.Select(item => new { item.Entity, item.State }) });
        }).RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        var admin = app.MapGroup("/api/admin/storage-switches/{applicationId:guid}/{entity}");
        admin.MapPost("/approve", async (Guid applicationId, string entity, HttpContext context,
            IApplications applications, IAccess access, IStorageSwitches switches) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, applicationId, actorId, m => m.Reviewer))
                return Results.Forbid();
            return await RunAsync(async () =>
                Results.Ok(await switches.ApproveAsync(applicationId, actorId, entity, context.RequestAborted)));
        });

        admin.MapGet("/", async (Guid applicationId, string entity, HttpContext context,
            IAccess access, IStorageSwitches switches) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (!await ActorAuthorization.MayAsync(context, access, applicationId, actorId, m => m.Reviewer))
                return Results.Forbid();
            if (await switches.GetAsync(applicationId, entity, context.RequestAborted) is not { } status)
                return Results.NotFound(new { error = "switch_not_found" });
            var mismatched = await switches.GetMismatchedIdsAsync(applicationId, entity, context.RequestAborted);
            return Results.Ok(new
            {
                status.ApplicationId,
                status.Entity,
                status.State,
                status.RequestedBy,
                status.ApprovedBy,
                status.StartedAt,
                status.CutOverAt,
                status.FinishedAt,
                mismatchedIds = mismatched,
            });
        });

        admin.MapPost("/start", async (Guid applicationId, string entity, HttpContext context,
            IStorageSwitches switches) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await RunAsync(async () =>
                Results.Ok(await switches.StartAsync(applicationId, actorId, entity, context.RequestAborted)));
        }).RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapPost("/resume", async (Guid applicationId, string entity, HttpContext context,
            IStorageSwitches switches) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await RunAsync(async () =>
                Results.Ok(await switches.ResumeAsync(applicationId, actorId, entity, context.RequestAborted)));
        }).RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapPost("/cut-over", async (Guid applicationId, string entity, HttpContext context,
            IStorageSwitches switches) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return await RunAsync(async () =>
                Results.Ok(await switches.CutOverAsync(applicationId, actorId, entity, context.RequestAborted)));
        }).RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        return app;
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StorageSwitchException exception)
        {
            return Results.Json(new { error = exception.Code, message = exception.Message },
                statusCode: exception.StatusCode);
        }
    }
}
