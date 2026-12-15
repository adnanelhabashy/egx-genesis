using EgxGenesis.Modules.Access;

namespace EgxGenesis.Api;

/// <summary>Admin management of Service Identities (#89, ADR-0032): create (with its Keycloak
/// client), list, grant and revoke Endpoints. Every route is platform-Admin only; a Service
/// Identity is never internal through this API and the internal identity is never grantable.</summary>
public static class AdminServiceIdentities
{
    public sealed record CreateServiceIdentityRequest(string Key, string Name, string ClientId, Guid? PartnerId);
    public sealed record GrantServiceRequest(Guid ApplicationId, string EndpointKey, bool CrossPartner);

    public static IEndpointRouteBuilder MapAdminServiceIdentities(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapPost("/service-identities", async (CreateServiceIdentityRequest body, HttpContext context,
            IServiceIdentities identities, IKeycloakServiceClients keycloak) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var key = (body.Key ?? "").Trim();
            var name = (body.Name ?? "").Trim();
            var clientId = (body.ClientId ?? "").Trim();
            if (key.Length == 0 || name.Length == 0 || clientId.Length == 0)
                return Results.BadRequest(new { error = "invalid_service_identity" });
            if (await identities.FindByKeyAsync(key, context.RequestAborted) is not null
                || await identities.FindByClientIdAsync(clientId, context.RequestAborted) is not null)
                return Results.Conflict(new { error = "service_identity_exists" });

            try
            {
                await keycloak.EnsureAsync(clientId, context.RequestAborted);
            }
            catch (KeycloakAdminException)
            {
                return Results.Json(new { error = "keycloak_unavailable" },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            try
            {
                var created = await identities.CreateAsync(key, name, clientId, body.PartnerId,
                    context.RequestAborted, actorId);
                return Results.Created($"/api/admin/service-identities/{created.Id}", Response(created));
            }
            catch (ServiceIdentityExistsException)
            {
                return Results.Conflict(new { error = "service_identity_exists" });
            }
        });

        admin.MapGet("/service-identities", async (HttpContext context, IServiceIdentities identities) =>
            Results.Ok(new { items = (await identities.ListAsync(context.RequestAborted)).Select(Response) }));

        admin.MapPost("/service-identities/{serviceId:guid}/grants", async (
            Guid serviceId, GrantServiceRequest body, HttpContext context, IServiceIdentities identities) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var endpointKey = (body.EndpointKey ?? "").Trim();
            if (body.ApplicationId == Guid.Empty || endpointKey.Length == 0)
                return Results.BadRequest(new { error = "invalid_service_grant" });
            if (await identities.FindByIdAsync(serviceId, context.RequestAborted) is not { } service)
                return Results.NotFound(new { error = "unknown_service_identity" });
            if (service.Internal)
                return Results.BadRequest(new { error = "internal_identity_not_grantable" });
            try
            {
                await identities.GrantAsync(serviceId, body.ApplicationId, endpointKey, body.CrossPartner,
                    actorId, context.RequestAborted);
            }
            catch (InternalIdentityNotGrantableException)
            {
                return Results.BadRequest(new { error = "internal_identity_not_grantable" });
            }
            return Results.NoContent();
        });

        admin.MapDelete("/service-identities/{serviceId:guid}/grants/{applicationId:guid}/{endpointKey}", async (
            Guid serviceId, Guid applicationId, string endpointKey, HttpContext context,
            IServiceIdentities identities) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (await identities.FindByIdAsync(serviceId, context.RequestAborted) is not { } service)
                return Results.NotFound(new { error = "unknown_service_identity" });
            if (service.Internal)
                return Results.BadRequest(new { error = "internal_identity_not_grantable" });
            await identities.RevokeAsync(serviceId, applicationId, endpointKey, actorId,
                context.RequestAborted);
            return Results.NoContent();
        });

        return app;
    }

    private static object Response(ServiceIdentity identity) => new
    {
        id = identity.Id,
        key = identity.Key,
        name = identity.Name,
        clientId = identity.ClientId,
        partnerId = identity.PartnerId,
        @internal = identity.Internal,
        createdAt = identity.CreatedAt,
    };
}
