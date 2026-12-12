using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Applications;

public sealed record ApplicationInfo(Guid Id, string Slug, string Name);

/// <summary>An exact Elsa Workflow Version pinned by a Release.</summary>
public sealed record WorkflowReleasePin(string DefinitionId, int Version, string VersionId);

/// <summary>An immutable Definition Version pinned by a Release Manifest v2 (#210).</summary>
public sealed record DefinitionPin(DefinitionKind Kind, string Key, int Version);

/// <summary>A Definition Draft whose revision is not yet in definition_versions (#210).</summary>
public sealed record DraftDefinition(DefinitionKind Kind, string Key, string Content, int DraftRevision);

/// <summary>A Definition Version resolved from a Release's manifest (#210).</summary>
public sealed record ActiveDefinition(DefinitionKind Kind, string Key, int Version, string Content);

/// <summary>An Application's active Release and the activation sequence that set it (#152):
/// the higher sequence is the newer activation, whatever order refreshes arrive in.</summary>
public sealed record ActiveRelease(int ReleaseNo, long Sequence);

public sealed class DuplicateReleaseNumberException(Guid applicationId, Exception innerException)
    : Exception($"Release number already exists for Application {applicationId}.", innerException);

// Applications module (ADR-0001). Issue #59 added the Application registry (ADR-0020): the
// slug catalog the host middleware resolves and the Admin creates Applications in. Issue #61
// adds Draft, Publish and Rollback (ADR-0006): a Draft is the editable unpublished state,
// Publish snapshots it into an immutable Release and activates it atomically, Rollback
// re-points the active Release for new work. Authorization (Creator/Reviewer/Admin,
// ADR-0015) is the caller's job — the design-time endpoints in the Api enforce it.
public interface IApplications
{
    /// <summary>Saves one Definition's Draft at its expected revision (#209, #210).</summary>
    Task<Draft> SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        string content, int expectedRevision, CancellationToken cancellationToken = default);

    /// <summary>One Definition's Draft, or null when there is none (#209, #210).</summary>
    Task<Draft?> GetDraftAsync(Guid applicationId, DefinitionKey key,
        CancellationToken cancellationToken = default);

    /// <summary>Drafts whose (kind, key, draft_revision) has no published Version yet (#210).</summary>
    Task<IReadOnlyList<DraftDefinition>> GetChangedDraftsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the validated changed Drafts and exact Elsa Workflow Versions as a Manifest v2
    /// Release and activates it in one transaction with its audit row (#210); null when there
    /// is nothing to publish. Callers validate Drafts and publish Elsa Versions first, without
    /// holding the registry row lock. Refreshing the hosts (ADR-0045) is the caller's final step.
    /// </summary>
    Task<int?> PublishAsync(Guid applicationId, Guid actorId, string actorName,
        IReadOnlyList<DraftDefinition> drafts,
        IReadOnlyList<WorkflowReleasePin> workflows,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release's exact Workflow Versions, empty when it has none.</summary>
    Task<IReadOnlyList<WorkflowReleasePin>> GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release's content (the Runtime's Form), or null before Publish.</summary>
    Task<string?> GetActiveReleaseContentAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Every Definition Version of one kind pinned by the active Release (#210).</summary>
    Task<IReadOnlyList<ActiveDefinition>> GetActiveDefinitionsAsync(Guid applicationId,
        DefinitionKind kind, CancellationToken cancellationToken = default);

    /// <summary>One Definition Version pinned by the active Release, or null (#210).</summary>
    Task<ActiveDefinition?> GetActiveDefinitionAsync(Guid applicationId,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default);

    /// <summary>One Definition Version pinned by a specific Release, or null (#210).</summary>
    Task<ActiveDefinition?> GetReleaseDefinitionAsync(Guid applicationId, int releaseNo,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default);

    /// <summary>Re-activates an earlier Release for new work; false when that Release
    /// does not exist. Running instances keep their pinned Versions (ADR-0006).</summary>
    Task<bool> RollbackAsync(Guid applicationId, int releaseNo, CancellationToken cancellationToken = default);

    /// <summary>The active Release number, or null before the first Publish.</summary>
    Task<int?> GetActiveReleaseNoAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>The active Release with its activation sequence, or null before the first
    /// Publish: what a host refresh confirms (ADR-0045, #152).</summary>
    Task<ActiveRelease?> GetActiveReleaseAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Every Application's active Release: the host's start-up reload and its
    /// periodic safety-net check (ADR-0045).</summary>
    Task<IReadOnlyDictionary<Guid, ActiveRelease>> GetActiveReleasesAsync(CancellationToken cancellationToken = default);

    Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApplicationInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates the Application; null when the slug is already taken.</summary>
    Task<ApplicationInfo?> CreateAsync(string slug, string name, CancellationToken cancellationToken = default);
}

// Reads and writes the applications schema as egx_applications (001_shared_tables.sql): the
// registry is grant-isolated, drafts and releases RLS-isolated under the Application scope.
// The connection string is read lazily so composing the host never requires database
// configuration.
internal sealed class ApplicationsModule(
    Func<string> connectionString, IRecords records, Func<string>? appConnectionString = null) : IApplications
{
    private readonly DefinitionsModule definitions = new(connectionString);
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public Task<Draft> SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        string content, int expectedRevision, CancellationToken cancellationToken = default) =>
        definitions.SaveDraftAsync(applicationId, actorId, kind, key, content, expectedRevision, cancellationToken);

    public Task<Draft?> GetDraftAsync(Guid applicationId, DefinitionKey key,
        CancellationToken cancellationToken = default) =>
        definitions.GetDraftAsync(applicationId, key, cancellationToken);

    public Task<IReadOnlyList<DraftDefinition>> GetChangedDraftsAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT d.kind, d.key, d.draft_content::text, d.draft_revision
                FROM applications.definitions d
                WHERE d.application_id = $1
                  AND NOT EXISTS (
                      SELECT 1 FROM applications.definition_versions v
                      WHERE v.application_id = d.application_id
                        AND v.kind = d.kind AND v.key = d.key
                        AND v.draft_revision = d.draft_revision)
                ORDER BY d.kind, d.key
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            var drafts = new List<DraftDefinition>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (DefinitionKinds.TryParse(reader.GetString(0), out var kind))
                    drafts.Add(new DraftDefinition(kind, reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
            }
            return (IReadOnlyList<DraftDefinition>)drafts;
        });

    public async Task<int?> PublishAsync(Guid applicationId, Guid actorId, string actorName,
        IReadOnlyList<DraftDefinition> drafts,
        IReadOnlyList<WorkflowReleasePin> workflows,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            appConnectionString?.Invoke() ?? ConnectionString(), "egx_applications", applicationId, null, cancellationToken);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        // Lock the registry row before reading max(release_no); the Elsa call finished before
        // this transaction opened, so the lock is never held across an external call (#210).
        string? slug;
        await using (var lockApp = new NpgsqlCommand(
            "SELECT slug FROM applications.applications WHERE id = $1 FOR UPDATE", conn, tx))
        {
            lockApp.Parameters.AddWithValue(applicationId);
            slug = await lockApp.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (slug is null)
            return null;

        if (drafts.Count == 0 && workflows.Count == 0)
        {
            await using var active = new NpgsqlCommand(
                "SELECT 1 FROM applications.applications WHERE id = $1 AND active_release IS NOT NULL", conn, tx);
            active.Parameters.AddWithValue(applicationId);
            if (await active.ExecuteScalarAsync(cancellationToken) is null)
                return null;
        }

        foreach (var draft in drafts)
        {
            scope.SetRole("egx_applications");
            int version;
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO applications.definition_versions
                    (application_id, kind, key, version, draft_revision, content, published_by)
                SELECT $1, $2, $3,
                       coalesce((SELECT max(v.version)
                                 FROM applications.definition_versions v
                                 WHERE v.application_id = $1 AND v.kind = $2 AND v.key = $3), 0) + 1,
                       $4, $5::jsonb, $6
                RETURNING version
                """, conn, tx))
            {
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(draft.Kind.ToString());
                insert.Parameters.AddWithValue(draft.Key);
                insert.Parameters.AddWithValue(draft.DraftRevision);
                insert.Parameters.AddWithValue(draft.Content);
                insert.Parameters.AddWithValue(actorId);
                version = (int)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }

            if (draft.Kind == DefinitionKind.DataModel)
                await records.SaveDataModelVersionAsync(applicationId, actorId, draft.Key, version,
                    draft.Content, scope, cancellationToken);
            else if (draft.Kind == DefinitionKind.Workflow)
                await GrantWorkflowPrincipalAsync(applicationId, draft.Key, scope, cancellationToken);
        }

        scope.SetRole("egx_applications");
        int releaseNo;
        try
        {
            await using var insertRelease = new NpgsqlCommand(
                """
                INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
                SELECT $1, next.n, jsonb_build_object(
                    'schemaVersion', 2,
                    'definitions', (
                        SELECT coalesce(jsonb_agg(jsonb_build_object(
                                   'kind', kind, 'key', key, 'version', version) ORDER BY kind, key), '[]'::jsonb)
                        FROM (SELECT DISTINCT ON (kind, key) kind, key, version
                              FROM applications.definition_versions
                              WHERE application_id = $1
                              ORDER BY kind, key, version DESC) latest),
                    'workflows', $3::jsonb),
                    $2
                FROM (SELECT coalesce(max(release_no), 0) + 1 AS n
                      FROM applications.releases WHERE application_id = $1) next
                RETURNING release_no
                """, conn, tx);
            insertRelease.Parameters.AddWithValue(applicationId);
            insertRelease.Parameters.AddWithValue(actorId);
            insertRelease.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(workflows, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            });
            releaseNo = (int)(await insertRelease.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DuplicateReleaseNumberException(applicationId, exception);
        }

        await using (var activate = new NpgsqlCommand(
            "UPDATE applications.applications SET active_release = $2, activation_seq = activation_seq + 1 WHERE id = $1",
            conn, tx))
        {
            activate.Parameters.AddWithValue(applicationId);
            activate.Parameters.AddWithValue(releaseNo);
            await activate.ExecuteNonQueryAsync(cancellationToken);
        }

        // ADR-0023 / #220: the audit row commits with the Release, never on a second connection.
        await using (var auditTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, tx))
            await auditTimeout.ExecuteNonQueryAsync(cancellationToken);
        await using (var audit = new NpgsqlCommand(
            """
            SELECT audit.append('release.published', $2::text,
                jsonb_build_object('application', $1::text, 'application_slug', $3,
                                   'release', $4::text, 'username', $5))
            """, conn, tx))
        {
            audit.Parameters.AddWithValue(applicationId);
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(slug);
            audit.Parameters.AddWithValue(releaseNo.ToString(CultureInfo.InvariantCulture));
            audit.Parameters.AddWithValue(actorName);
            await audit.ExecuteScalarAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return releaseNo;
    }

    private static async Task GrantWorkflowPrincipalAsync(Guid applicationId, string workflowKey,
        ApplicationTransaction scope, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_access");
        var grantee = $"workflow:{workflowKey}";
        var workflowActor = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(grantee))[..16]);
        await using (var membership = new NpgsqlCommand(
            """
            INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
            VALUES ($1, $2, false, false)
            ON CONFLICT (application_id, user_id) DO NOTHING
            """, scope.Connection, scope.Transaction))
        {
            membership.Parameters.AddWithValue(applicationId);
            membership.Parameters.AddWithValue(workflowActor);
            await membership.ExecuteNonQueryAsync(cancellationToken);
        }

        scope.SetRole("egx_applications");
        var roleSets = new List<string>();
        await using (var roles = new NpgsqlCommand(
            """
            SELECT content::text FROM (
                SELECT DISTINCT ON (key) key, content
                FROM applications.definition_versions
                WHERE application_id = $1 AND kind = 'RolePermissions'
                ORDER BY key, version DESC) latest
            """, scope.Connection, scope.Transaction))
        {
            roles.Parameters.AddWithValue(applicationId);
            await using var reader = await roles.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                roleSets.Add(reader.GetString(0));
        }

        scope.SetRole("egx_access");
        foreach (var roleSet in roleSets)
        {
            using var document = JsonDocument.Parse(roleSet);
            if (!document.RootElement.TryGetProperty("permissions", out var permissions)
                || permissions.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var permission in permissions.EnumerateArray())
            {
                if (permission.ValueKind != JsonValueKind.Object
                    || !permission.TryGetProperty("role", out var role)
                    || role.ValueKind != JsonValueKind.String
                    || !NamesGrantee(permission, grantee))
                    continue;
                await using var grant = new NpgsqlCommand(
                    """
                    INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
                    SELECT $1, $2, 'user', $3
                    WHERE EXISTS (SELECT 1 FROM access.application_roles
                                  WHERE application_id = $1 AND role_name = $2)
                    ON CONFLICT DO NOTHING
                    """, scope.Connection, scope.Transaction);
                grant.Parameters.AddWithValue(applicationId);
                grant.Parameters.AddWithValue(role.GetString()!);
                grant.Parameters.AddWithValue(grantee);
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        scope.SetRole("egx_applications");
    }

    private static bool NamesGrantee(JsonElement permission, string grantee)
    {
        if (permission.TryGetProperty("grantee", out var single)
            && single.ValueKind == JsonValueKind.String && single.GetString() == grantee)
            return true;
        return permission.TryGetProperty("grantees", out var many)
            && many.ValueKind == JsonValueKind.Array
            && many.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == grantee);
    }

    public async Task<IReadOnlyList<WorkflowReleasePin>> GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT r.manifest->'workflows'
                FROM applications.applications a
                JOIN applications.releases r ON r.application_id = a.id AND r.release_no = a.active_release
                WHERE a.id = $1
                """, conn);
            command.Parameters.AddWithValue(applicationId);
            var json = await command.ExecuteScalarAsync(cancellationToken) as string;
            return json is null
                ? (IReadOnlyList<WorkflowReleasePin>)[]
                : JsonSerializer.Deserialize<WorkflowReleasePin[]>(json,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        });

    public async Task<bool> RollbackAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE applications.applications a
                SET active_release = $2, activation_seq = a.activation_seq + 1
                WHERE a.id = $1 AND EXISTS (
                    SELECT 1 FROM applications.releases r
                    WHERE r.application_id = a.id AND r.release_no = $2)
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        });

    public async Task<string?> GetActiveReleaseContentAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        (await GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main", cancellationToken))?.Content;

    public Task<IReadOnlyList<ActiveDefinition>> GetActiveDefinitionsAsync(Guid applicationId,
        DefinitionKind kind, CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT active_release FROM applications.applications WHERE id = $1", conn);
            cmd.Parameters.AddWithValue(applicationId);
            return await cmd.ExecuteScalarAsync(cancellationToken) is int releaseNo
                ? await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, kind, null, cancellationToken)
                : (IReadOnlyList<ActiveDefinition>)[];
        });

    public async Task<ActiveDefinition?> GetActiveDefinitionAsync(Guid applicationId,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT active_release FROM applications.applications WHERE id = $1", conn);
            cmd.Parameters.AddWithValue(applicationId);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is not int releaseNo)
                return null;
            var definitions = await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, kind, key, cancellationToken);
            return definitions.FirstOrDefault();
        });

    public async Task<ActiveDefinition?> GetReleaseDefinitionAsync(Guid applicationId, int releaseNo,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            var definitions = await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, kind, key, cancellationToken);
            return definitions.FirstOrDefault();
        });

    private static async Task<IReadOnlyList<ActiveDefinition>> ReadReleaseDefinitionsAsync(
        NpgsqlConnection conn, Guid applicationId, int releaseNo, DefinitionKind kind, string? key,
        CancellationToken cancellationToken)
    {
        // A v1 manifest reads as one Form Definition keyed "main" (#210).
        await using var cmd = new NpgsqlCommand(
            """
            SELECT v.kind, v.key, v.version, coalesce(v.content::text, r.manifest->>'content')
            FROM applications.releases r
            CROSS JOIN LATERAL jsonb_array_elements(
                CASE WHEN r.manifest->>'schemaVersion' = '2'
                     THEN r.manifest->'definitions'
                     WHEN r.manifest->>'content' IS NOT NULL
                     THEN jsonb_build_array(jsonb_build_object(
                              'kind', 'Form', 'key', 'main', 'version', r.manifest->>'pinnedVersion'))
                     ELSE '[]'::jsonb END) pin
            LEFT JOIN applications.definition_versions v
              ON v.application_id = r.application_id
             AND v.kind = pin->>'kind' AND v.key = pin->>'key'
             AND v.version = (pin->>'version')::int
            WHERE r.application_id = $1 AND r.release_no = $2
              AND pin->>'kind' = $3
              AND ($4::text IS NULL OR pin->>'key' = $4)
            ORDER BY v.key
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(releaseNo);
        cmd.Parameters.AddWithValue(kind.ToString());
        cmd.Parameters.AddWithValue(key is null ? DBNull.Value : key);
        var definitions = new List<ActiveDefinition>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetString(0) == kind.ToString() && !reader.IsDBNull(3))
                definitions.Add(new ActiveDefinition(kind, reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        }
        return definitions;
    }

    public async Task<int?> GetActiveReleaseNoAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT active_release FROM applications.applications WHERE id = $1", conn);
            cmd.Parameters.AddWithValue(applicationId);
            return await cmd.ExecuteScalarAsync(cancellationToken) is int releaseNo ? releaseNo : (int?)null;
        });

    public async Task<ActiveRelease?> GetActiveReleaseAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT active_release, activation_seq FROM applications.applications
                WHERE id = $1 AND active_release IS NOT NULL
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new ActiveRelease(reader.GetInt32(0), reader.GetInt64(1))
                : null;
        });

    public async Task<IReadOnlyDictionary<Guid, ActiveRelease>> GetActiveReleasesAsync(
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), null, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, active_release, activation_seq FROM applications.applications
                WHERE active_release IS NOT NULL
                """, conn);
            var active = new Dictionary<Guid, ActiveRelease>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                active.Add(reader.GetGuid(0), new ActiveRelease(reader.GetInt32(1), reader.GetInt64(2)));
            return (IReadOnlyDictionary<Guid, ActiveRelease>)active;
        });

    public async Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, slug, name FROM applications.applications WHERE slug = $1", connection);
        cmd.Parameters.AddWithValue(slug);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ApplicationInfo(reader.GetGuid(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    public async Task<IReadOnlyList<ApplicationInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT id, slug, name FROM applications.applications", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var applications = new List<ApplicationInfo>();
        while (await reader.ReadAsync(cancellationToken))
            applications.Add(new ApplicationInfo(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        return applications;
    }

    public async Task<ApplicationInfo?> CreateAsync(
        string slug, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO applications.applications (slug, name) VALUES ($1, $2)
            ON CONFLICT (slug) DO NOTHING
            RETURNING id
            """,
            connection);
        cmd.Parameters.AddWithValue(slug);
        cmd.Parameters.AddWithValue(name);
        var id = await cmd.ExecuteScalarAsync(cancellationToken);
        return id is Guid applicationId ? new ApplicationInfo(applicationId, slug, name) : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(ConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}

public static class ApplicationsModuleRegistration
{
    public static IServiceCollection AddApplicationsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString,
        Func<IServiceProvider, string?>? appConnectionString = null)
    {
        services.AddSingleton<IApplications>(sp => new ApplicationsModule(
            () => connectionString(sp), sp.GetRequiredService<IRecords>(),
            appConnectionString is null ? null : () => appConnectionString(sp) ?? connectionString(sp)));
        services.AddSingleton<IDefinitions>(sp => new DefinitionsModule(() => connectionString(sp)));
        return services;
    }
}
