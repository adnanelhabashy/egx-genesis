using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Pages;
using EgxGenesis.Persistence;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Applications;

public sealed record ApplicationInfo(Guid Id, string Slug, string Name, int ApiMajor = 1, bool External = false);

/// <summary>A runtime Step Endpoint derived from a published <c>HumanTaskActivity</c> (#90).</summary>
public sealed record WorkflowStepEndpointSpec(string WorkflowKey, string ActivityId, string Action, string FormKey)
{
    public string ActionSlug => Action.Trim().ToLowerInvariant();
    public string EndpointKey => $"{WorkflowKey}.{ActivityId}.{ActionSlug}";
}

/// <summary>An exact Elsa Workflow Version pinned by a Release.</summary>
public sealed record WorkflowReleasePin(string DefinitionId, int Version, string VersionId,
    IReadOnlyList<WorkflowStepEndpointSpec>? StepEndpoints = null);

/// <summary>An immutable Definition Version pinned by a Release Manifest v2 (#210).</summary>
public sealed record DefinitionPin(DefinitionKind Kind, string Key, int Version);

/// <summary>A Definition Draft whose revision is not yet in definition_versions (#210).</summary>
public sealed record DraftDefinition(DefinitionKind Kind, string Key, string Content, int DraftRevision);

/// <summary>A Code Plugin pinned by a Release, by id and version (ADR-0056, #163).</summary>
public sealed record PluginPin(string Id, string Version);

/// <summary>A plugin enabled for one Application.</summary>
public sealed record EnabledPlugin(string PluginId, string PluginVersion);

public sealed class UnknownPluginException(string pluginId) : Exception($"unknown_plugin: {pluginId}");

/// <summary>A Definition Version resolved from a Release's manifest (#210).</summary>
public sealed record ActiveDefinition(DefinitionKind Kind, string Key, int Version, string Content);

/// <summary>An Application's active Release and the activation sequence that set it (#152):
/// the higher sequence is the newer activation, whatever order refreshes arrive in.</summary>
public sealed record ActiveRelease(int ReleaseNo, long Sequence);

public sealed class DuplicateReleaseNumberException(Guid applicationId, Exception innerException)
    : Exception($"Release number already exists for Application {applicationId}.", innerException);

/// <summary>One Definition Version a package pins, with the content it carries (#225).</summary>
public sealed record PackageDefinition(DefinitionPin Pin, string Content);

/// <summary>Another package already holds this Release number with different content (#225).</summary>
public sealed class ReleaseConflictException(int releaseNo, Exception? innerException = null)
    : Exception($"Release {releaseNo} already exists with a different package hash.", innerException)
{
    public int ReleaseNo { get; } = releaseNo;
}

/// <summary>An imported Release failed the Publish validation path; nothing was activated (#225).</summary>
/// <summary>The DDL worker did not create an imported Reporting View. The Release is already
/// active, so this answers as a Publish does: 502 ddl_failed (#225, #117).</summary>
public sealed class ImportedViewDdlFailedException(string viewKey)
    : Exception($"The DDL worker did not create Reporting View \"{viewKey}\".")
{
    public string ViewKey { get; } = viewKey;
}

public sealed class ImportedReleaseInvalidException(IReadOnlyList<string> errors)
    : Exception(errors.FirstOrDefault() ?? "The imported Release is invalid.")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>The Applications module's seam onto the worker's Managed Table DDL route (#98, #99):
/// implemented in the Api host, never in the module itself.</summary>
public interface IManagedTableDdl
{
    Task<ManagedTableDdlResult> PlanAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, string previousDefinition, CancellationToken cancellationToken = default);

    Task<ManagedTableDdlResult> ApplyAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, CancellationToken cancellationToken = default);
}

public sealed record ManagedTableDdlResult(bool Success, int StatusCode, string? Error, string? Message);

/// <summary>One Release as the Releases screen lists it (#217): number, publisher, UTC
/// publish time and the Manifest v2 that pins its Definition and Workflow Versions.</summary>
public sealed record ReleaseInfo(int ReleaseNo, Guid PublishedBy, DateTimeOffset PublishedAt, JsonElement Manifest);

/// <summary>Outcome of a Rollback inside the caller's transaction: the Release that was active
/// immediately before the switch, so its audit row records the true predecessor (#181).</summary>
public sealed record RollbackResult(bool Found, int? Previous);

/// <summary>One Definition's Draft and the content the active Release pins, side by side for
/// the Review screen (#216). Either side is null when it does not exist yet.</summary>
public sealed record ReviewDefinition(DefinitionKind Kind, string Key, string? Draft, string? Active);

/// <summary>A Reviewer's note returning one Definition to its Creator (#216).</summary>
public sealed record ReviewReturn(DefinitionKind Kind, string Key, string Note, Guid ReturnedBy,
    DateTimeOffset ReturnedAt);

/// <summary>What the Review screen shows: every Definition's Draft and active content, the
/// notes per Definition, and the Creator's current submission (#216).</summary>
public sealed record ReviewState(IReadOnlyList<ReviewDefinition> Definitions,
    IReadOnlyList<ReviewReturn> Returns, Guid? SubmittedBy, DateTimeOffset? SubmittedAt);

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

    /// <summary>Every Definition Draft of one kind from the definitions table, including
    /// unchanged ones already published (#233).</summary>
    Task<IReadOnlyList<DraftDefinition>> GetDraftsAsync(Guid applicationId, DefinitionKind kind,
        CancellationToken cancellationToken = default);

    /// <summary>The next Data Model Version number Publish will append (issue #98's DDL route).</summary>
    Task<int> GetNextDataModelVersionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default);

    /// <summary>The keys of the Application's RolePermissions Drafts: the Roles a Page may
    /// name at Publish (#203, #174).</summary>
    Task<IReadOnlyList<string>> GetRoleKeysAsync(Guid applicationId,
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
        IReadOnlyList<PluginPin>? plugins = null,
        CancellationToken cancellationToken = default,
        Func<int, IReadOnlyList<EndpointDefinition>, string>? openApiBuilder = null);

    Task<IReadOnlyList<EnabledPlugin>> GetEnabledPluginsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);
    Task SetPluginEnabledAsync(Guid applicationId, Guid actorId, string pluginId, bool enabled,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release's exact Workflow Versions, empty when it has none.</summary>
    Task<IReadOnlyList<WorkflowReleasePin>> GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>One Release's exact Workflow Versions (#178), so a start uses the Release it
    /// reserved under even after a Rollback activated a newer one.</summary>
    Task<IReadOnlyList<WorkflowReleasePin>> GetReleaseWorkflowsAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default);

    /// <summary>Every Definition Version the active Release pins, ordered by kind then key;
    /// every kind when <paramref name="kind"/> is null (#210, #212).</summary>
    Task<IReadOnlyList<ActiveDefinition>> GetActiveDefinitionsAsync(Guid applicationId,
        DefinitionKind? kind = null, CancellationToken cancellationToken = default);

    /// <summary>One Definition Version pinned by the active Release, or null (#210).</summary>
    Task<ActiveDefinition?> GetActiveDefinitionAsync(Guid applicationId,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default);

    /// <summary>One Definition Version pinned by a specific Release, or null (#210).</summary>
    Task<ActiveDefinition?> GetReleaseDefinitionAsync(Guid applicationId, int releaseNo,
        DefinitionKind kind, string key, CancellationToken cancellationToken = default);

    /// <summary>Every Definition Version a specific Release pins, optionally filtered by kind (#86).</summary>
    Task<IReadOnlyList<ActiveDefinition>> GetReleaseDefinitionsAsync(Guid applicationId, int releaseNo,
        DefinitionKind? kind = null, CancellationToken cancellationToken = default);

    /// <summary>The OpenAPI 3.1 document stored with a Release at Publish (#86), or null.</summary>
    Task<string?> GetReleaseOpenApiAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default);

    /// <summary>Every Draft beside the active Release's content, the per-Definition notes and
    /// the current submission (#216); the Review screen renders one row per Definition.</summary>
    Task<ReviewState> GetReviewAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Stores the Reviewer's note for one Definition and clears the submission it
    /// answers; the Creator sees the note until the next Draft save (#216).</summary>
    Task ReturnAsync(Guid applicationId, Guid reviewerId, DefinitionKind kind, string key, string note,
        CancellationToken cancellationToken = default);

    /// <summary>Marks the Draft waiting for a Reviewer (#216). The Reviewer notification is
    /// the Notifications outbox (#82), not this transaction.</summary>
    Task SubmitAsync(Guid applicationId, Guid creatorId, CancellationToken cancellationToken = default);

    /// <summary>One exact Definition Version, or null. A Workflow step pins its Form by
    /// Version (#176); the Version content is immutable, so this never reads the active
    /// Release or the latest Version.</summary>
    Task<ActiveDefinition?> GetDefinitionVersionAsync(Guid applicationId, DefinitionKind kind,
        string key, int version, CancellationToken cancellationToken = default);

    /// <summary>Re-activates an earlier Release for new work; false when that Release
    /// does not exist. Running instances keep their pinned Versions (ADR-0006).</summary>
    Task<bool> RollbackAsync(Guid applicationId, int releaseNo, CancellationToken cancellationToken = default);

    /// <summary>Opens an egx_applications transaction so Rollback and its audit row commit together (#181).</summary>
    Task<ApplicationTransaction> BeginAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Locks the registry row, switches the active Release and materialises its RolePermissions
    /// inside the caller's transaction; the caller appends the audit row and commits.</summary>
    Task<RollbackResult> RollbackAsync(Guid applicationId, int releaseNo,
        ApplicationTransaction transaction, CancellationToken cancellationToken = default);

    /// <summary>Every Release, newest first (#217).</summary>
    Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>The active Release number, or null before the first Publish.</summary>
    Task<int?> GetActiveReleaseNoAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>The active Release with its activation sequence, or null before the first
    /// Publish: what a host refresh confirms (ADR-0045, #152).</summary>
    Task<ActiveRelease?> GetActiveReleaseAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Every Application's active Release: the host's start-up reload and its
    /// periodic safety-net check (ADR-0045).</summary>
    Task<IReadOnlyDictionary<Guid, ActiveRelease>> GetActiveReleasesAsync(CancellationToken cancellationToken = default);

    Task<ApplicationInfo?> GetAsync(Guid applicationId, CancellationToken cancellationToken = default);

    Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApplicationInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates the Application; null when the slug is already taken.</summary>
    Task<ApplicationInfo?> CreateAsync(string slug, string name, CancellationToken cancellationToken = default);

    /// <summary>Changes the slug; null when the new slug is already taken (#218).</summary>
    Task<ApplicationInfo?> RenameAsync(Guid applicationId, string slug,
        CancellationToken cancellationToken = default);

    /// <summary>Marks the Application External (ADR-0027, #76) inside the caller's transaction,
    /// so the audit row commits with the flag (ADR-0053); false when it does not exist.</summary>
    Task<bool> SetExternalAsync(Guid applicationId, bool external, ApplicationTransaction transaction,
        CancellationToken cancellationToken = default);

    /// <summary>The package hash the Release was imported from, or null when it is not an import
    /// or does not exist (#225).</summary>
    Task<string?> GetReleasePackageHashAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default);

    /// <summary>Inserts each PackageDefinition as an immutable definition_versions row at its
    /// pinned version before the inactive Release row, and appends package.imported in the same
    /// transaction (#225); returns the Release number.</summary>
    Task<int> ImportReleaseAsync(Guid applicationId, Guid actorId, int releaseNo, string manifest,
        IReadOnlyList<PackageDefinition> definitions, IReadOnlyDictionary<string, string> dataSources,
        IReadOnlyList<WorkflowReleasePin> workflows, string packageHash,
        CancellationToken cancellationToken = default);

    /// <summary>Runs the full Publish validation path against the target's active model for an
    /// imported Release, then activates it with its audit row in one transaction (#225).</summary>
    Task<int> PublishImportedAsync(Guid applicationId, Guid actorId, int releaseNo,
        CancellationToken cancellationToken = default);
}

// Reads and writes the applications schema as egx_applications (001_shared_tables.sql): the
// registry is grant-isolated, drafts and releases RLS-isolated under the Application scope.
// The connection string is read lazily so composing the host never requires database
// configuration.
internal sealed class ApplicationsModule(
    Func<string> connectionString, IRecords records, Func<string>? appConnectionString = null,
    IAccess? access = null, IOutbox? outbox = null, ComponentRegistry? pageComponents = null,
    PluginRegistry? plugins = null, IManagedTableDdl? ddl = null,
    IReportingViews? reportingViews = null, IDataOperationValidator? dataOperations = null,
    RuleFunctionAdapter? ruleFunctions = null, FormComponentAdapter? formComponents = null) : IApplications
{
    private readonly DefinitionsModule definitions = new(connectionString);
    private readonly ComponentRegistry pages = pageComponents ?? ComponentRegistry.BuiltIn;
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
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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

    public Task<IReadOnlyList<DraftDefinition>> GetDraftsAsync(Guid applicationId, DefinitionKind kind,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT key, draft_content::text, draft_revision
                FROM applications.definitions
                WHERE application_id = $1 AND kind = $2
                ORDER BY key
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(kind.ToString());
            var drafts = new List<DraftDefinition>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                drafts.Add(new DraftDefinition(kind, reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            return (IReadOnlyList<DraftDefinition>)drafts;
        });

    public Task<int> GetNextDataModelVersionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT coalesce(max(version), 0) + 1 FROM applications.definition_versions
                WHERE application_id = $1 AND kind = 'DataModel' AND key = $2
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        });

    public Task<IReadOnlyList<string>> GetRoleKeysAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            conn => ReadRoleKeysAsync(conn, null, applicationId, cancellationToken));

    private static async Task<IReadOnlyList<string>> ReadRoleKeysAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT key FROM applications.definitions
            WHERE application_id = $1 AND kind = 'RolePermissions'
            ORDER BY key
            """, conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        var keys = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            keys.Add(reader.GetString(0));
        return keys;
    }

    public async Task<int?> PublishAsync(Guid applicationId, Guid actorId, string actorName,
        IReadOnlyList<DraftDefinition> drafts,
        IReadOnlyList<WorkflowReleasePin> workflows,
        IReadOnlyList<PluginPin>? plugins = null,
        CancellationToken cancellationToken = default,
        Func<int, IReadOnlyList<EndpointDefinition>, string>? openApiBuilder = null)
    {
        var effectiveDrafts = await MaterializeStepEndpointDraftsAsync(
            applicationId, actorId, drafts, workflows, cancellationToken);

        await using var scope = await ApplicationScope.BeginAsync(
            appConnectionString?.Invoke() ?? ConnectionString(), "egx_applications", applicationId, null,
            PartnerScope.Internal, cancellationToken);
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

        if (effectiveDrafts.Count == 0 && workflows.Count == 0)
        {
            await using var active = new NpgsqlCommand(
                "SELECT 1 FROM applications.applications WHERE id = $1 AND active_release IS NOT NULL", conn, tx);
            active.Parameters.AddWithValue(applicationId);
            if (await active.ExecuteScalarAsync(cancellationToken) is null)
                return null;
        }

        // #203: a Page is only stored when its Components and roles fit the Release; this runs
        // before any Version or Release row so a direct caller activates nothing on failure.
        if (effectiveDrafts.Any(draft => draft.Kind == DefinitionKind.Page))
        {
            var pageErrors = DefinitionValidator.ValidatePages(effectiveDrafts,
                await ReadRoleKeysAsync(conn, tx, applicationId, cancellationToken), pages);
            if (pageErrors.Count > 0)
                throw new InvalidPageSchemaException(pageErrors);
        }

        foreach (var draft in effectiveDrafts)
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
        }

        scope.SetRole("egx_applications");
        int releaseNo;
        try
        {
            string? openApi = null;
            if (openApiBuilder is not null)
            {
                int nextReleaseNo;
                await using (var nextRelease = new NpgsqlCommand(
                    "SELECT coalesce(max(release_no), 0) + 1 FROM applications.releases WHERE application_id = $1", conn, tx))
                {
                    nextRelease.Parameters.AddWithValue(applicationId);
                    nextReleaseNo = (int)(await nextRelease.ExecuteScalarAsync(cancellationToken))!;
                }
                var endpoints = new List<EndpointDefinition>();
                await using (var endpointRows = new NpgsqlCommand(
                    """
                    SELECT key, content::text FROM (
                        SELECT DISTINCT ON (key) key, content
                        FROM applications.definition_versions
                        WHERE application_id = $1 AND kind = 'Endpoint'
                        ORDER BY key, version DESC) latest
                    """, conn, tx))
                {
                    endpointRows.Parameters.AddWithValue(applicationId);
                    await using var reader = await endpointRows.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        endpoints.Add(EndpointDefinition.Parse(reader.GetString(0),
                            JsonDocument.Parse(reader.GetString(1)).RootElement));
                }
                openApi = openApiBuilder(nextReleaseNo, endpoints);
            }

            await using var insertRelease = new NpgsqlCommand(
                """
                INSERT INTO applications.releases (application_id, release_no, manifest, openapi, published_by, plugins)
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
                    $4::jsonb, $2, $5::jsonb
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
            insertRelease.Parameters.Add(new NpgsqlParameter
            {
                Value = (object?)openApi ?? DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            });
            insertRelease.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(plugins ?? [], new JsonSerializerOptions(JsonSerializerDefaults.Web)),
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

        // The Draft is published: it is no longer waiting for review (#216).
        scope.SetRole("egx_applications");
        await using (var clearSubmission = new NpgsqlCommand(
            "DELETE FROM applications.review_submissions WHERE application_id = $1", conn, tx))
        {
            clearSubmission.Parameters.AddWithValue(applicationId);
            await clearSubmission.ExecuteNonQueryAsync(cancellationToken);
        }
        // A saved Draft clears its own note, but a Workflow is saved in Elsa Studio, so its note
        // ends here or it would show again on the next change (#527).
        await using (var clearNotes = new NpgsqlCommand(
            "DELETE FROM applications.review_notes WHERE application_id = $1 AND kind = 'Workflow'", conn, tx))
        {
            clearNotes.Parameters.AddWithValue(applicationId);
            await clearNotes.ExecuteNonQueryAsync(cancellationToken);
        }

        // ADR-0023 / #220: materialise the Release's RolePermissions Definitions in the same
        // transaction (ADR-0053), then audit the commit's writes before COMMIT.
        scope.SetRole("egx_applications");
        var releaseDefinitions = await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, null, null,
            cancellationToken);
        var roleDefinitions = ParseRoleDefinitions(releaseDefinitions
            .Where(definition => definition.Kind == DefinitionKind.RolePermissions).ToArray());
        var definedRoles = await MaterialiseRolePermissionsAsync(scope, applicationId, roleDefinitions,
            cancellationToken);
        await MaterialisePagePermissionsAsync(scope, applicationId, ParsePageRoles(releaseDefinitions),
            cancellationToken);
        scope.SetRole("egx_applications");

        // Workflow principals are granted after materialisation: their roles exist only now (#174).
        foreach (var workflow in effectiveDrafts.Where(draft => draft.Kind == DefinitionKind.Workflow))
        {
            await GrantWorkflowPrincipalAsync(applicationId, workflow.Key, scope, cancellationToken);
            scope.SetRole("egx_applications");
        }

        // ADR-0023 / #220: the audit row commits with the Release, never on a second connection.
        try
        {
            await using (var auditTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, tx))
                await auditTimeout.ExecuteNonQueryAsync(cancellationToken);
            foreach (var role in definedRoles)
            {
                await using var roleAudit = new NpgsqlCommand(
                    """
                    SELECT audit.append('role.defined', $2::text,
                        jsonb_build_object('application', $1::text, 'application_slug', $3,
                                           'role', $4, 'username', $5))
                    """, conn, tx);
                roleAudit.Parameters.AddWithValue(applicationId);
                roleAudit.Parameters.AddWithValue(actorId.ToString());
                roleAudit.Parameters.AddWithValue(slug);
                roleAudit.Parameters.AddWithValue(role);
                roleAudit.Parameters.AddWithValue(actorName);
                await roleAudit.ExecuteScalarAsync(cancellationToken);
            }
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
        }
        catch (NpgsqlException exception)
        {
            throw new AuditUnavailableException(exception);
        }

        await tx.CommitAsync(cancellationToken);
        return releaseNo;
    }

    // RolePermissions Definitions are keyed by role name (issue #174); `field` is "" for an
    // entity-level permission. Publish validated their references before this transaction.
    private static IReadOnlyList<(string Role, bool PartnerRole, IReadOnlyList<RolePermission> Permissions)>
        ParseRoleDefinitions(
            IReadOnlyList<ActiveDefinition> definitions)
    {
        var parsed = new List<(string, bool, IReadOnlyList<RolePermission>)>();
        foreach (var definition in definitions)
        {
            var permissions = new List<RolePermission>();
            var partnerRole = false;
            using (var document = JsonDocument.Parse(definition.Content))
            {
                if (document.RootElement.TryGetProperty("partnerRole", out var flag))
                    partnerRole = flag.ValueKind == JsonValueKind.True;
                if (document.RootElement.TryGetProperty("permissions", out var array)
                    && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (var permission in array.EnumerateArray())
                    {
                        if (permission.ValueKind != JsonValueKind.Object
                            || !permission.TryGetProperty("action", out var action)
                            || action.ValueKind != JsonValueKind.String
                            || !permission.TryGetProperty("entity", out var entity)
                            || entity.ValueKind != JsonValueKind.String)
                            continue;
                        var field = permission.TryGetProperty("field", out var value)
                            && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                        permissions.Add(new RolePermission(action.GetString()!, entity.GetString()!, field));
                    }
                }
            }
            parsed.Add((definition.Key, partnerRole, permissions));
        }
        return parsed;
    }

    // Materialise a Release's RolePermissions as egx_access inside the activation transaction
    // (issue #174): roles and their permission rows become the published set; grants stay.
    // Returns the roles this Release defined, for the audit.
    internal static async Task<IReadOnlyList<string>> MaterialiseRolePermissionsAsync(
        ApplicationTransaction tx, Guid applicationId,
        IReadOnlyList<(string Role, bool PartnerRole, IReadOnlyList<RolePermission> Permissions)> definitions,
        CancellationToken cancellationToken)
    {
        tx.SetRole("egx_access");
        var defined = new List<string>();
        foreach (var (role, partnerRole, _) in definitions)
        {
            await using var insertRole = new NpgsqlCommand(
                """
                INSERT INTO access.application_roles (application_id, role_name, partner_role)
                VALUES ($1, $2, $3) ON CONFLICT DO NOTHING
                RETURNING role_name
                """, tx.Connection, tx.Transaction);
            insertRole.Parameters.AddWithValue(applicationId);
            insertRole.Parameters.AddWithValue(role);
            insertRole.Parameters.AddWithValue(partnerRole);
            if (await insertRole.ExecuteScalarAsync(cancellationToken) is string created)
                defined.Add(created);
            await using var updateRole = new NpgsqlCommand(
                """
                UPDATE access.application_roles SET partner_role = $3
                WHERE application_id = $1 AND role_name = $2 AND partner_role IS DISTINCT FROM $3
                """, tx.Connection, tx.Transaction);
            updateRole.Parameters.AddWithValue(applicationId);
            updateRole.Parameters.AddWithValue(role);
            updateRole.Parameters.AddWithValue(partnerRole);
            await updateRole.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var clear = new NpgsqlCommand(
            "DELETE FROM access.role_permissions WHERE application_id = $1", tx.Connection, tx.Transaction))
        {
            clear.Parameters.AddWithValue(applicationId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var (role, _, permissions) in definitions)
        {
            foreach (var permission in permissions)
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
                    VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
                    """, tx.Connection, tx.Transaction);
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(role);
                insert.Parameters.AddWithValue(permission.Action);
                insert.Parameters.AddWithValue(permission.Entity);
                insert.Parameters.AddWithValue(permission.Field);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        return defined;
    }

    // A Page is readable by exactly the roles its Definition lists (#203, #205): replace the
    // Application's Page permissions with the Release's set, after RolePermissions exists.
    // CanAsync("read", "Page.<key>") parses to entity "Page", field "<key>", so the row stores
    // the Page key in field.
    private static async Task MaterialisePagePermissionsAsync(ApplicationTransaction transaction,
        Guid applicationId, IReadOnlyList<(string Key, IReadOnlyList<string> Roles)> pages,
        CancellationToken cancellationToken)
    {
        transaction.SetRole("egx_access");
        await using (var clear = new NpgsqlCommand(
            "DELETE FROM access.role_permissions WHERE application_id = $1 AND entity = 'Page'",
            transaction.Connection, transaction.Transaction))
        {
            clear.Parameters.AddWithValue(applicationId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var (key, roles) in pages)
        {
            foreach (var role in roles.Distinct(StringComparer.Ordinal))
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
                    VALUES ($1, $2, 'read', 'Page', $3) ON CONFLICT DO NOTHING
                    """, transaction.Connection, transaction.Transaction);
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(role);
                insert.Parameters.AddWithValue(key);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static IReadOnlyList<(string Key, IReadOnlyList<string> Roles)> ParsePageRoles(
        IReadOnlyList<ActiveDefinition> definitions) =>
        definitions.Where(definition => definition.Kind == DefinitionKind.Page)
            .Select(definition => (definition.Key, PageSchema.Parse(definition.Content).Roles))
            .ToArray();

    private static async Task GrantWorkflowPrincipalAsync(Guid applicationId, string workflowKey,
        ApplicationTransaction scope, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_access");
        var grantee = WorkflowActor.Name(workflowKey);
        var workflowActor = WorkflowActor.For(workflowKey);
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
        var roleSets = new List<(string Role, string Content)>();
        await using (var roles = new NpgsqlCommand(
            """
            SELECT key, content::text FROM (
                SELECT DISTINCT ON (key) key, content
                FROM applications.definition_versions
                WHERE application_id = $1 AND kind = 'RolePermissions'
                ORDER BY key, version DESC) latest
            """, scope.Connection, scope.Transaction))
        {
            roles.Parameters.AddWithValue(applicationId);
            await using var reader = await roles.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                roleSets.Add((reader.GetString(0), reader.GetString(1)));
        }

        scope.SetRole("egx_access");
        foreach (var (roleName, roleSet) in roleSets)
        {
            using var document = JsonDocument.Parse(roleSet);
            if (!document.RootElement.TryGetProperty("permissions", out var permissions)
                || permissions.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var permission in permissions.EnumerateArray())
            {
                if (permission.ValueKind != JsonValueKind.Object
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
                grant.Parameters.AddWithValue(roleName);
                // Access matches a user grantee by the actor's id, so the Release's
                // "workflow:<key>" grant lands as the Workflow's principal Guid (#249).
                grant.Parameters.AddWithValue(workflowActor.ToString());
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

    public Task<IReadOnlyList<EnabledPlugin>> GetEnabledPluginsAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT plugin_id, plugin_version
                FROM applications.enabled_plugins
                WHERE application_id = $1
                ORDER BY plugin_id
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            var enabled = new List<EnabledPlugin>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                enabled.Add(new EnabledPlugin(reader.GetString(0), reader.GetString(1)));
            return (IReadOnlyList<EnabledPlugin>)enabled;
        });

    public async Task SetPluginEnabledAsync(Guid applicationId, Guid actorId, string pluginId, bool enabled,
        CancellationToken cancellationToken = default)
    {
        var manifest = plugins?.Manifests.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, pluginId, StringComparison.Ordinal))
            ?? throw new UnknownPluginException(pluginId);
        var version = manifest.Version;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                if (enabled)
                {
                    await using var insert = new NpgsqlCommand(
                        """
                        INSERT INTO applications.enabled_plugins
                            (application_id, plugin_id, plugin_version, enabled_by)
                        VALUES ($1, $2, $3, $4)
                        ON CONFLICT (application_id, plugin_id) DO UPDATE
                        SET plugin_version = EXCLUDED.plugin_version,
                            enabled_by = EXCLUDED.enabled_by,
                            enabled_at = now()
                        """, conn);
                    insert.Parameters.AddWithValue(applicationId);
                    insert.Parameters.AddWithValue(pluginId);
                    insert.Parameters.AddWithValue(version);
                    insert.Parameters.AddWithValue(actorId);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }
                else
                {
                    await using var delete = new NpgsqlCommand(
                        "DELETE FROM applications.enabled_plugins WHERE application_id = $1 AND plugin_id = $2",
                        conn);
                    delete.Parameters.AddWithValue(applicationId);
                    delete.Parameters.AddWithValue(pluginId);
                    await delete.ExecuteNonQueryAsync(cancellationToken);
                }

                try
                {
                    await using var audit = new NpgsqlCommand(
                        """
                        SELECT audit.append($1, $2::text,
                            jsonb_build_object('application', $3, 'plugin', $4, 'version', $5))
                        """, conn);
                    audit.Parameters.AddWithValue(enabled ? "plugin.enabled" : "plugin.disabled");
                    audit.Parameters.AddWithValue(actorId.ToString());
                    audit.Parameters.AddWithValue(applicationId.ToString());
                    audit.Parameters.AddWithValue(pluginId);
                    audit.Parameters.AddWithValue(version);
                    await audit.ExecuteScalarAsync(cancellationToken);
                }
                catch (NpgsqlException exception)
                {
                    throw new AuditUnavailableException(exception);
                }
                return true;
            });
    }

    public async Task<IReadOnlyList<WorkflowReleasePin>> GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT r.manifest->'workflows'
                FROM applications.applications a
                JOIN applications.releases r ON r.application_id = a.id AND r.release_no = a.active_release
                WHERE a.id = $1
                """, conn);
            command.Parameters.AddWithValue(applicationId);
            return await ReadWorkflowPinsAsync(command, cancellationToken);
        });

    public async Task<IReadOnlyList<WorkflowReleasePin>> GetReleaseWorkflowsAsync(Guid applicationId,
        int releaseNo, CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var command = new NpgsqlCommand(
                "SELECT manifest->'workflows' FROM applications.releases WHERE application_id = $1 AND release_no = $2",
                conn);
            command.Parameters.AddWithValue(applicationId);
            command.Parameters.AddWithValue(releaseNo);
            return await ReadWorkflowPinsAsync(command, cancellationToken);
        });

    private static async Task<IReadOnlyList<WorkflowReleasePin>> ReadWorkflowPinsAsync(NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return json is null
            ? (IReadOnlyList<WorkflowReleasePin>)[]
            : JsonSerializer.Deserialize<WorkflowReleasePin[]>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
    }

    public async Task<bool> RollbackAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await BeginAsync(applicationId, cancellationToken);
        var result = await RollbackAsync(applicationId, releaseNo, scope, cancellationToken);
        if (!result.Found)
        {
            await scope.Transaction.RollbackAsync(cancellationToken);
            return false;
        }
        await scope.Transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<ApplicationTransaction> BeginAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.BeginAsync(
            appConnectionString?.Invoke() ?? ConnectionString(), "egx_applications", applicationId, null,
            PartnerScope.Internal, cancellationToken);

    public async Task<RollbackResult> RollbackAsync(Guid applicationId, int releaseNo,
        ApplicationTransaction transaction, CancellationToken cancellationToken = default)
    {
        transaction.SetRole("egx_applications");
        var conn = transaction.Connection;
        var tx = transaction.Transaction;

        // Lock the registry row before reading the active Release (#181): a concurrent Rollback
        // waits here and then records the Release this switch actually replaced.
        int? previous;
        await using (var lockApp = new NpgsqlCommand(
            "SELECT active_release FROM applications.applications WHERE id = $1 FOR UPDATE", conn, tx))
        {
            lockApp.Parameters.AddWithValue(applicationId);
            var current = await lockApp.ExecuteScalarAsync(cancellationToken);
            if (current is null)
                return new RollbackResult(false, null);
            previous = current as int?;
        }

        await using (var cmd = new NpgsqlCommand(
            """
            UPDATE applications.applications
            SET active_release = $2, activation_seq = activation_seq + 1
            WHERE id = $1 AND EXISTS (
                SELECT 1 FROM applications.releases r
                WHERE r.application_id = $1 AND r.release_no = $2)
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) != 1)
                return new RollbackResult(false, null);
        }

        // The target Release's RolePermissions become the live set (issue #174); a Release
        // with none clears the permissions but keeps existing grants.
        var pinned = await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, null, null,
            cancellationToken);
        await MaterialiseRolePermissionsAsync(transaction, applicationId,
            ParseRoleDefinitions(pinned.Where(definition => definition.Kind == DefinitionKind.RolePermissions)
                .ToArray()), cancellationToken);
        await MaterialisePagePermissionsAsync(transaction, applicationId, ParsePageRoles(pinned),
            cancellationToken);

        return new RollbackResult(true, previous);
    }

    public Task<IReadOnlyList<ActiveDefinition>> GetActiveDefinitionsAsync(Guid applicationId,
        DefinitionKind? kind = null, CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var definitions = await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, kind, key, cancellationToken);
            return definitions.FirstOrDefault();
        });

    public async Task<IReadOnlyList<ActiveDefinition>> GetReleaseDefinitionsAsync(Guid applicationId,
        int releaseNo, DefinitionKind? kind = null, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
            await ReadReleaseDefinitionsAsync(conn, applicationId, releaseNo, kind, null, cancellationToken));

    public async Task<string?> GetReleaseOpenApiAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT openapi::text FROM applications.releases WHERE application_id = $1 AND release_no = $2", conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            return await cmd.ExecuteScalarAsync(cancellationToken) as string;
        });

    public async Task<ReviewState> GetReviewAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        // The active side is #212's manifest read; the Draft side is #209's definitions table.
        var active = await GetActiveDefinitionsAsync(applicationId, null, cancellationToken);
        var activeByKey = active.ToDictionary(definition => (definition.Kind, definition.Key),
            definition => definition.Content);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var drafts = new Dictionary<(DefinitionKind Kind, string Key), string>();
            await using (var draftRows = new NpgsqlCommand(
                "SELECT kind, key, draft_content::text FROM applications.definitions WHERE application_id = $1",
                conn))
            {
                draftRows.Parameters.AddWithValue(applicationId);
                await using var reader = await draftRows.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    if (DefinitionKinds.TryParse(reader.GetString(0), out var kind))
                        drafts[(kind, reader.GetString(1))] = reader.GetString(2);
            }

            var returns = new List<ReviewReturn>();
            await using (var noteRows = new NpgsqlCommand(
                """
                SELECT kind, key, note, returned_by, returned_at
                FROM applications.review_notes WHERE application_id = $1
                ORDER BY kind, key
                """, conn))
            {
                noteRows.Parameters.AddWithValue(applicationId);
                await using var reader = await noteRows.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    if (DefinitionKinds.TryParse(reader.GetString(0), out var kind))
                        returns.Add(new ReviewReturn(kind, reader.GetString(1), reader.GetString(2),
                            reader.GetGuid(3), reader.GetFieldValue<DateTimeOffset>(4)));
            }

            Guid? submittedBy = null;
            DateTimeOffset? submittedAt = null;
            await using (var submission = new NpgsqlCommand(
                "SELECT submitted_by, submitted_at FROM applications.review_submissions WHERE application_id = $1",
                conn))
            {
                submission.Parameters.AddWithValue(applicationId);
                await using var reader = await submission.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    submittedBy = reader.GetGuid(0);
                    submittedAt = reader.GetFieldValue<DateTimeOffset>(1);
                }
            }

            var definitions = drafts.Keys.Union(activeByKey.Keys)
                .OrderBy(key => key.Kind).ThenBy(key => key.Key, StringComparer.Ordinal)
                .Select(key => new ReviewDefinition(key.Kind, key.Key,
                    drafts.GetValueOrDefault(key), activeByKey.GetValueOrDefault(key)))
                .ToList();
            return new ReviewState(definitions, returns, submittedBy, submittedAt);
        });
    }

    public async Task ReturnAsync(Guid applicationId, Guid reviewerId, DefinitionKind kind, string key, string note,
        CancellationToken cancellationToken = default)
    {
        var creators = access is null
            ? []
            : (await access.ListMembershipsAsync(applicationId, cancellationToken)).Memberships
                .Where(membership => membership.Creator).Select(membership => membership.UserId).ToArray();
        await using var scope = await BeginAsync(applicationId, cancellationToken);
        Guid? creator = null;
        await using (var submission = new NpgsqlCommand(
            "SELECT submitted_by FROM applications.review_submissions WHERE application_id = $1",
            scope.Connection, scope.Transaction))
        {
            submission.Parameters.AddWithValue(applicationId);
            creator = await submission.ExecuteScalarAsync(cancellationToken) as Guid?;
        }
        await using (var upsert = new NpgsqlCommand(
            """
            INSERT INTO applications.review_notes (application_id, kind, key, note, returned_by)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (application_id, kind, key) DO UPDATE
            SET note = EXCLUDED.note, returned_by = EXCLUDED.returned_by, returned_at = now()
            """, scope.Connection, scope.Transaction))
        {
            upsert.Parameters.AddWithValue(applicationId);
            upsert.Parameters.AddWithValue(kind.ToString());
            upsert.Parameters.AddWithValue(key);
            upsert.Parameters.AddWithValue(note);
            upsert.Parameters.AddWithValue(reviewerId);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        // A returned Draft is no longer waiting for review.
        await using (var clear = new NpgsqlCommand(
            "DELETE FROM applications.review_submissions WHERE application_id = $1",
            scope.Connection, scope.Transaction))
        {
            clear.Parameters.AddWithValue(applicationId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        if (outbox is not null)
            await EnqueueReviewAsync(scope.Connection, scope.Transaction, applicationId,
                creator is { } previous ? [previous] : creators, "returned", cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    public async Task SubmitAsync(Guid applicationId, Guid creatorId,
        CancellationToken cancellationToken = default)
    {
        var reviewers = access is null
            ? []
            : (await access.ListMembershipsAsync(applicationId, cancellationToken)).Memberships
                .Where(membership => membership.Reviewer).Select(membership => membership.UserId).ToArray();
        await using var scope = await BeginAsync(applicationId, cancellationToken);
        await using var upsert = new NpgsqlCommand(
            """
            INSERT INTO applications.review_submissions (application_id, submitted_by)
            VALUES ($1, $2)
            ON CONFLICT (application_id) DO UPDATE
            SET submitted_by = EXCLUDED.submitted_by, submitted_at = now()
            """, scope.Connection, scope.Transaction);
        upsert.Parameters.AddWithValue(applicationId);
        upsert.Parameters.AddWithValue(creatorId);
        await upsert.ExecuteNonQueryAsync(cancellationToken);
        if (outbox is not null)
            await EnqueueReviewAsync(scope.Connection, scope.Transaction, applicationId, reviewers,
                "submitted", cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    // #82: one row per recipient; the per-recipient dedup key keeps an unedited re-submit or
    // re-return to one notification.
    private async Task EnqueueReviewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid applicationId, IReadOnlyList<Guid> recipients, string outcome, CancellationToken cancellationToken)
    {
        var (applicationName, revision) = await ReviewTargetAsync(connection, transaction, applicationId,
            cancellationToken);
        foreach (var recipient in recipients)
            await outbox!.Enqueue(NotificationTemplates.DraftReview,
                ReviewPayload(recipient, applicationName, outcome),
                ReviewDedupKey(applicationId, revision, outcome, recipient));
    }

    // #82: the notification payload carries the Application name and the Review link only,
    // never a Definition's content (ADR-0037).
    private static object ReviewPayload(Guid userId, string applicationName, string outcome) =>
        new { userId, applicationName, link = "/review", language = "en", outcome };

    private static string ReviewDedupKey(Guid applicationId, int revision, string outcome, Guid userId) =>
        $"draft:{applicationId}:{revision}:{outcome}:{userId}";

    private static async Task<(string Name, int Revision)> ReviewTargetAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid applicationId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT a.name,
                   COALESCE((SELECT max(draft_revision) FROM applications.definitions
                             WHERE application_id = a.id), 0)
            FROM applications.applications a WHERE a.id = $1
            """, connection, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetString(0), reader.GetInt32(1))
            : ("", 0);
    }

    public async Task<ActiveDefinition?> GetDefinitionVersionAsync(Guid applicationId,
        DefinitionKind kind, string key, int version, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT kind, key, version, content::text
                FROM applications.definition_versions
                WHERE application_id = $1 AND kind = $2 AND key = $3 AND version = $4
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(kind.ToString());
            cmd.Parameters.AddWithValue(key);
            cmd.Parameters.AddWithValue(version);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new ActiveDefinition(
                    DefinitionKinds.TryParse(reader.GetString(0), out var parsed)
                        ? parsed
                        : throw new InvalidOperationException($"\"{reader.GetString(0)}\" is not a DefinitionKind."),
                    reader.GetString(1), reader.GetInt32(2), reader.GetString(3))
                : null;
        });

    private static async Task<IReadOnlyList<ActiveDefinition>> ReadReleaseDefinitionsAsync(
        NpgsqlConnection conn, Guid applicationId, int releaseNo, DefinitionKind? kind, string? key,
        CancellationToken cancellationToken)
    {
        // A v1 manifest reads as one Form Definition keyed "main" (#210). The pin, not the
        // Version row, names kind/key/version: a Release may pin a Version the row lacks.
        await using var cmd = new NpgsqlCommand(
            """
            SELECT pin->>'kind', pin->>'key', (pin->>'version')::int,
                   coalesce(v.content::text, r.manifest->>'content')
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
              AND ($3::text IS NULL OR pin->>'kind' = $3)
              AND ($4::text IS NULL OR pin->>'key' = $4)
            ORDER BY 1, 2
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(releaseNo);
        cmd.Parameters.AddWithValue(kind is null ? DBNull.Value : kind.Value.ToString());
        cmd.Parameters.AddWithValue(key is null ? DBNull.Value : key);
        var definitions = new List<ActiveDefinition>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (DefinitionKinds.TryParse(reader.GetString(0), out var parsedKind) && !reader.IsDBNull(3))
                definitions.Add(new ActiveDefinition(parsedKind, reader.GetString(1), reader.GetInt32(2),
                    reader.GetString(3)));
        }
        return definitions;
    }

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT release_no, published_by, published_at, manifest::text
                FROM applications.releases WHERE application_id = $1 ORDER BY release_no DESC
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            var releases = new List<ReleaseInfo>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                using var manifest = JsonDocument.Parse(reader.GetString(3));
                releases.Add(new ReleaseInfo(reader.GetInt32(0), reader.GetGuid(1),
                    reader.GetFieldValue<DateTimeOffset>(2), manifest.RootElement.Clone()));
            }
            return (IReadOnlyList<ReleaseInfo>)releases;
        });

    public async Task<int?> GetActiveReleaseNoAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT active_release FROM applications.applications WHERE id = $1", conn);
            cmd.Parameters.AddWithValue(applicationId);
            return await cmd.ExecuteScalarAsync(cancellationToken) is int releaseNo ? releaseNo : (int?)null;
        });

    public async Task<ActiveRelease?> GetActiveReleaseAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        => await ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal, async conn =>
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

    private const string ApplicationColumns = "id, slug, name, api_major, external";

    private static ApplicationInfo ReadApplication(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetBoolean(4));

    public async Task<ApplicationInfo?> GetAsync(Guid applicationId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            $"SELECT {ApplicationColumns} FROM applications.applications WHERE id = $1", connection);
        cmd.Parameters.AddWithValue(applicationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApplication(reader) : null;
    }

    public async Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            $"SELECT {ApplicationColumns} FROM applications.applications WHERE slug = $1", connection);
        cmd.Parameters.AddWithValue(slug);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApplication(reader) : null;
    }

    public async Task<IReadOnlyList<ApplicationInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {ApplicationColumns} FROM applications.applications", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var applications = new List<ApplicationInfo>();
        while (await reader.ReadAsync(cancellationToken))
            applications.Add(ReadApplication(reader));
        return applications;
    }

    public async Task<bool> SetExternalAsync(Guid applicationId, bool external, ApplicationTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        transaction.SetRole("egx_applications");
        await using var cmd = new NpgsqlCommand(
            "UPDATE applications.applications SET external = $2 WHERE id = $1", transaction.Connection,
            transaction.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(external);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ApplicationInfo?> CreateAsync(
        string slug, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO applications.applications (slug, name) VALUES ($1, $2)
            ON CONFLICT (slug) DO NOTHING
            RETURNING id, api_major
            """,
            connection);
        cmd.Parameters.AddWithValue(slug);
        cmd.Parameters.AddWithValue(name);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ApplicationInfo(reader.GetGuid(0), slug, name, reader.GetInt32(1))
            : null;
    }

    public async Task<ApplicationInfo?> RenameAsync(Guid applicationId, string slug,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE applications.applications SET slug = $2 WHERE id = $1
            RETURNING slug, name, api_major, external
            """,
            connection);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(slug);
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new ApplicationInfo(applicationId, reader.GetString(0), reader.GetString(1),
                    reader.GetInt32(2), reader.GetBoolean(3))
                : null;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<DraftDefinition>> MaterializeStepEndpointDraftsAsync(
        Guid applicationId, Guid actorId, IReadOnlyList<DraftDefinition> drafts,
        IReadOnlyList<WorkflowReleasePin> workflows, CancellationToken cancellationToken)
    {
        var specs = new Dictionary<string, WorkflowStepEndpointSpec>(StringComparer.Ordinal);
        foreach (var workflow in drafts.Where(d => d.Kind == DefinitionKind.Workflow))
            foreach (var spec in DefinitionValidator.ExtractStepEndpoints(workflow.Key, workflow.Content))
                specs.TryAdd(spec.EndpointKey, spec);
        foreach (var workflow in workflows)
            foreach (var spec in workflow.StepEndpoints ?? [])
                specs.TryAdd(spec.EndpointKey, spec);
        if (specs.Count == 0)
            return drafts;

        var effective = drafts.ToList();
        foreach (var spec in specs.Values.OrderBy(s => s.EndpointKey, StringComparer.Ordinal))
        {
            var activeForm = await definitions.GetActiveVersionAsync(
                applicationId, new(DefinitionKind.Form, spec.FormKey), cancellationToken);
            var formDrafted = effective.Any(d =>
                d.Kind == DefinitionKind.Form && string.Equals(d.Key, spec.FormKey, StringComparison.Ordinal));
            var formVersion = (formDrafted ? (activeForm?.Version ?? 0) + 1 : activeForm?.Version ?? 1)
                .ToString(CultureInfo.InvariantCulture);

            var key = spec.EndpointKey;
            var existingIndex = effective.FindIndex(d =>
                d.Kind == DefinitionKind.Endpoint && string.Equals(d.Key, key, StringComparison.Ordinal));
            var existingDraft = await definitions.GetDraftAsync(
                applicationId, new(DefinitionKind.Endpoint, key), cancellationToken);
            var existingContent = existingIndex >= 0
                ? effective[existingIndex].Content
                : existingDraft?.Content ?? (await definitions.GetActiveVersionAsync(
                    applicationId, new(DefinitionKind.Endpoint, key), cancellationToken))?.Content;

            var method = "POST";
            var path = $"{spec.WorkflowKey}/{{id:guid}}/{spec.ActivityId}/{spec.ActionSlug}";
            if (existingContent is not null)
            {
                try
                {
                    using var existingDoc = JsonDocument.Parse(existingContent);
                    var parsed = EndpointDefinition.Parse(key, existingDoc.RootElement);
                    method = parsed.Method.Method;
                    path = parsed.PathTemplate.TrimStart('/');
                }
                catch (Exception exception) when (exception is JsonException or EndpointDefinitionException)
                {
                }
            }

            var content = JsonSerializer.Serialize(new
            {
                path,
                method,
                mode = "step",
                target = new
                {
                    workflowKey = spec.WorkflowKey,
                    activityId = spec.ActivityId,
                    action = spec.Action,
                    formKey = spec.FormKey,
                    formVersion,
                },
                @async = false,
                idempotent = true,
            });

            if (existingDraft is null || !JsonContentEquals(existingDraft.Content, content))
            {
                var saved = await SaveDraftAsync(applicationId, actorId, DefinitionKind.Endpoint,
                    key, content, existingDraft?.Revision ?? 0, cancellationToken);
                var updated = new DraftDefinition(DefinitionKind.Endpoint, key, content, saved.Revision);
                if (existingIndex >= 0)
                    effective[existingIndex] = updated;
                else
                    effective.Add(updated);
            }
            else if (existingIndex < 0)
            {
                var activeEndpoint = await definitions.GetActiveVersionAsync(
                    applicationId, new(DefinitionKind.Endpoint, key), cancellationToken);
                if (activeEndpoint is null || activeEndpoint.DraftRevision != existingDraft.Revision)
                    effective.Add(new DraftDefinition(DefinitionKind.Endpoint, key, existingDraft.Content, existingDraft.Revision));
            }
        }
        return effective;
    }

    private static bool JsonContentEquals(string left, string right)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(left),
                System.Text.Json.Nodes.JsonNode.Parse(right));
        }
        catch (JsonException)
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }

    public Task<string?> GetReleasePackageHashAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT package_hash FROM applications.releases WHERE application_id = $1 AND release_no = $2",
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            return await cmd.ExecuteScalarAsync(cancellationToken) as string;
        });

    // #225: an import writes the package's Definition Versions at their pinned versions and an
    // inactive Release, with its audit row, in one transaction. It never moves active_release.
    public async Task<int> ImportReleaseAsync(Guid applicationId, Guid actorId, int releaseNo, string manifest,
        IReadOnlyList<PackageDefinition> definitions, IReadOnlyDictionary<string, string> dataSources,
        IReadOnlyList<WorkflowReleasePin> workflows, string packageHash,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            appConnectionString?.Invoke() ?? ConnectionString(), "egx_applications", applicationId, null,
            PartnerScope.Internal, cancellationToken);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        string? slug;
        await using (var lockApp = new NpgsqlCommand(
            "SELECT slug FROM applications.applications WHERE id = $1 FOR UPDATE", conn, tx))
        {
            lockApp.Parameters.AddWithValue(applicationId);
            slug = await lockApp.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (slug is null)
            throw new InvalidOperationException($"unknown_application: {applicationId}");

        int? inserted;
        try
        {
            foreach (var definition in definitions)
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO applications.definition_versions
                        (application_id, kind, key, version, draft_revision, content, published_by)
                    VALUES ($1, $2, $3, $4, 0, $5::jsonb, $6)
                    """, conn, tx);
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(definition.Pin.Kind.ToString());
                insert.Parameters.AddWithValue(definition.Pin.Key);
                insert.Parameters.AddWithValue(definition.Pin.Version);
                insert.Parameters.AddWithValue(definition.Content);
                insert.Parameters.AddWithValue(actorId);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var insertRelease = new NpgsqlCommand(
                """
                INSERT INTO applications.releases
                    (application_id, release_no, manifest, published_by, package_hash)
                VALUES ($1, $2, $3::jsonb, $4, $5)
                ON CONFLICT (application_id, release_no) DO NOTHING
                RETURNING release_no
                """, conn, tx);
            insertRelease.Parameters.AddWithValue(applicationId);
            insertRelease.Parameters.AddWithValue(releaseNo);
            insertRelease.Parameters.AddWithValue(manifest);
            insertRelease.Parameters.AddWithValue(actorId);
            insertRelease.Parameters.AddWithValue(packageHash);
            // A missing row is a concurrent insert, never a number to cast (#225).
            inserted = await insertRelease.ExecuteScalarAsync(cancellationToken) is int number ? number : null;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // The target already holds one of the pinned Definition Versions.
            throw new ReleaseConflictException(releaseNo, exception);
        }

        if (inserted is null)
        {
            await using var existing = new NpgsqlCommand(
                "SELECT package_hash FROM applications.releases WHERE application_id = $1 AND release_no = $2",
                conn, tx);
            existing.Parameters.AddWithValue(applicationId);
            existing.Parameters.AddWithValue(releaseNo);
            if (await existing.ExecuteScalarAsync(cancellationToken) as string != packageHash)
                throw new ReleaseConflictException(releaseNo);
            await tx.CommitAsync(cancellationToken);
            return releaseNo;
        }

        // ADR-0023 / #220: the audit row commits with the Release, never on a second connection.
        try
        {
            await using (var auditTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, tx))
                await auditTimeout.ExecuteNonQueryAsync(cancellationToken);
            await using var audit = new NpgsqlCommand(
                """
                SELECT audit.append('package.imported', $2::text,
                    jsonb_build_object('application', $1::text, 'application_slug', $3,
                                       'release', $4::text, 'packageHash', $5,
                                       'dataSources', $6::jsonb, 'workflows', $7::jsonb))
                """, conn, tx);
            audit.Parameters.AddWithValue(applicationId);
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(slug);
            audit.Parameters.AddWithValue(releaseNo.ToString(CultureInfo.InvariantCulture));
            audit.Parameters.AddWithValue(packageHash);
            audit.Parameters.Add(Jsonb(dataSources));
            audit.Parameters.Add(Jsonb(workflows));
            await audit.ExecuteScalarAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            throw new AuditUnavailableException(exception);
        }

        await tx.CommitAsync(cancellationToken);
        return releaseNo;
    }

    private static NpgsqlParameter Jsonb(object value) => new()
    {
        Value = JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        NpgsqlDbType = NpgsqlDbType.Jsonb,
    };

    // #225: an imported Release goes through the same validation path as a Publish, against the
    // target's own model, and only then is activated with its audit row in one transaction.
    public async Task<int> PublishImportedAsync(Guid applicationId, Guid actorId, int releaseNo,
        CancellationToken cancellationToken = default)
    {
        await CheckImportedManifestAsync(applicationId, releaseNo, cancellationToken);
        var application = await GetAsync(applicationId, cancellationToken)
            ?? throw new ImportedReleaseInvalidException(["The Application does not exist."]);
        var definitions = await GetReleaseDefinitionsAsync(applicationId, releaseNo, null, cancellationToken);
        var drafts = definitions.Select(definition =>
            new DraftDefinition(definition.Kind, definition.Key, definition.Content, 0)).ToArray();
        var models = definitions.Where(definition => definition.Kind == DefinitionKind.DataModel).ToArray();
        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var model in models)
            previous[model.Key] = await records.GetLatestDefinitionAsync(applicationId, model.Key,
                cancellationToken);

        var knownPluginTypes = formComponents?.KnownComponents();
        var enabledPluginTypes = formComponents is null
            ? null
            : await formComponents.EnabledComponentsAsync(applicationId, cancellationToken);
        try
        {
            DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(applicationId, drafts,
                records, this, pages, cancellationToken, dataOperations, ruleFunctions, enabledPluginTypes,
                knownPluginTypes));

            // #210: every imported Data Model pin becomes a Data Model Version before the DDL call.
            if (models.Length > 0)
            {
                await using var versions = await BeginAsync(applicationId, cancellationToken);
                foreach (var model in models)
                    await records.SaveDataModelVersionAsync(applicationId, actorId, model.Key, model.Version,
                        model.Content, versions, cancellationToken);
                await versions.Transaction.CommitAsync(cancellationToken);
            }

            // #98 / #99: a Managed Table is planned and provisioned by the worker's DDL login.
            foreach (var model in models.Where(model =>
                         DataModelDefinition.StorageMode(model.Content) == ManagedTables.ManagedStorage))
            {
                if (ddl is null)
                    throw new ImportedReleaseInvalidException(["Managed Table DDL is not configured."]);
                if (ManagedTables.ValidateSlug(application.Slug) is { } slugError)
                    throw new ArgumentException(slugError.Message);
                if (previous[model.Key] is { } before)
                {
                    var planned = await ddl.PlanAsync(applicationId, model.Key, model.Version, model.Content,
                        before, cancellationToken);
                    if (!planned.Success)
                        throw new ImportedReleaseInvalidException(
                            [planned.Message ?? planned.Error ?? "The DDL worker did not apply the migration plan."]);
                }
                var applied = await ddl.ApplyAsync(applicationId, model.Key, model.Version, model.Content,
                    cancellationToken);
                if (!applied.Success)
                    throw new ImportedReleaseInvalidException(
                        [applied.Message ?? applied.Error ?? "The DDL worker did not apply the Data Model."]);
            }
        }
        catch (Exception exception) when (exception is DefinitionValidationException or InvalidPageSchemaException
            or InvalidPermissionException or ReportingViewValidationException or ArgumentException
            or InvalidDataModelChangeException or AllowlistViolationException or StorageSwitchStartedException)
        {
            throw new ImportedReleaseInvalidException(ValidationErrors(exception));
        }

        await using var scope = await BeginAsync(applicationId, cancellationToken);
        var conn = scope.Connection;
        var tx = scope.Transaction;
        scope.SetRole("egx_applications");
        await using (var activate = new NpgsqlCommand(
            """
            UPDATE applications.applications
            SET active_release = $2, activation_seq = activation_seq + 1
            WHERE id = $1 AND EXISTS (
                SELECT 1 FROM applications.releases
                WHERE application_id = $1 AND release_no = $2)
            """, conn, tx))
        {
            activate.Parameters.AddWithValue(applicationId);
            activate.Parameters.AddWithValue(releaseNo);
            if (await activate.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ImportedReleaseInvalidException([$"Release {releaseNo} does not exist."]);
        }

        // #174: the imported Release's RolePermissions and Page permissions become the live set.
        await MaterialiseRolePermissionsAsync(scope, applicationId,
            ParseRoleDefinitions(definitions.Where(definition => definition.Kind == DefinitionKind.RolePermissions)
                .ToArray()), cancellationToken);
        await MaterialisePagePermissionsAsync(scope, applicationId, ParsePageRoles(definitions), cancellationToken);
        scope.SetRole("egx_applications");

        // Workflow principals are granted after materialisation: their roles exist only now (#174).
        foreach (var workflow in definitions.Where(definition => definition.Kind == DefinitionKind.Workflow))
        {
            await GrantWorkflowPrincipalAsync(applicationId, workflow.Key, scope, cancellationToken);
            scope.SetRole("egx_applications");
        }

        // ADR-0023 / #220: the audit row commits with the activation.
        try
        {
            await using (var auditTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, tx))
                await auditTimeout.ExecuteNonQueryAsync(cancellationToken);
            await using var audit = new NpgsqlCommand(
                """
                SELECT audit.append('release.published', $2::text,
                    jsonb_build_object('application', $1::text, 'application_slug', $3,
                                       'release', $4::text, 'imported', true))
                """, conn, tx);
            audit.Parameters.AddWithValue(applicationId);
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(application.Slug);
            audit.Parameters.AddWithValue(releaseNo.ToString(CultureInfo.InvariantCulture));
            await audit.ExecuteScalarAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            throw new AuditUnavailableException(exception);
        }
        await tx.CommitAsync(cancellationToken);

        // #117: the Reporting Views see the committed Release and its role permissions.
        if (reportingViews is not null)
        {
            foreach (var view in definitions.Where(definition => definition.Kind == DefinitionKind.ReportingView))
            {
                if ((await reportingViews.CreateAsync(applicationId, actorId, releaseNo, view.Key, view.Content,
                        cancellationToken)).Outcome == ReportingViewOutcome.DdlFailed)
                    throw new ImportedViewDdlFailedException(view.Key);
            }
        }
        return releaseNo;
    }

    // #171-c: an imported Release is only activated when its Manifest v2 pins resolve.
    private async Task CheckImportedManifestAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT r.manifest->>'schemaVersion',
                       (SELECT count(*) FROM jsonb_array_elements(coalesce(r.manifest->'definitions', '[]'::jsonb)) pin
                        WHERE NOT EXISTS (SELECT 1 FROM applications.definition_versions v
                                          WHERE v.application_id = r.application_id
                                            AND v.kind = pin->>'kind' AND v.key = pin->>'key'
                                            AND v.version = (pin->>'version')::int))
                FROM applications.releases r WHERE r.application_id = $1 AND r.release_no = $2
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new ImportedReleaseInvalidException([$"Release {releaseNo} does not exist."]);
            if (reader.IsDBNull(0) || reader.GetString(0) != "2")
                throw new ImportedReleaseInvalidException(["The Release manifest is not schemaVersion 2."]);
            if (reader.GetInt64(1) > 0)
                throw new ImportedReleaseInvalidException(
                    ["The Release manifest pins a Definition Version that is missing."]);
            return true;
        });

    // Every validation failure of the Publish path, as the flat list the import answers with.
    private static IReadOnlyList<string> ValidationErrors(Exception exception) => exception switch
    {
        DefinitionValidationException validation => validation.Errors
            .Select(error => $"{validation.Kind} {validation.Key}: {error}").ToArray(),
        InvalidPageSchemaException page => page.Errors,
        InvalidPermissionException permission => [permission.Detail],
        ReportingViewValidationException view => [view.Message],
        InvalidDataModelChangeException changes => changes.Errors
            .Select(error => $"{error.Field}: {error.Message}").ToArray(),
        _ => [exception.Message],
    };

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
        Func<IServiceProvider, string?>? appConnectionString = null, ComponentRegistry? pageComponents = null)
    {
        var plugins = PluginRegistry.Discover(Path.Combine(AppContext.BaseDirectory, "plugins"));
        // #237/#238: the money-round Rule function and stars Form component plugins are built
        // in (no assembly); the registry is the instance Applications, ApplicationPluginRegistry
        // and adapters share.
        plugins.RegisterBuiltIn(RuleFunctionAdapter.MoneyRoundPlugin);
        plugins.RegisterBuiltIn(FormComponentAdapter.StarsPlugin);
        services.AddSingleton(plugins);
        services.AddSingleton<IPluginRegistry>(sp => new ApplicationPluginRegistry(plugins, sp));
        services.AddSingleton(sp => new RuleFunctionAdapter(sp.GetRequiredService<IPluginRegistry>()));
        services.AddSingleton(sp => new FormComponentAdapter(sp.GetRequiredService<IPluginRegistry>()));
        services.AddSingleton<IApplications>(sp => new ApplicationsModule(
            () => connectionString(sp), sp.GetRequiredService<IRecords>(),
            appConnectionString is null ? null : () => appConnectionString(sp) ?? connectionString(sp),
            sp.GetService<IAccess>(), sp.GetService<IOutbox>(), pageComponents, plugins,
            sp.GetService<IManagedTableDdl>(), sp.GetService<IReportingViews>(),
            sp.GetService<IDataOperationValidator>(), sp.GetRequiredService<RuleFunctionAdapter>(),
            sp.GetRequiredService<FormComponentAdapter>()));
        services.AddSingleton<IDefinitions>(sp => new DefinitionsModule(() => connectionString(sp)));
        return services;
    }
}

// The single enablement contract (#163): known plugins by kind, and the Application's enabled
// plugins filtered to that kind from applications.enabled_plugins.
internal sealed class ApplicationPluginRegistry(PluginRegistry plugins, IServiceProvider services) : IPluginRegistry
{
    public IReadOnlySet<string> Known(PluginKind kind) =>
        plugins.Manifests
            .Where(manifest => manifest.Contributes(kind))
            .Select(manifest => manifest.Id)
            .ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlySet<string>> EnabledAsync(Guid applicationId, PluginKind kind,
        CancellationToken cancellationToken = default)
    {
        var known = Known(kind);
        var enabled = await services.GetRequiredService<IApplications>()
            .GetEnabledPluginsAsync(applicationId, cancellationToken);
        return enabled
            .Select(plugin => plugin.PluginId)
            .Where(known.Contains)
            .ToHashSet(StringComparer.Ordinal);
    }
}
