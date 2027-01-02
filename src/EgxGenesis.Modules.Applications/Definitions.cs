using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Applications;

// Definitions (ADR-0006, issue #209): every design artefact is a Definition, addressed by its
// kind and a stable key, not by position. The database stores kind as text and constrains no
// value — this enum is the list — so every read and write parses it strictly here.
public enum DefinitionKind
{
    Form,
    DataModel,
    Workflow,
    RolePermissions,
    Rule,
    EntryPoint,
    Endpoint,
    Grid,
    ReportingView,
    Page,
    Dashboard,
    Theme,
    Layout,
    Menu,
    DataOperation,
    Lookup,
    Report,
}

public sealed record DefinitionKey(DefinitionKind Kind, string Key);

/// <summary>A Definition's editable Draft and the revision that optimistic saves compare against.</summary>
public sealed record Draft(DefinitionKey Key, int Revision, string Content, Guid UpdatedBy, DateTimeOffset UpdatedAt);

/// <summary>An immutable published Definition Version (ADR-0006).</summary>
public sealed record DefinitionVersion(DefinitionKey Key, int Version, int DraftRevision, string Content,
    Guid PublishedBy, DateTimeOffset PublishedAt);

/// <summary>A Draft and the active Version it is compared against, for the definition list.</summary>
public sealed record DefinitionSummary(DefinitionKey Key, int DraftRevision, int? ActiveVersion,
    bool DiffersFromActive, DateTimeOffset UpdatedAt);

/// <summary>An optimistic save lost: the Draft is at <paramref name="currentRevision"/>, not the expected one.</summary>
public sealed class RevisionConflictException(int currentRevision) : Exception
{
    public int CurrentRevision { get; } = currentRevision;
}

public sealed class DefinitionNotFoundException(string key) : Exception($"No draft for definition \"{key}\".");

public interface IDefinitions
{
    Task<Draft?> GetDraftAsync(Guid applicationId, DefinitionKey key, CancellationToken ct = default);

    /// <summary>Every Draft of one kind, or of the whole Application when <paramref name="kind"/> is null.</summary>
    Task<IReadOnlyList<DefinitionSummary>> ListDraftsAsync(Guid applicationId, DefinitionKind? kind,
        CancellationToken ct = default);

    /// <summary>Every key of one kind ever published here with the <c>name</c> in its newest
    /// Version, if it has one. Includes imported Releases, which write Versions but no Draft.</summary>
    Task<IReadOnlyDictionary<string, string?>> ListPublishedNamesAsync(Guid applicationId, DefinitionKind kind,
        CancellationToken ct = default);

    /// <summary>The highest published Version of the Definition, or null when none is published.</summary>
    // shortcut: "active" is the highest Version until #210 pins each Definition's Version in the Release Manifest.
    Task<DefinitionVersion?> GetActiveVersionAsync(Guid applicationId, DefinitionKey key, CancellationToken ct = default);

    Task<Draft> SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        string content, int expectedRevision, CancellationToken ct = default);

    /// <summary>Restores the active Version's content (or deletes the Draft when none is published)
    /// and returns the revision written or deleted, for the audit.</summary>
    Task<int> DeleteDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        CancellationToken ct = default);
}

// Strict parse of the kind the routes and the module boundary accept: the enum's exact
// spelling, so a URL segment and a stored row mean the same thing.
public static class DefinitionKinds
{
    public static bool TryParse(string? value, out DefinitionKind kind) =>
        Enum.TryParse(value, ignoreCase: false, out kind) && Enum.IsDefined(kind);
}

// Every Definitions write is one ApplicationScope transaction (ADR-0005), and every Draft save
// is one statement, so the revision check and the write cannot interleave (#209).
internal sealed class DefinitionsModule(Func<string> connectionString) : IDefinitions
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public Task<Draft?> GetDraftAsync(Guid applicationId, DefinitionKey key,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT draft_revision, draft_content::text, updated_by, updated_at
                FROM applications.definitions
                WHERE application_id = $1 AND kind = $2 AND key = $3
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(key.Kind.ToString());
            cmd.Parameters.AddWithValue(key.Key);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? ReadDraft(reader, key) : null;
        });

    public Task<IReadOnlyList<DefinitionSummary>> ListDraftsAsync(Guid applicationId, DefinitionKind? kind,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT d.kind, d.key, d.draft_revision, d.updated_at, v.version,
                       (v.content IS NOT DISTINCT FROM d.draft_content)
                FROM applications.definitions d
                LEFT JOIN LATERAL (
                    SELECT version, content FROM applications.definition_versions v
                    WHERE v.application_id = d.application_id AND v.kind = d.kind AND v.key = d.key
                    ORDER BY version DESC
                    LIMIT 1) v ON TRUE
                WHERE d.application_id = $1 AND ($2::text IS NULL OR d.kind = $2::text)
                ORDER BY d.kind, d.key
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(kind is null ? DBNull.Value : kind.Value.ToString());
            var summaries = new List<DefinitionSummary>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = new DefinitionKey(Parse(reader.GetString(0)), reader.GetString(1));
                var activeVersion = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4);
                summaries.Add(new DefinitionSummary(key, reader.GetInt32(2), activeVersion,
                    activeVersion is not null && !reader.GetBoolean(5), reader.GetFieldValue<DateTimeOffset>(3)));
            }
            return (IReadOnlyList<DefinitionSummary>)summaries;
        });

    public Task<IReadOnlyDictionary<string, string?>> ListPublishedNamesAsync(Guid applicationId, DefinitionKind kind,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT DISTINCT ON (key) key, content->>'name' FROM applications.definition_versions
                WHERE application_id = $1 AND kind = $2 ORDER BY key, version DESC
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(kind.ToString());
            var names = new Dictionary<string, string?>(StringComparer.Ordinal);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                names[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            return (IReadOnlyDictionary<string, string?>)names;
        });

    public Task<DefinitionVersion?> GetActiveVersionAsync(Guid applicationId, DefinitionKey key,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT version, draft_revision, content::text, published_by, published_at
                FROM applications.definition_versions
                WHERE application_id = $1 AND kind = $2 AND key = $3
                ORDER BY version DESC
                LIMIT 1
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(key.Kind.ToString());
            cmd.Parameters.AddWithValue(key.Key);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new DefinitionVersion(key, reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2),
                    reader.GetGuid(3), reader.GetFieldValue<DateTimeOffset>(4))
                : null;
        });

    public Task<Draft> SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        string content, int expectedRevision, CancellationToken cancellationToken = default)
    {
        // T27: the platform validation copy of an Elsa graphical Workflow is canonical JSON.
        if (kind == DefinitionKind.Workflow)
            content = WorkflowDraftNormalizer.Normalize(content);
        return ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var definitionKey = new DefinitionKey(kind, key);
            // Revision 0 means "create": a create that loses the race must not overwrite the
            // row the other Creator just wrote, so it inserts only when the key is free.
            var sql = expectedRevision == 0
                ? """
                  INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
                  VALUES ($1, $3, $4, $5::jsonb, $2)
                  ON CONFLICT (application_id, kind, key) DO NOTHING
                  RETURNING draft_revision, draft_content::text, updated_by, updated_at
                  """
                : """
                  UPDATE applications.definitions
                  SET draft_content = $5::jsonb, draft_revision = draft_revision + 1,
                      updated_by = $2, updated_at = now()
                  WHERE application_id = $1 AND kind = $3 AND key = $4 AND draft_revision = $6
                  RETURNING draft_revision, draft_content::text, updated_by, updated_at
                  """;
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(actorId);
            cmd.Parameters.AddWithValue(kind.ToString());
            cmd.Parameters.AddWithValue(key);
            cmd.Parameters.AddWithValue(content);
            cmd.Parameters.AddWithValue(expectedRevision);
            Draft? saved;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                saved = await reader.ReadAsync(cancellationToken) ? ReadDraft(reader, definitionKey) : null;
            }
            if (saved is not null)
            {
                // A saved Draft no longer answers the Reviewer's note (#216): the Creator changed it.
                await using var clearNote = new NpgsqlCommand(
                    "DELETE FROM applications.review_notes WHERE application_id = $1 AND kind = $2 AND key = $3",
                    conn);
                clearNote.Parameters.AddWithValue(applicationId);
                clearNote.Parameters.AddWithValue(kind.ToString());
                clearNote.Parameters.AddWithValue(key);
                await clearNote.ExecuteNonQueryAsync(cancellationToken);
                return saved;
            }

            // No row changed: either the key exists (a stale create or revision) or it is gone.
            await using var current = new NpgsqlCommand(
                """
                SELECT draft_revision FROM applications.definitions
                WHERE application_id = $1 AND kind = $2 AND key = $3
                """, conn);
            current.Parameters.AddWithValue(applicationId);
            current.Parameters.AddWithValue(kind.ToString());
            current.Parameters.AddWithValue(key);
            if (await current.ExecuteScalarAsync(cancellationToken) is int currentRevision)
                throw new RevisionConflictException(currentRevision);
            throw new DefinitionNotFoundException(key);
        });
    }

    public Task<int> DeleteDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            // Discard restores the active Version's content as a new draft revision (ADR-0006);
            // with nothing published the Draft itself goes away. #210 swaps the highest Version
            // for the active Release's Manifest v2 pin.
            string? activeContent;
            await using (var active = new NpgsqlCommand(
                """
                SELECT content::text FROM applications.definition_versions
                WHERE application_id = $1 AND kind = $2 AND key = $3
                ORDER BY version DESC
                LIMIT 1
                """, conn))
            {
                active.Parameters.AddWithValue(applicationId);
                active.Parameters.AddWithValue(kind.ToString());
                active.Parameters.AddWithValue(key);
                activeContent = await active.ExecuteScalarAsync(cancellationToken) as string;
            }

            if (activeContent is not null)
            {
                await using var restore = new NpgsqlCommand(
                    """
                    INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
                    VALUES ($1, $3, $4, $5::jsonb, $2)
                    ON CONFLICT (application_id, kind, key) DO UPDATE
                    SET draft_content = EXCLUDED.draft_content,
                        draft_revision = definitions.draft_revision + 1,
                        updated_by = EXCLUDED.updated_by,
                        updated_at = now()
                    RETURNING draft_revision
                    """, conn);
                restore.Parameters.AddWithValue(applicationId);
                restore.Parameters.AddWithValue(actorId);
                restore.Parameters.AddWithValue(kind.ToString());
                restore.Parameters.AddWithValue(key);
                restore.Parameters.AddWithValue(activeContent);
                return (int)(await restore.ExecuteScalarAsync(cancellationToken))!;
            }

            await using var delete = new NpgsqlCommand(
                """
                DELETE FROM applications.definitions
                WHERE application_id = $1 AND kind = $2 AND key = $3
                RETURNING draft_revision
                """, conn);
            delete.Parameters.AddWithValue(applicationId);
            delete.Parameters.AddWithValue(kind.ToString());
            delete.Parameters.AddWithValue(key);
            if (await delete.ExecuteScalarAsync(cancellationToken) is int deletedRevision)
                return deletedRevision;
            throw new DefinitionNotFoundException(key);
        });

    private static Draft ReadDraft(NpgsqlDataReader reader, DefinitionKey key) =>
        new(key, reader.GetInt32(0), reader.GetString(1), reader.GetGuid(2),
            reader.GetFieldValue<DateTimeOffset>(3));

    // Only reachable if a row was written outside this module: the enum is the list.
    private static DefinitionKind Parse(string value) =>
        DefinitionKinds.TryParse(value, out var kind)
            ? kind
            : throw new InvalidOperationException($"\"{value}\" is not a DefinitionKind.");
}
