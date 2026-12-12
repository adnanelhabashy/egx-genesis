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

/// <summary>An Application's active Release and the activation sequence that set it (#152):
/// the higher sequence is the newer activation, whatever order refreshes arrive in.</summary>
public sealed record ActiveRelease(int ReleaseNo, long Sequence);

// Applications module (ADR-0001). Issue #59 added the Application registry (ADR-0020): the
// slug catalog the host middleware resolves and the Admin creates Applications in. Issue #61
// adds Draft, Publish and Rollback (ADR-0006): a Draft is the editable unpublished state,
// Publish snapshots it into an immutable Release and activates it atomically, Rollback
// re-points the active Release for new work. Authorization (Creator/Reviewer/Admin,
// ADR-0015) is the caller's job — the design-time endpoints in the Api enforce it.
public interface IApplications
{
    /// <summary>Saves the Application's Draft, replacing any previous content.</summary>
    Task SaveDraftAsync(Guid applicationId, Guid actorId, string content,
        CancellationToken cancellationToken = default);

    /// <summary>The Draft's content, or null when there is none (the Studio loads it).</summary>
    Task<string?> GetDraftAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the Draft as a new immutable Release and activates it in the same
    /// transaction; null when the Application has no Draft. Refreshing the hosts
    /// (ADR-0045) is the caller's final step after a successful Publish. Throws
    /// <see cref="InvalidFormSchemaException"/> and releases nothing when the Draft's Form
    /// uses features outside the ADR-0017 subset.
    /// </summary>
    Task<int?> PublishAsync(Guid applicationId, Guid actorId, IReadOnlyList<WorkflowReleasePin>? workflows = null,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release's exact Workflow Versions, empty when it has none.</summary>
    Task<IReadOnlyList<WorkflowReleasePin>> GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release's content (the Runtime's Form), or null before Publish.</summary>
    Task<string?> GetActiveReleaseContentAsync(Guid applicationId, CancellationToken cancellationToken = default);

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
internal sealed class ApplicationsModule(Func<string> connectionString, IRecords records) : IApplications
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task SaveDraftAsync(Guid applicationId, Guid actorId, string content,
        CancellationToken cancellationToken = default)
    {
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO applications.drafts (application_id, content, updated_by)
                VALUES ($1, $2, $3)
                ON CONFLICT (application_id) DO UPDATE
                SET content = EXCLUDED.content, updated_by = EXCLUDED.updated_by, updated_at = now()
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(content);
            cmd.Parameters.AddWithValue(actorId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        });
    }

    public async Task<string?> GetDraftAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT content FROM applications.drafts WHERE application_id = $1", conn);
            cmd.Parameters.AddWithValue(applicationId);
            return await cmd.ExecuteScalarAsync(cancellationToken) as string;
        });

    public async Task<int?> PublishAsync(Guid applicationId, Guid actorId,
        IReadOnlyList<WorkflowReleasePin>? workflows = null, CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            string? content;
            await using (var draft = new NpgsqlCommand(
                "SELECT content FROM applications.drafts WHERE application_id = $1", conn))
            {
                draft.Parameters.AddWithValue(applicationId);
                content = await draft.ExecuteScalarAsync(cancellationToken) as string;
            }
            workflows ??= [];
            if (content is null && workflows.Count == 0)
                return (int?)null;

            if (content is not null)
            {
                // Validated inside the transaction, so an unsupported Draft is never released.
                var errors = FormioSchema.UnsupportedFeatures(content);
                if (errors.Count > 0)
                    throw new InvalidFormSchemaException(errors);

                // A bound Form must name a published Entity and only its fields (issue #69).
                var binding = FormioSchema.Binding(content);
                if (binding.Entity is not null)
                {
                    var fields = await records.GetFieldDefinitionsAsync(applicationId, binding.Entity, cancellationToken);
                    if (fields is null)
                        throw new InvalidFormSchemaException(
                            [$"""entity: no published Data Model Version for "{binding.Entity}" """]);
                    var known = fields.ToDictionary(
                        field => field.Name,
                        field => new FormModelField(field.Name, field.Type, field.Required,
                            field.Min, field.Max, field.MinLength, field.MaxLength, field.Format),
                        StringComparer.Ordinal);
                    var unknown = binding.Keys.Where(key => !known.ContainsKey(key)).Distinct().ToArray();
                    if (unknown.Length > 0)
                        throw new InvalidFormSchemaException(unknown.Select(key =>
                            $"""component key "{key}" is not a field of Entity "{binding.Entity}" """).ToList());
                    var looser = FormioSchema.LooserThanModel(content, known);
                    if (looser.Count > 0)
                        throw new InvalidFormSchemaException(looser);
                }
            }

            if (content is not null)
            {
                // ADR-0007: every Rule carries test cases recorded by the browser evaluator;
                // the .NET evaluator re-runs them and any disagreement blocks the Release.
                var ruleErrors = FormRules.Validate(content);
                if (ruleErrors.Count > 0)
                    throw new InvalidFormSchemaException(ruleErrors.Select(error => $"rules: {error}").ToList());
            }

            // The immutable Release manifest pins the Form content and every exact Workflow Version.
            // shortcut: two concurrent Publishes race on release_no and one fails on the
            // primary key — loud, never corrupt; lock the registry row if that ever matters.
            int releaseNo;
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
                SELECT $1, n, jsonb_build_object(
                    'pinnedVersion', n, 'content', $2::text,
                    'workflows', $3::jsonb), $4
                FROM (SELECT coalesce(max(release_no), 0) + 1 AS n
                      FROM applications.releases WHERE application_id = $1) next
                RETURNING release_no
                """,
                conn))
            {
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.Add(new NpgsqlParameter
                {
                    Value = content is null ? DBNull.Value : content,
                    NpgsqlDbType = NpgsqlDbType.Text,
                });
                insert.Parameters.Add(new NpgsqlParameter
                {
                    Value = JsonSerializer.Serialize(workflows, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    NpgsqlDbType = NpgsqlDbType.Jsonb,
                });
                insert.Parameters.AddWithValue(actorId);
                releaseNo = (int)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }

            await using var activate = new NpgsqlCommand(
                "UPDATE applications.applications SET active_release = $2, activation_seq = activation_seq + 1 WHERE id = $1", conn);
            activate.Parameters.AddWithValue(applicationId);
            activate.Parameters.AddWithValue(releaseNo);
            await activate.ExecuteNonQueryAsync(cancellationToken);
            return releaseNo;
        });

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
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT r.manifest->>'content'
                FROM applications.applications a
                JOIN applications.releases r
                  ON r.application_id = a.id AND r.release_no = a.active_release
                WHERE a.id = $1
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            return await cmd.ExecuteScalarAsync(cancellationToken) as string;
        });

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
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.AddSingleton<IApplications>(sp => new ApplicationsModule(
            () => connectionString(sp), sp.GetRequiredService<IRecords>()));
        services.AddSingleton<IDefinitions>(sp => new DefinitionsModule(() => connectionString(sp)));
        return services;
    }
}
