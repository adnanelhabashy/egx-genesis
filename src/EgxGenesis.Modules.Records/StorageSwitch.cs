using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EgxGenesis.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Records;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StorageSwitchState { Requested, Approved, Backfilling, DualWrite, CutOver, Done }

public sealed record StorageSwitchStatus(
    Guid ApplicationId, string Entity, StorageSwitchState State,
    Guid? RequestedBy, Guid? ApprovedBy, DateTimeOffset? StartedAt,
    DateTimeOffset? CutOverAt, DateTimeOffset? FinishedAt);

public sealed record StorageSwitchDdlRequest(Guid ApplicationId, string Entity, int DataModelVersion, string Definition);

public sealed record StorageSwitchDdlResult(bool Success, string? Error = null);

public sealed class StorageSwitchException(string code, string message, int statusCode = 409)
    : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

/// <summary>#503: until the Managed Table follows a new Data Model Version (#518), storing one for
/// an Entity whose switch has started would break its reads and writes, so it is refused.</summary>
public sealed class StorageSwitchStartedException(string entity)
    : Exception($"The Storage Mode switch of Entity \"{entity}\" has started, so its Data Model cannot be changed "
        + "for now. Discard the changes to its Data Model, then publish again.")
{
    public string Entity { get; } = entity;
}

public interface IStorageSwitches
{
    Task<StorageSwitchStatus> RequestAsync(Guid applicationId, Guid actorId, string entity, CancellationToken cancellationToken = default);
    Task<StorageSwitchStatus> ApproveAsync(Guid applicationId, Guid actorId, string entity, CancellationToken cancellationToken = default);
    Task<StorageSwitchStatus?> GetAsync(Guid applicationId, string entity, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StorageSwitchStatus>> ListAsync(Guid applicationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>> GetMismatchedIdsAsync(Guid applicationId, string entity, CancellationToken cancellationToken = default);
    Task<StorageSwitchStatus> StartAsync(Guid applicationId, Guid actorId, string entity, CancellationToken cancellationToken = default);
    Task<StorageSwitchStatus> ResumeAsync(Guid applicationId, Guid actorId, string entity, CancellationToken cancellationToken = default);
    Task<StorageSwitchStatus> CutOverAsync(Guid applicationId, Guid actorId, string entity, CancellationToken cancellationToken = default);
}

// ADR-0009 / ADR-0015 (#100): a Reviewer requests and approves a one-way Record Store -> Managed
// Table switch; the Admin starts, resumes and cuts over. Backfill runs in idempotent 1,000-row
// batches so readers stay on the Record Store until CutOver flips the switch atomically.
public sealed class StorageSwitch(
    Func<string> connectionString,
    Func<StorageSwitchDdlRequest, CancellationToken, Task<StorageSwitchDdlResult>> createTable) : IStorageSwitches
{
    private const int BatchSize = 1000;
    private const string Columns =
        "application_id, entity, state, requested_by, approved_by, started_at, cut_over_at, finished_at";

    private string? resolved;
    private string ConnectionString() => resolved ??= connectionString();

    internal Func<int, CancellationToken, Task>? AfterBatchAsync { get; init; }

    public async Task<StorageSwitchStatus> RequestAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await BeginAsync(applicationId, actorId, cancellationToken);
        await RefuseReverseAsync(scope.Connection, scope.Transaction, applicationId, entity, cancellationToken);
        try
        {
            await using var cmd = new NpgsqlCommand(
                $"""
                INSERT INTO records.storage_switches (application_id, entity, state, requested_by)
                VALUES ($1, $2, 'Requested', $3)
                RETURNING {Columns}
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(actorId);
            var status = await ReadSingleAsync(cmd, cancellationToken);
            await AppendJournalAsync(scope.Connection, scope.Transaction, status, "requested",
                null, null, 0, null, cancellationToken);
            await AppendAuditAsync(scope.Connection, scope.Transaction, "storage_switch.requested",
                actorId, status, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
            return status;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new StorageSwitchException("switch_exists", $"A storage switch for \"{entity}\" already exists.");
        }
    }

    public async Task<StorageSwitchStatus> ApproveAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await BeginAsync(applicationId, actorId, cancellationToken);
        await RefuseReverseAsync(scope.Connection, scope.Transaction, applicationId, entity, cancellationToken);
        var current = await LockAsync(scope.Connection, scope.Transaction, applicationId, entity,
            forUpdate: true, cancellationToken)
            ?? throw new StorageSwitchException("switch_not_ready", "No storage switch has been requested.");
        if (current.State != StorageSwitchState.Requested)
            throw new StorageSwitchException("switch_not_ready", $"Switch is already {current.State}.");

        await using var cmd = new NpgsqlCommand(
            $"""
            UPDATE records.storage_switches SET state = 'Approved', approved_by = $3
            WHERE application_id = $1 AND entity = $2
            RETURNING {Columns}
            """, scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(actorId);
        var status = await ReadSingleAsync(cmd, cancellationToken);
        await AppendJournalAsync(scope.Connection, scope.Transaction, status, "approved",
            null, null, 0, null, cancellationToken);
        await AppendAuditAsync(scope.Connection, scope.Transaction, "storage_switch.approved",
            actorId, status, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return status;
    }

    public Task<StorageSwitchStatus?> GetAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT {Columns} FROM records.storage_switches WHERE application_id = $1 AND entity = $2", conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            return await ReadOptionalAsync(cmd, cancellationToken);
        });

    public Task<IReadOnlyList<StorageSwitchStatus>> ListAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT {Columns} FROM records.storage_switches WHERE application_id = $1 ORDER BY entity", conn);
            cmd.Parameters.AddWithValue(applicationId);
            var switches = new List<StorageSwitchStatus>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                switches.Add(Read(reader));
            return (IReadOnlyList<StorageSwitchStatus>)switches;
        });

    public async Task<IReadOnlyList<Guid>> GetMismatchedIdsAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT detail -> 'ids' FROM records.storage_switch_journal
                WHERE application_id = $1 AND entity = $2 AND step = 'mismatch' AND detail IS NOT NULL
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            var ids = new SortedSet<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var json = reader.GetString(0);
                if (JsonSerializer.Deserialize<string[]>(json) is { } values)
                    foreach (var value in values)
                        if (Guid.TryParse(value, out var id))
                            ids.Add(id);
            }
            return (IReadOnlyList<Guid>)ids.ToArray();
        });

    public async Task<StorageSwitchStatus> StartAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken = default)
    {
        int dataModelVersion;
        string definition;
        await using (var scope = await BeginAsync(applicationId, actorId, cancellationToken))
        {
            var current = await LockAsync(scope.Connection, scope.Transaction, applicationId, entity,
                forUpdate: false, cancellationToken)
                ?? throw new StorageSwitchException("switch_not_approved", "No storage switch has been requested.");
            if (current.State != StorageSwitchState.Approved)
                throw new StorageSwitchException("switch_not_approved", $"Switch is {current.State}, not Approved.");
            var model = await RecordsModule.LatestVersionAsync(scope.Connection, applicationId, entity,
                cancellationToken, scope.Transaction)
                ?? throw new StorageSwitchException("unknown_entity", "No published Data Model Version exists.", 404);
            if (model.Storage == ManagedTables.ManagedStorage)
                throw new StorageSwitchException("reverse_switch_not_supported",
                    "The Entity is already in Managed Table mode.", 400);
            dataModelVersion = model.Version;
            await using var cmd = new NpgsqlCommand(
                """
                SELECT definition FROM records.data_model_versions
                WHERE application_id = $1 AND entity = $2 AND version = $3
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(dataModelVersion);
            definition = (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        }

        // Never hold a database lock across the worker's DDL call (#98).
        var ddl = await createTable(new StorageSwitchDdlRequest(applicationId, entity, dataModelVersion, definition),
            cancellationToken);
        if (!ddl.Success)
            throw new StorageSwitchException("ddl_failed", ddl.Error ?? "Managed Table creation failed.", 502);

        await using (var scope = await BeginAsync(applicationId, actorId, cancellationToken))
        {
            var current = await LockAsync(scope.Connection, scope.Transaction, applicationId, entity,
                forUpdate: true, cancellationToken);
            if (current is { State: StorageSwitchState.Approved })
            {
                // A Publish may have committed between the DDL call and this lock (#503).
                if ((await RecordsModule.LatestVersionAsync(scope.Connection, applicationId, entity,
                        cancellationToken, scope.Transaction))?.Version != dataModelVersion)
                    throw new StorageSwitchException("data_model_changed",
                        "A new Data Model Version was published while the switch was starting. Start it again.");
                await using var cmd = new NpgsqlCommand(
                    $"""
                    UPDATE records.storage_switches SET state = 'Backfilling', started_at = coalesce(started_at, now())
                    WHERE application_id = $1 AND entity = $2
                    RETURNING {Columns}
                    """, scope.Connection, scope.Transaction);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(entity);
                var status = await ReadSingleAsync(cmd, cancellationToken);
                await AppendJournalAsync(scope.Connection, scope.Transaction, status, "start",
                    null, null, 0, null, cancellationToken);
                await AppendAuditAsync(scope.Connection, scope.Transaction, "storage_switch.state_changed",
                    actorId, status, cancellationToken);
                await scope.Transaction.CommitAsync(cancellationToken);
            }
            else if (current is null || current.State is not (StorageSwitchState.Backfilling or StorageSwitchState.DualWrite))
            {
                throw new StorageSwitchException("switch_not_approved", "Switch is no longer Approved.");
            }
        }

        return await RunBackfillAsync(applicationId, actorId, entity, cancellationToken);
    }

    public async Task<StorageSwitchStatus> ResumeAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(applicationId, entity, cancellationToken)
            ?? throw new StorageSwitchException("switch_not_ready", "No storage switch has been requested.");
        if (current.State is not (StorageSwitchState.Backfilling or StorageSwitchState.DualWrite))
            throw new StorageSwitchException("switch_not_ready", $"Switch is {current.State}.");
        return await RunBackfillAsync(applicationId, actorId, entity, cancellationToken);
    }

    public async Task<StorageSwitchStatus> CutOverAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await BeginAsync(applicationId, actorId, cancellationToken);
        // Every dual-write takes FOR SHARE on this row; FOR UPDATE waits for in-flight writes and
        // blocks new ones until the state flip commits.
        var current = await LockAsync(scope.Connection, scope.Transaction, applicationId, entity,
            forUpdate: true, cancellationToken)
            ?? throw new StorageSwitchException("switch_not_ready", "No storage switch has been requested.");
        if (current.State != StorageSwitchState.DualWrite)
            throw new StorageSwitchException("switch_not_ready", $"Switch is {current.State}, not DualWrite.");

        var mismatched = await CompareStoresAsync(scope.Connection, scope.Transaction, applicationId, entity,
            cancellationToken);
        if (mismatched.Count > 0)
            await AppendJournalAsync(scope.Connection, scope.Transaction, current, "mismatch",
                null, null, 0, JsonSerializer.Serialize(new { ids = mismatched }), cancellationToken);

        await using var cmd = new NpgsqlCommand(
            $"""
            UPDATE records.storage_switches
            SET state = 'Done', cut_over_at = now(), finished_at = now()
            WHERE application_id = $1 AND entity = $2
            RETURNING {Columns}
            """, scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        var status = await ReadSingleAsync(cmd, cancellationToken);
        await AppendJournalAsync(scope.Connection, scope.Transaction, status, "cut_over",
            null, null, 0, null, cancellationToken);
        await AppendAuditAsync(scope.Connection, scope.Transaction, "storage_switch.state_changed",
            actorId, status, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return status;
    }

    private async Task<StorageSwitchStatus> RunBackfillAsync(Guid applicationId, Guid actorId, string entity,
        CancellationToken cancellationToken)
    {
        int batchNo;
        Guid lastId;
        await using (var scope = await BeginAsync(applicationId, actorId, cancellationToken))
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT coalesce(max(batch_no), 0),
                       (SELECT detail ->> 'lastId' FROM records.storage_switch_journal
                        WHERE application_id = $1 AND entity = $2 AND step = 'backfill'
                        ORDER BY batch_no DESC LIMIT 1)
                FROM records.storage_switch_journal
                WHERE application_id = $1 AND entity = $2 AND step = 'backfill'
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            batchNo = reader.GetInt32(0);
            lastId = reader.IsDBNull(1) ? Guid.Empty : Guid.Parse(reader.GetString(1));
        }

        while (true)
        {
            await using var scope = await BeginAsync(applicationId, actorId, cancellationToken);
            var current = await LockAsync(scope.Connection, scope.Transaction, applicationId, entity,
                forUpdate: false, cancellationToken);
            if (current is null || current.State is not (StorageSwitchState.Backfilling or StorageSwitchState.DualWrite))
                throw new StorageSwitchException("switch_not_ready", "Switch is not backfilling.");

            var latest = await RecordsModule.LatestVersionAsync(scope.Connection, applicationId, entity,
                cancellationToken, scope.Transaction);
            var target = await RecordsModule.ManagedTargetAsync(scope.Connection, scope.Transaction,
                applicationId, entity, cancellationToken);
            if (latest is null || target is null)
                throw new StorageSwitchException("ddl_failed", "Managed Table was not provisioned.", 502);

            var batch = new List<BackfillRow>();
            await using (var read = new NpgsqlCommand(
                """
                SELECT id, data_model_version, data::text, revision, partner_owner_id
                FROM records.business_records
                WHERE application_id = $1 AND entity = $2 AND id > $3
                ORDER BY id LIMIT 1000
                """, scope.Connection, scope.Transaction))
            {
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(entity);
                read.Parameters.AddWithValue(lastId);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    batch.Add(new BackfillRow(
                        reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3),
                        reader.IsDBNull(4) ? null : reader.GetGuid(4)));
            }

            if (batch.Count == 0)
            {
                if (current.State == StorageSwitchState.Backfilling)
                {
                    await using var update = new NpgsqlCommand(
                        $"""
                        UPDATE records.storage_switches SET state = 'DualWrite'
                        WHERE application_id = $1 AND entity = $2
                        RETURNING {Columns}
                        """, scope.Connection, scope.Transaction);
                    update.Parameters.AddWithValue(applicationId);
                    update.Parameters.AddWithValue(entity);
                    var status = await ReadSingleAsync(update, cancellationToken);
                    await AppendJournalAsync(scope.Connection, scope.Transaction, status, "dual_write",
                        batchNo, null, 0, null, cancellationToken);
                    await AppendAuditAsync(scope.Connection, scope.Transaction, "storage_switch.state_changed",
                        actorId, status, cancellationToken);
                }
                await scope.Transaction.CommitAsync(cancellationToken);
                return (await GetAsync(applicationId, entity, cancellationToken))!;
            }

            lastId = batch[^1].Id;
            var columns = RecordsModule.ManagedColumns(latest.Value.Fields);
            var names = new List<string>
                { "id", "application_id", "partner_owner_id", "revision", "data_model_version" };
            names.AddRange(columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));

            var values = new List<string>();
            var quarantined = 0;
            await using var insert = new NpgsqlCommand { Connection = scope.Connection, Transaction = scope.Transaction };
            foreach (var row in batch)
            {
                using var document = JsonDocument.Parse(row.Data);
                var root = document.RootElement;
                var parameters = new List<NpgsqlParameter>
                {
                    new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.Id },
                    new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = applicationId },
                    new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.PartnerOwnerId ?? (object)DBNull.Value },
                    new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = row.Revision },
                    new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = row.DataModelVersion },
                };
                string? badField = null;
                string? badReason = null;
                foreach (var column in columns)
                {
                    try
                    {
                        if (column.Field.Required && !column.Field.Retired
                            && (!root.TryGetProperty(column.Field.Name, out var raw) || raw.ValueKind == JsonValueKind.Null))
                        {
                            badField = column.Name;
                            badReason = "Required value is missing.";
                            break;
                        }
                        var converted = RecordsModule.ManagedParameterValue(column, root);
                        if (converted is string text && column.Field.MaxLength is { } max && text.Length > max)
                        {
                            badField = column.Name;
                            badReason = $"String exceeds maxLength {max}.";
                            break;
                        }
                        parameters.Add(new NpgsqlParameter { NpgsqlDbType = RecordsModule.ManagedDbType(column.Field), Value = converted });
                    }
                    catch (Exception exception) when (exception is FormatException or InvalidOperationException
                        or ArgumentException or OverflowException)
                    {
                        badField = column.Name;
                        badReason = exception.Message;
                        break;
                    }
                }

                if (badField is not null)
                {
                    quarantined++;
                    await using var quarantine = new NpgsqlCommand(
                        """
                        INSERT INTO records.migration_quarantine
                            (application_id, entity, field, record_id, raw_value, reason)
                        VALUES ($1, $2, $3, $4, $5::jsonb, $6)
                        """, scope.Connection, scope.Transaction);
                    quarantine.Parameters.AddWithValue(applicationId);
                    quarantine.Parameters.AddWithValue(entity);
                    quarantine.Parameters.AddWithValue(badField);
                    quarantine.Parameters.AddWithValue(row.Id);
                    quarantine.Parameters.AddWithValue(row.Data);
                    quarantine.Parameters.AddWithValue(badReason!);
                    await quarantine.ExecuteNonQueryAsync(cancellationToken);
                    continue;
                }

                var start = insert.Parameters.Count;
                insert.Parameters.AddRange(parameters.ToArray());
                values.Add("(" + string.Join(", ", Enumerable.Range(start + 1, parameters.Count).Select(i => $"${i}")) + ")");
            }

            if (values.Count > 0)
            {
                insert.CommandText =
                    $"INSERT INTO {RecordsModule.QualifiedTarget(target.Value)} ({string.Join(", ", names)}) " +
                    $"VALUES {string.Join(", ", values)} ON CONFLICT (id) DO NOTHING";
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            batchNo++;
            var nextStatus = current with { State = StorageSwitchState.Backfilling };
            await AppendJournalAsync(scope.Connection, scope.Transaction, nextStatus, "backfill",
                batchNo, values.Count, quarantined,
                JsonSerializer.Serialize(new { lastId }), cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
            if (AfterBatchAsync is not null)
                await AfterBatchAsync(batchNo, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<Guid>> CompareStoresAsync(NpgsqlConnection conn,
        NpgsqlTransaction transaction, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        var target = await RecordsModule.ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        if (target is null)
            return [];
        var mismatched = new List<Guid>();
        await using (var cmd = new NpgsqlCommand(
            $"""
            SELECT id FROM (
                SELECT r.id FROM records.business_records r
                LEFT JOIN {RecordsModule.QualifiedTarget(target.Value)} m
                    ON m.id = r.id AND m.application_id = r.application_id
                WHERE r.application_id = $1 AND r.entity = $2 AND (m.id IS NULL OR r.revision <> m.revision)
                UNION
                SELECT m.id FROM {RecordsModule.QualifiedTarget(target.Value)} m
                LEFT JOIN records.business_records r ON r.id = m.id AND r.application_id = m.application_id
                WHERE m.application_id = $1 AND r.id IS NULL
            ) diff ORDER BY id
            """, conn, transaction))
        {
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                mismatched.Add(reader.GetGuid(0));
        }
        return mismatched;
    }

    internal static bool SameValues(JsonObject expected, JsonObject actual)
    {
        foreach (var (key, value) in expected)
        {
            if (!actual.TryGetPropertyValue(key, out var other)) return false;
            if (value is JsonValue left && other is JsonValue right
                && TryDecimal(left, out var leftNum) && TryDecimal(right, out var rightNum))
            {
                if (leftNum != rightNum) return false;
            }
            else if (!JsonNode.DeepEquals(value, other)) return false;
        }
        foreach (var (key, value) in actual)
            if (!expected.ContainsKey(key) && value is not null) return false;
        return true;
    }

    private static bool TryDecimal(JsonValue value, out decimal number) =>
        value.TryGetValue(out number)
        || (value.TryGetValue<string>(out var text)
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out number));

    internal static async Task<StorageSwitchState?> LockStateAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, string entity, bool forShare,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT state FROM records.storage_switches WHERE application_id = $1 AND entity = $2 " +
            (forShare ? "FOR SHARE" : ""), conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        var state = await cmd.ExecuteScalarAsync(cancellationToken);
        return state is string text ? Enum.Parse<StorageSwitchState>(text) : null;
    }

    // #503: Requested and Approved do not block; Start provisions the table from the latest Version.
    // A Draft saved back to the published fields still counts as changed at Publish; its Version has
    // the same columns, so it passes and the Application stays publishable.
    // With forShare the row stays locked, so a Start waits for this transaction and then sees its
    // new Version (StartAsync compares it before it leaves Approved).
    internal static async Task RefuseStartedAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, string entity, string content, bool forShare, CancellationToken cancellationToken)
    {
        if (await LockStateAsync(conn, transaction, applicationId, entity, forShare, cancellationToken)
            is null or StorageSwitchState.Requested or StorageSwitchState.Approved)
            return;
        await using var same = new NpgsqlCommand(
            """
            SELECT definition = $3::jsonb FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 ORDER BY version DESC LIMIT 1
            """, conn, transaction);
        same.Parameters.AddWithValue(applicationId);
        same.Parameters.AddWithValue(entity);
        same.Parameters.AddWithValue(content);
        if (await same.ExecuteScalarAsync(cancellationToken) is not true)
            throw new StorageSwitchStartedException(entity);
    }

    internal static async Task AppendMismatchAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, string entity, IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO records.storage_switch_journal (application_id, entity, step, state, detail)
            SELECT $1, $2, 'mismatch', state, $3::jsonb FROM records.storage_switches
            WHERE application_id = $1 AND entity = $2
            """, conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(new { ids = ids.Distinct().ToArray() }));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<ApplicationTransaction> BeginAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken) =>
        await ApplicationScope.BeginAsync(ConnectionString(), "egx_records", applicationId, actorId,
            PartnerScope.Internal, cancellationToken);

    private static async Task RefuseReverseAsync(NpgsqlConnection conn, NpgsqlTransaction transaction,
        Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        var model = await RecordsModule.LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction)
            ?? throw new StorageSwitchException("unknown_entity", "No published Data Model Version exists.", 404);
        if (model.Storage == ManagedTables.ManagedStorage)
            throw new StorageSwitchException("reverse_switch_not_supported",
                "The Entity is already in Managed Table mode.", 400);
    }

    private static async Task<StorageSwitchStatus?> LockAsync(NpgsqlConnection conn, NpgsqlTransaction transaction,
        Guid applicationId, string entity, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {Columns} FROM records.storage_switches WHERE application_id = $1 AND entity = $2 " +
            (forUpdate ? "FOR UPDATE" : "FOR SHARE"), conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        return await ReadOptionalAsync(cmd, cancellationToken);
    }

    private static async Task AppendJournalAsync(NpgsqlConnection conn, NpgsqlTransaction transaction,
        StorageSwitchStatus status, string step, int? batchNo, int? batched, int quarantined, string? detail,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO records.storage_switch_journal
                (application_id, entity, step, state, batch_no, batched, quarantined, detail)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb)
            """, conn, transaction);
        cmd.Parameters.AddWithValue(status.ApplicationId);
        cmd.Parameters.AddWithValue(status.Entity);
        cmd.Parameters.AddWithValue(step);
        cmd.Parameters.AddWithValue(status.State.ToString());
        cmd.Parameters.AddWithValue(batchNo ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue(batched ?? 0);
        cmd.Parameters.AddWithValue(quarantined);
        cmd.Parameters.AddWithValue(detail ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task AppendAuditAsync(NpgsqlConnection conn, NpgsqlTransaction transaction,
        string eventType, Guid actorId, StorageSwitchStatus status, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT audit.append($1, $2, $3::jsonb)", conn, transaction);
        cmd.Parameters.AddWithValue(eventType);
        cmd.Parameters.AddWithValue(actorId.ToString());
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(new
        {
            application = status.ApplicationId,
            entity = status.Entity,
            state = status.State.ToString(),
        }));
        await cmd.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<StorageSwitchStatus> ReadSingleAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("No storage switch row returned.");
        return Read(reader);
    }

    private static async Task<StorageSwitchStatus?> ReadOptionalAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static StorageSwitchStatus Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), Enum.Parse<StorageSwitchState>(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetDateTime(6),
        reader.IsDBNull(7) ? null : reader.GetDateTime(7));

    private sealed record BackfillRow(Guid Id, int DataModelVersion, string Data, int Revision, Guid? PartnerOwnerId);
}
