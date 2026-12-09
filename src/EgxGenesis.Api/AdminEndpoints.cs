using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;

namespace EgxGenesis.Api;

/// <summary>
/// Platform administration (issue #59, ADR-0015): the Admin — the platform-wide role — creates
/// Applications and grants Membership with its per-Application design-time roles. Every grant
/// is written to the tamper-evident audit (ADR-0023), including grants to an Admin themselves:
/// Admin power covers administration, never Business Records by default.
/// </summary>
public static class AdminEndpoints
{
    public const string PlatformAdminPolicy = "PlatformAdmin";

    /// <summary>The directory group whose members hold the platform-wide Admin role
    /// (ADR-0015, ADR-0016); surfaces as the "groups" claim.</summary>
    public const string PlatformAdminGroup = DesignTimeAuthorization.AdminGroup;

    public sealed record CreateApplicationRequest(string Slug, string Name);
    public sealed record GrantMembershipRequest(bool Creator, bool Reviewer);

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(PlatformAdminPolicy);

        admin.MapPost("/applications", async (
            CreateApplicationRequest body, HttpContext context, IApplications applications) =>
        {
            var slug = body.Slug ?? "";
            if (!ApplicationHost.IsValidSlug(slug) || string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new
                {
                    error = "invalid_application",
                    message = "A lowercase DNS-label slug and a non-empty name are required.",
                });

            var created = await applications.CreateAsync(slug, body.Name.Trim(), context.RequestAborted);
            if (created is null)
                return Results.Conflict(new { error = "slug_taken" });

            await BffEndpoints.RecordAuditAsync(context, context.User, "application.created",
                new Dictionary<string, string?>
                {
                    ["application"] = created.Slug,
                    ["name"] = created.Name,
                });
            return Results.Created($"/api/admin/applications/{created.Slug}",
                new { created.Id, created.Slug, created.Name });
        });

        admin.MapPut("/applications/{slug}/memberships/{userId:guid}", async (
            string slug, Guid userId, GrantMembershipRequest body,
            HttpContext context, IApplications applications, IAccess access) =>
        {
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await access.GrantMembershipAsync(application.Id, userId, body.Creator, body.Reviewer,
                context.RequestAborted);
            // shortcut: grant-then-audit — an audit outage fails this request loudly but cannot
            // roll the grant back; the transactional outbox (IAudit.Enqueue) closes that gap.
            await BffEndpoints.RecordAuditAsync(context, context.User, "membership.granted",
                new Dictionary<string, string?>
                {
                    ["application"] = application.Slug,
                    ["user"] = userId.ToString(),
                    ["creator"] = body.Creator.ToString(),
                    ["reviewer"] = body.Reviewer.ToString(),
                });
            return Results.NoContent();
        });

        return app;
    }
}
