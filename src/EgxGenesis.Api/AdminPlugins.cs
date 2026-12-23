using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Plugins;

namespace EgxGenesis.Api;

/// <summary>Code plugins (#163, ADR-0056): the Admin lists the installed plugins and enables
/// or disables one per Application. The enablement write and its audit row commit together
/// in the Applications transaction (ADR-0023, ADR-0053).</summary>
public static class AdminPlugins
{
    public sealed record SetPluginEnabledRequest(bool Enabled);

    public static IEndpointRouteBuilder MapAdminPlugins(this IEndpointRouteBuilder app)
    {
        var plugins = app.MapGroup("/api/admin/applications/{applicationId:guid}/plugins")
            .RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        plugins.MapGet("", async (Guid applicationId, HttpContext context, IApplications applications,
            PluginRegistry registry) =>
        {
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            var enabled = (await applications.GetEnabledPluginsAsync(applicationId, context.RequestAborted))
                .Select(plugin => plugin.PluginId)
                .ToHashSet(StringComparer.Ordinal);
            return Results.Ok(new
            {
                plugins = registry.Manifests
                    .OrderBy(manifest => manifest.Id, StringComparer.Ordinal)
                    .Select(manifest => new
                    {
                        id = manifest.Id,
                        version = manifest.Version,
                        licence = manifest.Licence,
                        enabled = enabled.Contains(manifest.Id),
                    }),
            });
        });

        plugins.MapPut("/{pluginId}", async (Guid applicationId, string pluginId,
            SetPluginEnabledRequest body, HttpContext context, IApplications applications) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                return Results.NotFound(new { error = "unknown_application" });
            try
            {
                await applications.SetPluginEnabledAsync(applicationId, actorId, pluginId, body.Enabled,
                    context.RequestAborted);
                return Results.NoContent();
            }
            catch (UnknownPluginException)
            {
                return Results.NotFound(new { error = "unknown_plugin" });
            }
        });

        return app;
    }
}
