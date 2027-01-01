using System.Globalization;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;

namespace EgxGenesis.Api;

/// <summary>
/// Platform administration (issue #59, ADR-0015): the Admin — the platform-wide role — creates
/// Applications, grants Membership with its per-Application design-time roles, and grants
/// Application Roles to users and groups (issue #174). Every grant and revocation is written to
/// the tamper-evident audit (ADR-0023) inside the same transaction as the write (ADR-0053),
/// including grants to an Admin themselves: Admin power covers administration, never Business
/// Records by default.
/// </summary>
public static class AdminEndpoints
{
    public const string PlatformAdminPolicy = "PlatformAdmin";

    /// <summary>The directory group whose members hold the platform-wide Admin role
    /// (ADR-0015, ADR-0016); surfaces as the "groups" claim.</summary>
    public const string PlatformAdminGroup = DesignTimeAuthorization.AdminGroup;

    public sealed record CreateApplicationRequest(string Slug, string Name);
    public sealed record RenameApplicationRequest(string Slug);
    public sealed record GrantMembershipRequest(bool Creator, bool Reviewer);
    public sealed record SetExternalRequest(bool External);
    public sealed record InstanceIdsRequest(IReadOnlyList<string>? InstanceIds, string? Reason);
    public sealed record RestartInstancesRequest(IReadOnlyList<string>? InstanceIds, string? Reason,
        string? IdempotencyKey);
    public sealed record CreatePartnerRequest(string Name, string AdministratorEmail);
    public sealed record PartnerReasonRequest(string Reason);
    public sealed record SetRoleCrossPartnerRequest(bool CrossPartner);

    /// <summary>One picker result (#215): a directory user or group. A group's identity is its
    /// name because grants and the session's <c>groups</c> claim name groups.</summary>
    public sealed record DirectoryItem(string Kind, string Id, string DisplayName, string? Username,
        string? Department = null);

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(PlatformAdminPolicy);

        admin.MapGet("/applications", async (HttpContext context, IApplications applications) =>
        {
            var list = await applications.ListAsync(context.RequestAborted);
            return Results.Ok(new
            {
                items = list.OrderBy(application => application.Slug).Select(application => new
                {
                    application.Id,
                    application.Slug,
                    application.Name,
                    application.External,
                }),
            });
        });

        // ADR-0027 / #76: only an External Application's Runtime is published to the internet.
        // The flag and its audit row commit together (ADR-0053).
        admin.MapPut("/applications/{slug}/external", async (
            string slug, SetExternalRequest body, HttpContext context, IApplications applications, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await using var scope = await applications.BeginAsync(application.Id, context.RequestAborted);
            if (!await applications.SetExternalAsync(application.Id, body.External, scope,
                    context.RequestAborted))
                return Results.NotFound(new { error = "unknown_application" });
            var details = Details(context, application);
            details["external"] = body.External.ToString();
            await AppendAuditAsync(audit, scope, "application.external_changed", actorId, details,
                context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });

        admin.MapPost("/applications", async (
            CreateApplicationRequest body, HttpContext context, IApplications applications,
            IKeycloakRedirects redirects) =>
        {
            var slug = (body.Slug ?? "").Trim().ToLowerInvariant();
            if (!ApplicationHost.IsValidSlug(slug) || string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new
                {
                    error = "invalid_application",
                    message = "A lowercase DNS-label slug and a non-empty name are required.",
                });

            // #218: a taken slug fails before Keycloak; the new subdomain needs its redirect URI.
            if (await applications.FindBySlugAsync(slug, context.RequestAborted) is not null)
                return Results.Conflict(new { error = "slug_taken" });

            try
            {
                await redirects.EnsureAsync(slug, context.RequestAborted);
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }

            var created = await applications.CreateAsync(slug, body.Name.Trim(), context.RequestAborted);
            if (created is null)
            {
                // A race on the slug: undo the URI this request registered, then answer 409.
                try
                {
                    await redirects.RemoveAsync(slug, context.RequestAborted);
                }
                catch (KeycloakAdminException)
                {
                    return KeycloakUnavailable();
                }
                return Results.Conflict(new { error = "slug_taken" });
            }

            await BffEndpoints.RecordAuditAsync(context, context.User, "application.created",
                new Dictionary<string, string?>
                {
                    ["application"] = created.Slug,
                    ["name"] = created.Name,
                });
            await BffEndpoints.RecordAuditAsync(context, context.User, "application.redirect_uri_registered",
                RedirectDetails(context, created, created.Slug));
            return Results.Created($"/api/admin/applications/{created.Slug}",
                new { created.Id, created.Slug, created.Name });
        });

        admin.MapPatch("/applications/{slug}", async (
            string slug, RenameApplicationRequest body, HttpContext context, IApplications applications,
            IKeycloakRedirects redirects) =>
        {
            var newSlug = (body.Slug ?? "").Trim().ToLowerInvariant();
            if (!ApplicationHost.IsValidSlug(newSlug) || newSlug == slug)
                return Results.BadRequest(new { error = "invalid_application" });

            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (await applications.FindBySlugAsync(newSlug, context.RequestAborted) is not null)
                return Results.Conflict(new { error = "slug_taken" });

            try
            {
                await redirects.ReplaceAsync(application.Slug, newSlug, context.RequestAborted);
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }

            var renamed = await applications.RenameAsync(application.Id, newSlug, context.RequestAborted);
            if (renamed is null)
            {
                // A race on the new slug: put the old redirect URI back before answering 409.
                try
                {
                    await redirects.ReplaceAsync(newSlug, application.Slug, context.RequestAborted);
                }
                catch (KeycloakAdminException)
                {
                    return KeycloakUnavailable();
                }
                return Results.Conflict(new { error = "slug_taken" });
            }

            await BffEndpoints.RecordAuditAsync(context, context.User, "application.redirect_uri_removed",
                RedirectDetails(context, renamed, application.Slug));
            await BffEndpoints.RecordAuditAsync(context, context.User, "application.redirect_uri_registered",
                RedirectDetails(context, renamed, newSlug));
            return Results.Ok(new { renamed.Id, renamed.Slug, renamed.Name });
        });

        // #217: what every host has confirmed for one Application, so a host that missed a
        // refresh is visible before the 30-second safety net catches it up. Each peer is asked
        // for its own status; one that cannot be reached is reported as unreachable.
        admin.MapGet("/hosts", async (string application, HttpContext context,
            IApplications applications, ActiveReleaseCache cache, ReleaseRefreshClient refresh) =>
        {
            var found = await applications.FindBySlugAsync(application, context.RequestAborted);
            if (found is null)
                return Results.NotFound(new { error = "unknown_application" });

            var peers = await Task.WhenAll(refresh.Hosts.Select(async peer =>
                await refresh.StatusAsync(peer, found.Id, context.RequestAborted)
                    ?? (IReadOnlyList<HostStatus>)[new HostStatus(peer.Authority, null, "unreachable", null)]));
            return Results.Ok(new
            {
                hosts = cache.GetHostStatuses(found.Id).Concat(peers.SelectMany(status => status)),
            });
        });

        admin.MapGet("/directory", async (string? q, int? take, HttpContext context, IDirectory directory) =>
        {
            var query = (q ?? "").Trim();
            var limit = take ?? 20;
            if (query.Length < 2 || limit is < 1 or > 50)
                return Results.BadRequest(new { error = "invalid_query" });

            var users = await directory.SearchAsync(query, limit, context.RequestAborted);
            var groups = await directory.SearchGroupsAsync(query, limit, context.RequestAborted);
            return Results.Ok(new
            {
                items = users.Select(user => new DirectoryItem(
                        "user", user.Id.ToString(), user.Name ?? user.Username, user.Username, user.Department))
                    .Concat(groups.Select(group => new DirectoryItem(
                        "group", group.Name, group.Name, null))),
            });
        });

        admin.MapGet("/applications/{slug}/roles", async (
            string slug, HttpContext context, IApplications applications, IDefinitions definitions,
            IAccess access) =>
        {
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            var roles = await access.ListRolesAsync(application.Id, context.RequestAborted);
            var actorId = ActorAuthorization.ActorId(context);
            var workflows = await FindWorkflowsAsync(definitions, application.Id, context.RequestAborted);
            var people = await FindPeopleAsync(context, roles.SelectMany(role => role.Grants)
                .Where(grant => grant.GranteeType == "user").Select(grant => UserIdOf(grant.Grantee))
                .Where(id => id is { } userId && !workflows.ContainsKey(userId)));
            return Results.Ok(new
            {
                roles = roles.Select(role => new
                {
                    name = role.Name,
                    permissions = role.Permissions.Select(permission => new
                    {
                        action = permission.Action,
                        entity = permission.Entity,
                        field = permission.Field,
                    }),
                    crossPartner = role.CrossPartner,
                    // #319: who holds the role; an Admin's grant to themselves is marked.
                    grants = role.Grants.Select(grant =>
                    {
                        var userId = grant.GranteeType == "user" ? UserIdOf(grant.Grantee) : null;
                        var person = userId is { } id ? people.GetValueOrDefault(id) : null;
                        var workflow = userId is { } actor ? workflows.GetValueOrDefault(actor) : default;
                        return new
                        {
                            granteeType = grant.GranteeType,
                            grantee = grant.Grantee,
                            displayName = workflow.Value ?? person?.Name ?? person?.Username,
                            username = person?.Username,
                            department = person?.Department,
                            workflow = workflow.Key,
                            self = userId is not null && userId == actorId,
                        };
                    }),
                }),
            });
        });

        // #446: a cross-Partner Application Role can read every Partner's records, so the Admin
        // marks it explicitly and the change is audited in the same transaction (ADR-0023).
        admin.MapPut("/applications/{slug}/roles/{roleName}/cross-partner", async (
            string slug, string roleName, SetRoleCrossPartnerRequest body, HttpContext context,
            IApplications applications, IAccess access, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
            if (!await access.SetRoleCrossPartnerAsync(scope, application.Id, roleName, body.CrossPartner,
                    context.RequestAborted))
            {
                await scope.Transaction.RollbackAsync(context.RequestAborted);
                return Results.NotFound(new { error = "unknown_role" });
            }
            var details = Details(context, application);
            details["role"] = roleName;
            details["crossPartner"] = body.CrossPartner.ToString();
            await AppendAuditAsync(audit, scope, "role.cross_partner_changed", actorId, details,
                context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });

        admin.MapPut("/applications/{slug}/roles/{roleName}/grants/{granteeType}/{grantee}", async (
            string slug, string roleName, string granteeType, string grantee, HttpContext context,
            IApplications applications, IAccess access, IAudit audit, IBffSessionStore sessions) =>
            await ChangeRoleGrantAsync(slug, roleName, granteeType, grantee, grant: true, context,
                applications, access, audit, sessions));

        admin.MapDelete("/applications/{slug}/roles/{roleName}/grants/{granteeType}/{grantee}", async (
            string slug, string roleName, string granteeType, string grantee, HttpContext context,
            IApplications applications, IAccess access, IAudit audit, IBffSessionStore sessions) =>
            await ChangeRoleGrantAsync(slug, roleName, granteeType, grantee, grant: false, context,
                applications, access, audit, sessions));

        admin.MapGet("/applications/{slug}/memberships", async (
            string slug, HttpContext context, IApplications applications, IDefinitions definitions,
            IAccess access) =>
        {
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            var list = await access.ListMembershipsAsync(application.Id, context.RequestAborted);
            var workflows = await FindWorkflowsAsync(definitions, application.Id, context.RequestAborted);
            var people = await FindPeopleAsync(context, list.Memberships
                .Where(membership => !workflows.ContainsKey(membership.UserId))
                .Select(membership => (Guid?)membership.UserId));
            return Results.Ok(new
            {
                memberships = list.Memberships.Select(membership =>
                {
                    var person = people.GetValueOrDefault(membership.UserId);
                    var workflow = workflows.GetValueOrDefault(membership.UserId);
                    return new
                    {
                        userId = membership.UserId,
                        displayName = workflow.Value ?? person?.Name ?? person?.Username,
                        username = person?.Username,
                        department = person?.Department,
                        workflow = workflow.Key,
                        creator = membership.Creator,
                        reviewer = membership.Reviewer,
                    };
                }),
                groups = list.Groups.Select(membership => new
                {
                    group = membership.Group,
                    creator = membership.Creator,
                    reviewer = membership.Reviewer,
                }),
            });
        });

        admin.MapPut("/applications/{slug}/memberships/{userId:guid}", async (
            string slug, Guid userId, GrantMembershipRequest body,
            HttpContext context, IApplications applications, IAccess access, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            // #76: granting oneself Membership is a privilege change that needs a fresh login.
            if (userId == actorId && StepUp.Refuse(context) is { } stale)
                return stale;

            await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
            await access.GrantMembershipAsync(scope, application.Id, userId, body.Creator, body.Reviewer,
                context.RequestAborted);
            var details = Details(context, application);
            details["user"] = userId.ToString();
            details["creator"] = body.Creator.ToString();
            details["reviewer"] = body.Reviewer.ToString();
            await AppendAuditAsync(audit, scope, "membership.granted", actorId, details, context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });

        admin.MapPut("/applications/{slug}/memberships/groups/{group}", async (
            string slug, string group, GrantMembershipRequest body,
            HttpContext context, IApplications applications, IAccess access, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
            await access.GrantGroupMembershipAsync(scope, application.Id, group, body.Creator, body.Reviewer,
                context.RequestAborted);
            var details = Details(context, application);
            details["group"] = group;
            details["creator"] = body.Creator.ToString();
            details["reviewer"] = body.Reviewer.ToString();
            await AppendAuditAsync(audit, scope, "membership.granted", actorId, details, context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });

        admin.MapDelete("/applications/{slug}/memberships/{userId:guid}", async (
            string slug, Guid userId, HttpContext context, IApplications applications, IAccess access,
            IAudit audit, IBffSessionStore sessions) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
            await access.RemoveMembershipAsync(scope, application.Id, userId, context.RequestAborted);
            var details = Details(context, application);
            details["user"] = userId.ToString();
            await AppendAuditAsync(audit, scope, "membership.revoked", actorId, details, context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            await sessions.MarkForRevalidationAsync(userId.ToString(), context.RequestAborted);
            return Results.NoContent();
        });

        admin.MapDelete("/applications/{slug}/memberships/groups/{group}", async (
            string slug, string group, HttpContext context, IApplications applications, IAccess access, IAudit audit) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
            await access.RevokeGroupMembershipAsync(scope, application.Id, group, context.RequestAborted);
            var details = Details(context, application);
            details["group"] = group;
            await AppendAuditAsync(audit, scope, "membership.revoked", actorId, details, context.RequestAborted);
            await scope.Transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });

        // #240: the Admin audit search. Only the reader role reads; the search itself is audited.
        // #416: each row carries the actor's display name and, when known, the Application name.
        admin.MapGet("/audit", async (
            string? application, string? actor, string? @event, string? from, string? to,
            int? take, long? before_seq, bool? total, HttpContext context, IAuditSearch search,
            IApplications applications) =>
        {
            if (take is < 1 or > 100)
                return Results.BadRequest(new { error = "take_too_large", max = 100 });
            if (!TryUtc(from, out var fromAt) || !TryUtc(to, out var toAt))
                return Results.BadRequest(new { error = "invalid_time" });

            var query = new AuditQuery(Trimmed(application), Trimmed(actor), Trimmed(@event),
                fromAt, toAt, take ?? 50, before_seq, total ?? false);
            var page = await search.SearchAsync(query, context.RequestAborted);
            var actorNames = await ActorNamesAsync(context, page.Items.Select(row => row.Actor),
                context.RequestAborted);
            var applicationNames = await ApplicationNamesAsync(applications, context.RequestAborted);
            // The filters and the row count only: never the records the search returned.
            await BffEndpoints.RecordAuditAsync(context, context.User, "audit.searched",
                new Dictionary<string, string?>
                {
                    ["application"] = query.Application,
                    ["actor"] = query.Actor,
                    ["event"] = query.Event,
                    ["from"] = fromAt?.ToString("O"),
                    ["to"] = toAt?.ToString("O"),
                    ["take"] = query.Take.ToString(),
                    ["before_seq"] = before_seq?.ToString(),
                    ["result_count"] = page.Items.Count.ToString(),
                });
            return Results.Ok(new
            {
                items = page.Items.Select(row =>
                {
                    var appKey = DetailString(row.Details, "application")
                        ?? DetailString(row.Details, "applicationId");
                    return new
                    {
                        row.Seq,
                        row.OccurredAt,
                        row.EventType,
                        row.Actor,
                        actorName = actorNames.GetValueOrDefault(row.Actor),
                        applicationName = appKey is not null
                            && applicationNames.TryGetValue(appKey, out var appName) ? appName : null,
                        row.Details,
                    };
                }),
                page.NextBeforeSeq,
                page.Total,
                page.TotalCapped,
            });
        });

        // A broken chain is a verification result, not a server error: 200 with the breaks.
        admin.MapGet("/audit/verify", async (HttpContext context, IAuditSearch search) =>
            Results.Ok(new { breaks = await search.VerifyAsync(context.RequestAborted) }));
        // #74, ADR-0006: list running instances by Release, step and state.
        admin.MapGet("/applications/{applicationId:guid}/instances", async (
            Guid applicationId, int? release, string? step, string? state, int? take, int? skip,
            HttpContext context, IWorkflows workflows) =>
        {
            var pageSize = take ?? 50;
            if (pageSize > 100)
                return Results.BadRequest(new { error = "page_too_large", max = 100 });
            if (pageSize < 1 || (skip ?? 0) < 0)
                return Results.BadRequest(new { error = "invalid_query" });
            var items = await workflows.ListInstancesAsync(applicationId, release, step, state, pageSize,
                skip ?? 0, context.RequestAborted);
            return Results.Ok(new
            {
                items = items.Select(row => new
                {
                    instanceId = row.InstanceId,
                    releaseNo = row.ReleaseNo,
                    currentStep = row.CurrentStep,
                    state = row.State,
                    recordId = row.RecordId,
                    startedAt = row.StartedAt,
                    finishedAt = row.FinishedAt,
                    cancelledAt = row.CancelledAt,
                    cancelledBy = row.CancelledBy,
                }),
                take = pageSize,
                skip = skip ?? 0,
            });
        });

        // #74, ADR-0054: one outcome per id; a finished instance does not stop the batch.
        admin.MapPost("/applications/{applicationId:guid}/instances/cancel", async (
            Guid applicationId, InstanceIdsRequest body, HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var ids = body.InstanceIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
                .ToArray() ?? [];
            if (ids.Length == 0 || string.IsNullOrWhiteSpace(body.Reason))
                return Results.BadRequest(new { error = "invalid_request" });
            var results = await workflows.CancelInstancesAsync(applicationId, actorId, ids, body.Reason.Trim(),
                context.RequestAborted);
            return Results.Ok(new { results = results.Select(Result) });
        });

        // #74: a restart is a start request the worker claims; the ledger keeps a retry at one.
        admin.MapPost("/applications/{applicationId:guid}/instances/restart", async (
            Guid applicationId, RestartInstancesRequest body, HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var ids = body.InstanceIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
                .ToArray() ?? [];
            if (ids.Length == 0 || string.IsNullOrWhiteSpace(body.Reason))
                return Results.BadRequest(new { error = "invalid_request" });
            if (body.IdempotencyKey is not { Length: > 0 and <= 128 } key
                || !key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
                return Results.BadRequest(new { error = "invalid_idempotency_key" });
            var results = await workflows.RestartInstancesAsync(applicationId, actorId, ids,
                body.Reason.Trim(), key, context.RequestAborted);
            return Results.Json(new { results = results.Select(Result) },
                statusCode: StatusCodes.Status202Accepted);
        });

        // #242: a Partner and its first Partner Administrator (ADR-0041). The invite email is
        // the person's first credential path; the Partner row and the administrator commit
        // together and the audit names both.
        admin.MapPost("/partners", async (CreatePartnerRequest body, HttpContext context,
            IPartnerAdministration partners) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var name = (body.Name ?? "").Trim();
            var email = (body.AdministratorEmail ?? "").Trim();
            if (name.Length == 0 || !PartnerEndpoints.IsEmail(email))
                return Results.BadRequest(new { error = "invalid_partner" });

            try
            {
                var created = await partners.CreatePartnerAsync(name, email, actorId,
                    context.RequestAborted);
                return Results.Created($"/api/admin/partners/{created.PartnerId}", new
                {
                    id = created.PartnerId,
                    name,
                    administrator = new { id = created.AdministratorUserId, email },
                });
            }
            catch (EmailExistsException)
            {
                return Results.Conflict(new { error = "email_exists" });
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }
        });

        admin.MapGet("/partners", async (IPartnerAdministration partners, HttpContext context) =>
        {
            var list = await partners.ListPartnersAsync(context.RequestAborted);
            return Results.Ok(new
            {
                items = list.Select(partner => new
                {
                    id = partner.Id,
                    partner.Name,
                    administratorEmail = partner.AdministratorEmail,
                }),
            });
        });

        // #242: the Admin disables or re-enables any Partner account, with a reason. The BFF
        // session is marked for revalidation so a disabled user's next call ends it.
        admin.MapPost("/partners/{partnerId:guid}/users/{userId:guid}/disable", async (
            Guid partnerId, Guid userId, PartnerReasonRequest body, HttpContext context,
            IPartnerAdministration partners, IBffSessionStore sessions) =>
            await SetPartnerUserEnabledAsync(partnerId, userId, body, enabled: false, context, partners,
                sessions));

        admin.MapPost("/partners/{partnerId:guid}/users/{userId:guid}/enable", async (
            Guid partnerId, Guid userId, PartnerReasonRequest body, HttpContext context,
            IPartnerAdministration partners, IBffSessionStore sessions) =>
            await SetPartnerUserEnabledAsync(partnerId, userId, body, enabled: true, context, partners,
                sessions));

        return app;
    }

    private static async Task<IResult> SetPartnerUserEnabledAsync(Guid partnerId, Guid userId,
        PartnerReasonRequest body, bool enabled, HttpContext context,
        IPartnerAdministration partners, IBffSessionStore sessions)
    {
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return Results.Forbid();
        var reason = (body.Reason ?? "").Trim();
        if (reason.Length == 0)
            return Results.BadRequest(new { error = "invalid_request" });

        try
        {
            if (!await partners.SetEnabledAsync(partnerId, actorId, userId, enabled, reason,
                    context.RequestAborted))
                return Results.NotFound(new { error = "user_not_found" });
        }
        catch (KeycloakAdminException)
        {
            return KeycloakUnavailable();
        }
        if (!enabled)
            await sessions.MarkForRevalidationAsync(userId.ToString(), context.RequestAborted);
        return Results.NoContent();
    }

    // An empty filter is no filter; a time without an offset is UTC, like the stored trail.
    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryUtc(string? value, out DateTimeOffset? at)
    {
        at = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        at = parsed;
        return true;
    }
    private static object Result(InstanceActionResult result) => new
    {
        instanceId = result.InstanceId,
        outcome = result.Outcome switch
        {
            InstanceActionOutcome.Cancelled => "cancelled",
            InstanceActionOutcome.Started => "started",
            InstanceActionOutcome.AlreadyFinished => "already_finished",
            _ => "not_found",
        },
        startId = result.StartId,
    };

    private static IResult KeycloakUnavailable() =>
        Results.Json(new { error = "keycloak_unavailable" }, statusCode: StatusCodes.Status502BadGateway);

    // #218: the audit names the Application by id with the slug and exact URI alongside.
    private static Dictionary<string, string?> RedirectDetails(HttpContext context,
        ApplicationInfo application, string slug)
    {
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var details = new Dictionary<string, string?>
        {
            ["application"] = application.Id.ToString(),
            ["application_slug"] = slug,
            ["uri"] = KeycloakRedirects.RedirectUri(slug, KeycloakRedirects.PublicHost(configuration)),
        };
        if (KeycloakRedirects.ElsaStudioHost(configuration) is { } elsaHost)
            details["elsa_studio_uri"] = KeycloakRedirects.RedirectUri(slug, elsaHost);
        return details;
    }

    // A Release gives its Workflows a Membership and roles under an id derived from the key (#249).
    private static async Task<Dictionary<Guid, KeyValuePair<string, string?>>> FindWorkflowsAsync(
        IDefinitions definitions, Guid applicationId, CancellationToken cancellationToken) =>
        (await definitions.ListPublishedNamesAsync(applicationId, DefinitionKind.Workflow, cancellationToken))
            .ToDictionary(workflow => WorkflowActor.For(workflow.Key));

    private static Guid? UserIdOf(string grantee) => Guid.TryParse(grantee, out var id) ? id : null;

    // Names are display sugar: a directory outage must never hide who holds access.
    private static async Task<Dictionary<Guid, DirectoryUser?>> FindPeopleAsync(HttpContext context,
        IEnumerable<Guid?> userIds)
    {
        var found = await Task.WhenAll(userIds.OfType<Guid>().Distinct().Select(async id =>
        {
            // Resolved inside the try: a host without Directory:* settings throws on resolve.
            try
            {
                var directory = context.RequestServices.GetService<IDirectory>();
                return (Id: id, User: directory is null
                    ? null
                    : await directory.FindUserByIdAsync(id, context.RequestAborted));
            }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                return (Id: id, User: (DirectoryUser?)null);
            }
        }));
        return found.ToDictionary(person => person.Id, person => person.User);
    }

    // PUT and DELETE share one handler: a grant or revocation on an undefined role is 404.
    private static async Task<IResult> ChangeRoleGrantAsync(string slug, string roleName,
        string granteeType, string grantee, bool grant, HttpContext context,
        IApplications applications, IAccess access, IAudit audit, IBffSessionStore sessions)
    {
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return Results.Forbid();
        if (granteeType is not ("user" or "group"))
            return Results.BadRequest(new { error = "invalid_assignment" });
        Guid? userId = null;
        if (granteeType == "user")
        {
            if (!Guid.TryParse(grantee, out var parsed))
                return Results.BadRequest(new { error = "invalid_assignment" });
            userId = parsed;
        }

        var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
        if (application is null)
            return Results.NotFound(new { error = "unknown_application" });

        await using var scope = await access.BeginAsync(application.Id, context.RequestAborted);
        var changed = (grant, granteeType) switch
        {
            (true, "user") => await access.GrantRoleToUserAsync(scope, application.Id, roleName,
                userId!.Value, context.RequestAborted),
            (true, _) => await access.GrantRoleToGroupAsync(scope, application.Id, roleName, grantee,
                context.RequestAborted),
            (false, "user") => await access.RevokeRoleFromUserAsync(scope, application.Id, roleName,
                userId!.Value, context.RequestAborted),
            _ => await access.RevokeRoleFromGroupAsync(scope, application.Id, roleName, grantee,
                context.RequestAborted),
        };
        if (!changed)
        {
            await scope.Transaction.RollbackAsync(context.RequestAborted);
            return Results.NotFound(new { error = "unknown_role" });
        }

        var details = Details(context, application);
        details["role"] = roleName;
        if (userId is { } id)
            details["user"] = id.ToString();
        if (granteeType == "group")
            details["group"] = grantee;
        details["selfGranted"] = (userId == actorId).ToString();
        await AppendAuditAsync(audit, scope, grant ? "role.granted" : "role.revoked", actorId, details,
            context.RequestAborted);
        await scope.Transaction.CommitAsync(context.RequestAborted);
        if (!grant && userId is { } revokedUser)
            await sessions.MarkForRevalidationAsync(revokedUser.ToString(), context.RequestAborted);
        return Results.NoContent();
    }

    // #416: display names only, never usernames or emails. A directory outage is display sugar,
    // so the row falls back to its short id; Service Identities resolve from their own table.
    private static async Task<Dictionary<string, string?>> ActorNamesAsync(HttpContext context,
        IEnumerable<string> actors, CancellationToken cancellationToken)
    {
        IDirectory? directory = null;
        try { directory = context.RequestServices.GetService<IDirectory>(); }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        var identities = context.RequestServices.GetService<IServiceIdentities>();
        var resolved = await Task.WhenAll(actors.Distinct(StringComparer.Ordinal).Select(async actor =>
        {
            if (!Guid.TryParse(actor, out var id)) return (Actor: actor, Name: (string?)null);
            string? name = null;
            try
            {
                if (directory is not null)
                {
                    var user = await directory.FindUserByIdAsync(id, cancellationToken);
                    name = user?.Name ?? user?.Username;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            if (string.IsNullOrWhiteSpace(name) && identities is not null)
            {
                try { name = (await identities.FindByIdAsync(id, cancellationToken))?.Name; }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            }
            return (Actor: actor, Name: string.IsNullOrWhiteSpace(name) ? null : name);
        }));
        return resolved.Where(pair => pair.Name is not null)
            .ToDictionary(pair => pair.Actor, pair => pair.Name, StringComparer.Ordinal);
    }

    private static async Task<Dictionary<string, string>> ApplicationNamesAsync(
        IApplications applications, CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var application in await applications.ListAsync(cancellationToken))
        {
            names[application.Id.ToString()] = application.Name;
            names[application.Slug] = application.Name;
        }
        return names;
    }

    private static string? DetailString(IReadOnlyDictionary<string, JsonElement> details, string key) =>
        details.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Dictionary<string, string?> Details(HttpContext context, ApplicationInfo application) => new()
    {
        ["application"] = application.Id.ToString(),
        ["application_slug"] = application.Slug,
        ["username"] = context.User.FindFirst("preferred_username")?.Value,
    };

    // ADR-0053: the audit row is appended inside the caller's transaction, last before COMMIT.
    private static async Task AppendAuditAsync(IAudit audit, ApplicationTransaction scope, string eventType,
        Guid actor, IReadOnlyDictionary<string, string?> details, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_access");
        await audit.RecordAsync(scope.Connection, scope.Transaction,
            new AuditEvent(eventType, actor.ToString(), details), cancellationToken);
    }
}
