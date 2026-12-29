using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Modules.Access;

/// <summary>The Partner the Admin created and the first Partner Administrator's user id (#242).</summary>
public sealed record PartnerCreation(Guid PartnerId, Guid AdministratorUserId);

public sealed record PartnerUser(Guid UserId, string Email);

public sealed record AccessReview(DateOnly PeriodStart, DateTime DueAt, DateTime? ConfirmedAt);

public sealed record PartnerSummary(Guid Id, string Name, string? AdministratorEmail);

public sealed record PartnerUserInfo(Guid Id, string Email, IReadOnlyList<string> Roles,
    DateTimeOffset? LastConfirmedAt);

/// <summary>An invited email already belongs to one person (#242): the route answers 409.</summary>
public sealed class EmailExistsException(string email)
    : Exception($"The email {email} already belongs to a user.");

/// <summary>A Partner Administrator may grant only Partner Roles (ADR-0041, #445).</summary>
public sealed class NotPartnerRoleException(string role)
    : Exception($"The role {role} is not a Partner Role.");

/// <summary>
/// Partner administration (ADR-0041, #242): the Admin creates a Partner with its first Partner
/// Administrator; a Partner Administrator invites, grants, revokes and removes users of their
/// own Partner and confirms the 90-day access review. Deny by default: the API checks the
/// caller's administrator row before every Partner route, and every read and write runs under
/// <c>SET LOCAL app.partner_id</c> so another Partner's rows do not exist. Every change is
/// audited in the same transaction as its write (ADR-0023, ADR-0053).
/// </summary>
public interface IPartnerAdministration
{
    Task<PartnerCreation> CreatePartnerAsync(string name, string administratorEmail, Guid actorId,
        CancellationToken cancellationToken = default);

    Task<PartnerUser?> InviteAsync(Guid partnerId, Guid actorId, string email,
        CancellationToken cancellationToken = default);

    Task<bool> GrantRolesAsync(Guid partnerId, Guid actorId, Guid userId,
        IReadOnlyCollection<string> grant, IReadOnlyCollection<string> revoke,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(Guid partnerId, Guid actorId, Guid userId,
        CancellationToken cancellationToken = default);

    Task<bool> SetEnabledAsync(Guid partnerId, Guid actorId, Guid userId, bool enabled, string reason,
        CancellationToken cancellationToken = default);

    Task<AccessReview?> GetReviewAsync(Guid partnerId, DateOnly periodStart,
        CancellationToken cancellationToken = default);

    Task<bool> ConfirmReviewAsync(Guid partnerId, Guid actorId, DateOnly periodStart,
        CancellationToken cancellationToken = default);

    Task<int> RunDueReviewsAsync(DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Backfills the Keycloak <c>partner_id</c> attribute of earlier Partner Users
    /// and audits each user it changed (#480).</summary>
    Task ReconcilePartnerMfaAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PartnerSummary>> ListPartnersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PartnerUserInfo>> ListUsersAsync(Guid partnerId, Guid actorId,
        CancellationToken cancellationToken = default);

    /// <summary>True when the actor is in <c>access.partner_administrators</c> for the Partner.</summary>
    Task<bool> IsAdministratorAsync(Guid partnerId, Guid actorId,
        CancellationToken cancellationToken = default);

    /// <summary>True when the user belongs to the Partner, so a foreign id answers 404 before
    /// any platform-Admin check.</summary>
    Task<bool> IsPartnerUserAsync(Guid partnerId, Guid userId,
        CancellationToken cancellationToken = default);

    Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs as egx_access under the caller's Partner scope, or — for the review job — under the
/// named worker scopes. The connection string is read lazily like the other Access services.
/// </summary>
internal sealed class PartnerAdministration(
    Func<string> connectionString, IKeycloakUsers users, IAudit audit, IOutbox outbox,
    ILogger<PartnerAdministration>? logger = null)
    : IPartnerAdministration
{
    // The outbox row needs an application_id and audit.notifications is read by the user's own
    // bell. A Partner-level reminder belongs to no Application, so it carries the empty id and
    // stays visible only to its recipient (the user_inbox policy keys on app.user_id, #242).
    private static readonly Guid PlatformMessages = Guid.Empty;
    private string? resolved;

    public async Task<PartnerCreation> CreatePartnerAsync(string name, string administratorEmail,
        Guid actorId, CancellationToken cancellationToken = default)
    {
        var email = administratorEmail.Trim();
        if (await users.FindByEmailAsync(email, cancellationToken) is not null)
            throw new EmailExistsException(email);

        var partnerId = Guid.NewGuid();
        var identity = await users.InviteAsync(email, partnerId, cancellationToken);
        await using var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
            actorId, PartnerScope.ForPartner(partnerId), cancellationToken);
        await SetAsync(tx, "app.partner_admin_worker", "on", cancellationToken);
        await using (var partner = new NpgsqlCommand(
            "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)",
            tx.Connection, tx.Transaction))
        {
            partner.Parameters.AddWithValue(partnerId);
            partner.Parameters.AddWithValue(Guid.NewGuid().ToString("N"));
            partner.Parameters.AddWithValue(name.Trim());
            await partner.ExecuteNonQueryAsync(cancellationToken);
        }
        await AddPartnerUserAsync(tx, partnerId, identity.Id, cancellationToken);
        await using (var administrator = new NpgsqlCommand(
            "INSERT INTO access.partner_administrators (partner_id, user_id) VALUES ($1, $2)",
            tx.Connection, tx.Transaction))
        {
            administrator.Parameters.AddWithValue(partnerId);
            administrator.Parameters.AddWithValue(identity.Id);
            await administrator.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertReviewAsync(tx.Connection, tx.Transaction, partnerId,
            DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
        await RecordAsync(tx, "partner.created", actorId.ToString(), new Dictionary<string, string?>
        {
            ["partner"] = partnerId.ToString(),
            ["name"] = name.Trim(),
            ["administrator"] = identity.Id.ToString(),
            ["email"] = email,
        }, cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);
        return new PartnerCreation(partnerId, identity.Id);
    }

    public async Task<PartnerUser?> InviteAsync(Guid partnerId, Guid actorId, string email,
        CancellationToken cancellationToken = default)
    {
        var invitation = email.Trim();
        if (await users.FindByEmailAsync(invitation, cancellationToken) is not null)
            throw new EmailExistsException(invitation);

        var identity = await users.InviteAsync(invitation, partnerId, cancellationToken);
        await using var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
            actorId, PartnerScope.ForPartner(partnerId), cancellationToken);
        // No table links a Partner to Applications yet; the inviting administrator's own
        // Memberships are the Admission source, so the newcomer starts in the same Applications.
        var applications = await ApplicationIdsAsync(tx, actorId, cancellationToken);
        await AddPartnerUserAsync(tx, partnerId, identity.Id, cancellationToken);
        foreach (var applicationId in applications)
        {
            await SetAsync(tx, "app.application_id", applicationId.ToString(), cancellationToken);
            await using var membership = new NpgsqlCommand(
                """
                INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
                VALUES ($1, $2, false, false) ON CONFLICT (application_id, user_id) DO NOTHING
                """,
                tx.Connection, tx.Transaction);
            membership.Parameters.AddWithValue(applicationId);
            membership.Parameters.AddWithValue(identity.Id);
            await membership.ExecuteNonQueryAsync(cancellationToken);
        }
        await RecordAsync(tx, "partner.user_invited", actorId.ToString(), new Dictionary<string, string?>
        {
            ["partner"] = partnerId.ToString(),
            ["user"] = identity.Id.ToString(),
            ["email"] = invitation,
        }, cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);
        return new PartnerUser(identity.Id, invitation);
    }

    public async Task<bool> GrantRolesAsync(Guid partnerId, Guid actorId, Guid userId,
        IReadOnlyCollection<string> grant, IReadOnlyCollection<string> revoke,
        CancellationToken cancellationToken = default)
    {
        var grants = Resolved(grant);
        var revocations = Resolved(revoke);
        await using var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
            actorId, PartnerScope.ForPartner(partnerId), cancellationToken);
        if (!await ExistsAsync(tx, userId, cancellationToken))
        {
            await tx.Transaction.RollbackAsync(cancellationToken);
            return false;
        }

        // A Partner's Roles live in the Applications its users are admitted to, so the grant is
        // written where the person has a Membership and the Role is a Partner Role; no other
        // Application. Anything else is refused (ADR-0041, #445).
        var applications = await ApplicationIdsAsync(tx, userId, cancellationToken);
        var requested = grants.Concat(revocations).Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length > 0)
        {
            var partnerRoles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var applicationId in applications)
            {
                await SetAsync(tx, "app.application_id", applicationId.ToString(), cancellationToken);
                await using var roles = new NpgsqlCommand(
                    """
                    SELECT role_name FROM access.application_roles
                    WHERE application_id = $1 AND partner_role
                    """, tx.Connection, tx.Transaction);
                roles.Parameters.AddWithValue(applicationId);
                await using var reader = await roles.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    partnerRoles.Add(reader.GetString(0));
            }
            if (requested.FirstOrDefault(role => !partnerRoles.Contains(role)) is { } refused)
            {
                await tx.Transaction.RollbackAsync(cancellationToken);
                throw new NotPartnerRoleException(refused);
            }
        }

        foreach (var role in grants)
            await RecordAsync(tx, "role.granted", actorId.ToString(), Details(partnerId, userId, role),
                cancellationToken);
        foreach (var role in revocations)
            await RecordAsync(tx, "role.revoked", actorId.ToString(), Details(partnerId, userId, role),
                cancellationToken);

        foreach (var applicationId in applications)
        {
            await SetAsync(tx, "app.application_id", applicationId.ToString(), cancellationToken);
            foreach (var role in grants)
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
                    SELECT $1, $2, 'user', $3
                    WHERE EXISTS (SELECT 1 FROM access.application_roles
                                  WHERE application_id = $1 AND role_name = $2 AND partner_role)
                    ON CONFLICT DO NOTHING
                    """,
                    tx.Connection, tx.Transaction);
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(role);
                insert.Parameters.AddWithValue(userId.ToString());
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            foreach (var role in revocations)
            {
                await using var delete = new NpgsqlCommand(
                    """
                    DELETE FROM access.role_grants
                    WHERE application_id = $1 AND role_name = $2
                      AND grantee_type = 'user' AND grantee = $3
                    """,
                    tx.Connection, tx.Transaction);
                delete.Parameters.AddWithValue(applicationId);
                delete.Parameters.AddWithValue(role);
                delete.Parameters.AddWithValue(userId.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await tx.Transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RemoveAsync(Guid partnerId, Guid actorId, Guid userId,
        CancellationToken cancellationToken = default)
    {
        // Reads before the external calls, so the transaction never spans a Keycloak request.
        var applications = await ApplicationScope.RunAsync(ConnectionString(), null, userId,
            PartnerScope.ForPartner(partnerId),
            conn => ApplicationIdsAsync(conn, ApplicationScope.Current!.Transaction, userId,
                cancellationToken));
        await users.SetEnabledAsync(userId, false, cancellationToken);
        await users.EndSessionsAsync(userId, cancellationToken);

        await using var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
            actorId, PartnerScope.ForPartner(partnerId), cancellationToken);
        if (!await ExistsAsync(tx, userId, cancellationToken))
        {
            await tx.Transaction.RollbackAsync(cancellationToken);
            return false;
        }
        foreach (var applicationId in applications)
        {
            await SetAsync(tx, "app.application_id", applicationId.ToString(), cancellationToken);
            await using (var membership = new NpgsqlCommand(
                "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
                tx.Connection, tx.Transaction))
            {
                membership.Parameters.AddWithValue(applicationId);
                membership.Parameters.AddWithValue(userId);
                await membership.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var grants = new NpgsqlCommand(
                "DELETE FROM access.role_grants WHERE application_id = $1 AND grantee_type = 'user' AND grantee = $2",
                tx.Connection, tx.Transaction);
            grants.Parameters.AddWithValue(applicationId);
            grants.Parameters.AddWithValue(userId.ToString());
            await grants.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var sql in new[]
                 {
                     "DELETE FROM access.partner_users WHERE user_id = $1",
                     "DELETE FROM access.partner_administrators WHERE user_id = $1 AND partner_id = $2",
                 })
        {
            await using var delete = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
            delete.Parameters.AddWithValue(userId);
            if (sql.Contains("$2")) delete.Parameters.AddWithValue(partnerId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await RecordAsync(tx, "partner.user_removed", actorId.ToString(), new Dictionary<string, string?>
        {
            ["partner"] = partnerId.ToString(),
            ["user"] = userId.ToString(),
        }, cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetEnabledAsync(Guid partnerId, Guid actorId, Guid userId, bool enabled,
        string reason, CancellationToken cancellationToken = default)
    {
        if (!await IsPartnerUserAsync(partnerId, userId, cancellationToken)) return false;
        await users.SetEnabledAsync(userId, enabled, cancellationToken);

        await using var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
            actorId, PartnerScope.ForPartner(partnerId), cancellationToken);
        await RecordAsync(tx, enabled ? "partner.user_enabled" : "partner.user_disabled",
            actorId.ToString(), new Dictionary<string, string?>
            {
                ["partner"] = partnerId.ToString(),
                ["user"] = userId.ToString(),
                ["reason"] = reason.Trim(),
            }, cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<AccessReview?> GetReviewAsync(Guid partnerId, DateOnly periodStart,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.ForPartner(partnerId),
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT period_start, due_at, confirmed_at FROM access.access_reviews
                    WHERE partner_id = $1 AND period_start = $2
                    """, conn);
                cmd.Parameters.AddWithValue(partnerId);
                cmd.Parameters.AddWithValue(periodStart);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken)
                    ? new AccessReview(reader.GetFieldValue<DateOnly>(0), reader.GetDateTime(1),
                        reader.IsDBNull(2) ? null : reader.GetDateTime(2))
                    : null;
            });

    public async Task<bool> ConfirmReviewAsync(Guid partnerId, Guid actorId, DateOnly periodStart,
        CancellationToken cancellationToken = default)
    {
        DateTime? dueAt = null;
        var firstConfirmation = false;
        var found = false;
        await using (var tx = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access", null,
                         actorId, PartnerScope.ForPartner(partnerId), cancellationToken))
        {
            await using (var review = new NpgsqlCommand(
                """
                SELECT due_at, confirmed_at FROM access.access_reviews
                WHERE partner_id = $1 AND period_start = $2 FOR UPDATE
                """, tx.Connection, tx.Transaction))
            {
                review.Parameters.AddWithValue(partnerId);
                review.Parameters.AddWithValue(periodStart);
                await using var reader = await review.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    found = true;
                    dueAt = reader.GetDateTime(0);
                    firstConfirmation = reader.IsDBNull(1);
                }
            }
            if (!found)
            {
                await tx.Transaction.RollbackAsync(cancellationToken);
                return false;
            }
            if (firstConfirmation)
            {
                await using var confirm = new NpgsqlCommand(
                    """
                    UPDATE access.access_reviews SET confirmed_at = now(), confirmed_by = $3
                    WHERE partner_id = $1 AND period_start = $2
                    """, tx.Connection, tx.Transaction);
                confirm.Parameters.AddWithValue(partnerId);
                confirm.Parameters.AddWithValue(periodStart);
                confirm.Parameters.AddWithValue(actorId);
                await confirm.ExecuteNonQueryAsync(cancellationToken);
            }
            await RecordAsync(tx, "partner.access_review.confirmed", actorId.ToString(),
                new Dictionary<string, string?>
                {
                    ["partner"] = partnerId.ToString(),
                    ["periodStart"] = periodStart.ToString("yyyy-MM-dd"),
                }, cancellationToken);
            await tx.Transaction.CommitAsync(cancellationToken);
        }

        // Late confirmation reactivates the accounts the overdue review suspended.
        if (firstConfirmation && dueAt < DateTime.UtcNow)
        {
            foreach (var userId in await PartnerUserIdsAsync(partnerId, cancellationToken))
                await users.SetEnabledAsync(userId, true, cancellationToken);
        }
        return true;
    }

    public async Task ReconcilePartnerMfaAsync(CancellationToken cancellationToken = default)
    {
        // Phase 1: read every Partner User row in one short transaction; Keycloak calls stay outside.
        var rows = await ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal,
            async conn =>
            {
                var tx = ApplicationScope.Current!.Transaction;
                await SetAsync(conn, tx, "app.partner_admin_worker", "on", cancellationToken);
                var result = new List<(Guid PartnerId, Guid UserId)>();
                await using var list = new NpgsqlCommand(
                    "SELECT partner_id, user_id FROM access.partner_users ORDER BY partner_id, user_id", conn);
                await using var reader = await list.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    result.Add((reader.GetGuid(0), reader.GetGuid(1)));
                return result;
            });

        // Phase 2: one failing user is logged and never stops the others.
        var enforced = new List<(Guid PartnerId, Guid UserId)>();
        foreach (var (partnerId, userId) in rows)
        {
            try
            {
                var result = await users.EnsurePartnerIdAsync(userId, partnerId, cancellationToken);
                if (result == PartnerMfaResult.Enforced)
                    enforced.Add((partnerId, userId));
                else if (result == PartnerMfaResult.NotStored)
                    logger?.LogError(
                        "Keycloak did not store partner_id for Partner User {UserId}; declare partner_id in the realm user profile and verify with deploy/keycloak/verify.sh.",
                        userId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Partner MFA reconcile failed for Partner User {UserId}.", userId);
            }
        }

        if (enforced.Count == 0)
            return;

        // Phase 3: the enforcement is a privileged change and gets one audit row per stored user.
        await ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal, async conn =>
        {
            var tx = ApplicationScope.Current!.Transaction;
            foreach (var (partnerId, userId) in enforced)
                await RecordAsync(conn, tx, "partner.mfa_enforced", "system",
                    new Dictionary<string, string?>
                    {
                        ["partner"] = partnerId.ToString(),
                        ["user"] = userId.ToString(),
                    }, cancellationToken);
            return 0;
        });
    }

    public async Task<int> RunDueReviewsAsync(DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        // Phase 1 (one short transaction): create/advance reviews, enqueue the 14- and 3-day
        // reminders and collect the unconfirmed users that are now overdue.
        var overdue = await ApplicationScope.RunAsync(ConnectionString(), null, null,
            PartnerScope.Internal, async conn =>
            {
                var tx = ApplicationScope.Current!.Transaction;
                // The review job alone crosses Partners, through the two named scopes (#242).
                await SetAsync(conn, tx, "app.partner_admin_worker", "on", cancellationToken);
                await SetAsync(conn, tx, "app.access_review_worker", "on", cancellationToken);
                await SetAsync(conn, tx, "app.application_id", PlatformMessages.ToString(),
                    cancellationToken);

                var due = new List<(Guid PartnerId, DateOnly PeriodStart, List<Guid> Users)>();
                foreach (var partnerId in await PartnerIdsAsync(conn, tx, cancellationToken))
                {
                    await SetAsync(conn, tx, "app.partner_id", partnerId.ToString(), cancellationToken);
                    if (await LatestReviewAsync(conn, tx, partnerId, nowUtc, cancellationToken)
                        is not { } review)
                        continue;

                    if (nowUtc < review.DueAt)
                    {
                        var remaining = (review.DueAt - nowUtc).TotalDays;
                        if (remaining <= 14)
                            await RemindAsync(conn, tx, partnerId, review.Id, 14, cancellationToken);
                        if (remaining <= 3)
                            await RemindAsync(conn, tx, partnerId, review.Id, 3, cancellationToken);
                        continue;
                    }
                    due.Add((partnerId, review.PeriodStart, await PartnerUserIdsAsync(conn, partnerId,
                        cancellationToken)));
                }
                return due;
            });

        // Phase 2: Keycloak work happens outside any transaction.
        var suspended = new List<(Guid PartnerId, DateOnly PeriodStart, Guid UserId)>();
        foreach (var (partnerId, periodStart, userIds) in overdue)
            foreach (var userId in userIds)
            {
                if (!await users.IsEnabledAsync(userId, cancellationToken)) continue;
                await users.SetEnabledAsync(userId, false, cancellationToken);
                suspended.Add((partnerId, periodStart, userId));
            }

        // Phase 3: the suspension is a privileged change and gets its own audit row.
        if (suspended.Count > 0)
            await ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal,
                async conn =>
                {
                    var tx = ApplicationScope.Current!.Transaction;
                    foreach (var (partnerId, periodStart, userId) in suspended)
                        await RecordAsync(conn, tx, "partner.user_suspended", "system",
                            new Dictionary<string, string?>
                            {
                                ["partner"] = partnerId.ToString(),
                                ["user"] = userId.ToString(),
                                ["periodStart"] = periodStart.ToString("yyyy-MM-dd"),
                            }, cancellationToken);
                    return 0;
                });
        return suspended.Count;
    }

    public async Task<IReadOnlyList<PartnerSummary>> ListPartnersAsync(
        CancellationToken cancellationToken = default)
    {
        // Rows first, Keycloak emails after the transaction closes.
        var rows = await ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal,
            async conn =>
            {
                var tx = ApplicationScope.Current!.Transaction;
                await SetAsync(conn, tx, "app.partner_admin_worker", "on", cancellationToken);
                var partners = new List<(Guid Id, string Name)>();
                await using (var list = new NpgsqlCommand(
                    "SELECT id, name FROM access.partners ORDER BY name, id", conn))
                {
                    await using var reader = await list.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        partners.Add((reader.GetGuid(0), reader.GetString(1)));
                }

                var found = new List<(Guid Id, string Name, Guid? Administrator)>();
                foreach (var (partnerId, name) in partners)
                {
                    await SetAsync(conn, tx, "app.partner_id", partnerId.ToString(), cancellationToken);
                    Guid? administrator = null;
                    await using var first = new NpgsqlCommand(
                        """
                        SELECT user_id FROM access.partner_administrators
                        WHERE partner_id = $1 ORDER BY user_id LIMIT 1
                        """, conn, tx);
                    first.Parameters.AddWithValue(partnerId);
                    if (await first.ExecuteScalarAsync(cancellationToken) is Guid id)
                        administrator = id;
                    found.Add((partnerId, name, administrator));
                }
                return found;
            });

        var summaries = new List<PartnerSummary>();
        foreach (var (partnerId, name, administrator) in rows)
            summaries.Add(new PartnerSummary(partnerId, name, administrator is { } userId
                ? await users.EmailAsync(userId, cancellationToken)
                : null));
        return summaries;
    }

    public async Task<IReadOnlyList<PartnerUserInfo>> ListUsersAsync(Guid partnerId, Guid actorId,
        CancellationToken cancellationToken = default)
    {
        // A user's roles live in each Application they are admitted to, so the rows are read
        // per Application under its scope; Keycloak emails are resolved after the transaction.
        var (rows, lastConfirmed) = await ApplicationScope.RunAsync(ConnectionString(), null, actorId,
            PartnerScope.ForPartner(partnerId), async conn =>
            {
                var tx = ApplicationScope.Current!.Transaction;
                var members = new List<Guid>();
                await using (var list = new NpgsqlCommand(
                    "SELECT user_id FROM access.partner_users ORDER BY user_id", conn))
                {
                    await using var reader = await list.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        members.Add(reader.GetGuid(0));
                }

                DateTimeOffset? confirmed = null;
                await using (var reviews = new NpgsqlCommand(
                    "SELECT max(confirmed_at) FROM access.access_reviews WHERE partner_id = $1", conn))
                {
                    reviews.Parameters.AddWithValue(partnerId);
                    if (await reviews.ExecuteScalarAsync(cancellationToken) is DateTime at)
                        confirmed = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc));
                }

                var info = new List<(Guid Id, List<string> Roles)>();
                foreach (var userId in members)
                {
                    var roles = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var applicationId in await ApplicationIdsAsync(conn, tx, userId,
                                 cancellationToken))
                    {
                        await SetAsync(conn, tx, "app.application_id", applicationId.ToString(),
                            cancellationToken);
                        await using var grants = new NpgsqlCommand(
                            """
                            SELECT role_name FROM access.role_grants
                            WHERE grantee_type = 'user' AND grantee = $1 ORDER BY role_name
                            """, conn, tx);
                        grants.Parameters.AddWithValue(userId.ToString());
                        await using var reader = await grants.ExecuteReaderAsync(cancellationToken);
                        while (await reader.ReadAsync(cancellationToken))
                            roles.Add(reader.GetString(0));
                    }
                    await SetAsync(conn, tx, "app.application_id", "", cancellationToken);
                    info.Add((userId, [.. roles]));
                }
                return (info, confirmed);
            });

        var infos = new List<PartnerUserInfo>();
        foreach (var (userId, roles) in rows)
            infos.Add(new PartnerUserInfo(userId,
                await users.EmailAsync(userId, cancellationToken) ?? "", roles, lastConfirmed));
        return infos;
    }

    public Task<bool> IsAdministratorAsync(Guid partnerId, Guid actorId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), null, actorId, PartnerScope.ForPartner(partnerId),
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT EXISTS (SELECT 1 FROM access.partner_administrators
                                   WHERE partner_id = $1 AND user_id = $2)
                    """, conn);
                cmd.Parameters.AddWithValue(partnerId);
                cmd.Parameters.AddWithValue(actorId);
                return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            });

    public Task<bool> IsPartnerUserAsync(Guid partnerId, Guid userId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), null, userId, PartnerScope.ForPartner(partnerId),
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT EXISTS (SELECT 1 FROM access.partner_users
                                   WHERE partner_id = $1 AND user_id = $2)
                    """, conn);
                cmd.Parameters.AddWithValue(partnerId);
                cmd.Parameters.AddWithValue(userId);
                return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            });

    public Task<bool> IsPlatformAdminAsync(Guid userId,
        CancellationToken cancellationToken = default) =>
        users.IsPlatformAdminAsync(userId, cancellationToken);

    private static async Task<List<Guid>> PartnerIdsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        var partners = new List<Guid>();
        await using var list = new NpgsqlCommand("SELECT id FROM access.partners ORDER BY id", conn, tx);
        await using var reader = await list.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            partners.Add(reader.GetGuid(0));
        return partners;
    }

    private static async Task<List<Guid>> PartnerUserIdsAsync(NpgsqlConnection conn, Guid partnerId,
        CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using var members = new NpgsqlCommand(
            "SELECT user_id FROM access.partner_users WHERE partner_id = $1 ORDER BY user_id", conn);
        members.Parameters.AddWithValue(partnerId);
        await using var reader = await members.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<List<Guid>> PartnerUserIdsAsync(Guid partnerId, CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync(ConnectionString(), null, null,
            PartnerScope.ForPartner(partnerId),
            conn => PartnerUserIdsAsync(conn, partnerId, cancellationToken));

    private static async Task<ReviewRow?> LatestReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid partnerId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        ReviewRow? latest = null;
        await using (var review = new NpgsqlCommand(
            """
            SELECT id, period_start, due_at, confirmed_at FROM access.access_reviews
            WHERE partner_id = $1 ORDER BY period_start DESC LIMIT 1
            """, conn, tx))
        {
            review.Parameters.AddWithValue(partnerId);
            await using var reader = await review.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                latest = new ReviewRow(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1),
                    reader.GetDateTime(2), reader.IsDBNull(3) ? null : reader.GetDateTime(3));
        }

        if (latest is null)
            return await InsertReviewAsync(conn, tx, partnerId, DateOnly.FromDateTime(nowUtc),
                cancellationToken);
        if (latest.ConfirmedAt is not null)
            return await InsertReviewAsync(conn, tx, partnerId, latest.PeriodStart.AddDays(90),
                cancellationToken);
        return latest;
    }

    private static async Task<ReviewRow> InsertReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid partnerId, DateOnly periodStart, CancellationToken cancellationToken)
    {
        var dueAt = periodStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(90);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO access.access_reviews (partner_id, period_start, due_at)
            VALUES ($1, $2, $3) ON CONFLICT (partner_id, period_start) DO NOTHING
            """, conn, tx))
        {
            insert.Parameters.AddWithValue(partnerId);
            insert.Parameters.AddWithValue(periodStart);
            insert.Parameters.AddWithValue(dueAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var read = new NpgsqlCommand(
            """
            SELECT id, period_start, due_at, confirmed_at FROM access.access_reviews
            WHERE partner_id = $1 AND period_start = $2
            """, conn, tx);
        read.Parameters.AddWithValue(partnerId);
        read.Parameters.AddWithValue(periodStart);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ReviewRow(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1), reader.GetDateTime(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3));
    }

    private async Task RemindAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid partnerId,
        Guid reviewId, int daysBefore, CancellationToken cancellationToken)
    {
        var administrators = new List<Guid>();
        await using (var list = new NpgsqlCommand(
            "SELECT user_id FROM access.partner_administrators WHERE partner_id = $1 ORDER BY user_id",
            conn, tx))
        {
            list.Parameters.AddWithValue(partnerId);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                administrators.Add(reader.GetGuid(0));
        }
        foreach (var administrator in administrators)
            await outbox.Enqueue("access_review.reminder",
                new { userId = administrator, language = "en", link = $"/admin/partners/{partnerId}" },
                $"access-review:{reviewId}:{daysBefore}");
    }

    private static async Task<List<Guid>> ApplicationIdsAsync(ApplicationTransaction tx, Guid userId,
        CancellationToken cancellationToken) =>
        await ApplicationIdsAsync(tx.Connection, tx.Transaction, userId, cancellationToken);

    private static async Task<List<Guid>> ApplicationIdsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid userId, CancellationToken cancellationToken)
    {
        await SetAsync(conn, tx, "app.user_id", userId.ToString(), cancellationToken);
        var ids = new List<Guid>();
        await using var cmd = new NpgsqlCommand(
            "SELECT application_id FROM access.application_memberships WHERE user_id = $1 ORDER BY application_id",
            conn, tx);
        cmd.Parameters.AddWithValue(userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static async Task AddPartnerUserAsync(ApplicationTransaction tx, Guid partnerId, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)",
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(partnerId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> ExistsAsync(ApplicationTransaction tx, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM access.partner_users WHERE user_id = $1)",
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static IReadOnlyList<string> Resolved(IReadOnlyCollection<string> roles) =>
        roles.Where(role => !string.IsNullOrWhiteSpace(role)).Select(role => role.Trim())
            .Distinct(StringComparer.Ordinal).ToArray();

    private static Dictionary<string, string?> Details(Guid partnerId, Guid userId, string role) => new()
    {
        ["partner"] = partnerId.ToString(),
        ["user"] = userId.ToString(),
        ["role"] = role,
    };

    private Task RecordAsync(ApplicationTransaction tx, string eventType, string actor,
        IReadOnlyDictionary<string, string?> details, CancellationToken cancellationToken) =>
        audit.RecordAsync(tx.Connection, tx.Transaction, new AuditEvent(eventType, actor, details),
            cancellationToken);

    private Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string eventType, string actor,
        IReadOnlyDictionary<string, string?> details, CancellationToken cancellationToken) =>
        audit.RecordAsync(conn, tx, new AuditEvent(eventType, actor, details), cancellationToken);

    private static async Task SetAsync(ApplicationTransaction tx, string setting, string value,
        CancellationToken cancellationToken) =>
        await SetAsync(tx.Connection, tx.Transaction, setting, value, cancellationToken);

    private static async Task SetAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string setting,
        string value, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn, tx);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private string ConnectionString() => resolved ??= connectionString();

    private sealed record ReviewRow(Guid Id, DateOnly PeriodStart, DateTime DueAt, DateTime? ConfirmedAt);
}
