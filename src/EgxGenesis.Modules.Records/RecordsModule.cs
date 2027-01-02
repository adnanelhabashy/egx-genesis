using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Records;

// Records is the only module allowed to touch Business Records (ADR-0001, ADR-0047).
// Issue #63, #211: every write is validated server-side against the Data Model Version the
// active Release pins (ADR-0009, ADR-0017) and every path applies the actor's field
// permissions — unreadable fields are stripped, unwritable fields are rejected.
public interface IRecords
{
    /// <summary>Appends an Entity's Data Model Version inside the caller's Publish transaction
    /// under the same Definition Version number (#210).</summary>
    Task SaveDataModelVersionAsync(Guid applicationId, Guid actorId, string entity, int version,
        string definition, ApplicationTransaction transaction, CancellationToken cancellationToken = default);

    /// <summary>Creates a Business Record validated against the Data Model Version the caller
    /// resolved from the active Release (#211); the stored record names that Version (ADR-0009).</summary>
    /// <param name="formContent">The active Release's Form when the write came through a
    /// Form (ADR-0007): Records re-runs its Rules to drop hidden fields, recompute
    /// calculations and enforce conditional required. Null for non-Form paths.</param>
    /// <param name="releaseNo">The Release that pinned the Form (#235): Lookup values are
    /// re-checked against its pinned Lookup and Data Operation. Null uses the active Release.</param>
    Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, int dataModelVersion, string data, string? formContent = null,
        ApplicationTransaction? tx = null, CancellationToken cancellationToken = default,
        PartnerScope? partnerOverride = null, int? releaseNo = null);

    /// <summary>The Entity's Business Records with unreadable fields stripped (ADR-0047),
    /// under the Data Model Version the caller resolved from the active Release (#211).</summary>
    Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, int dataModelVersion, RecordQuery query,
        CancellationToken cancellationToken = default, ApplicationTransaction? tx = null);

    /// <summary>One Business Record of the Entity with unreadable fields stripped (ADR-0047).</summary>
    Task<RecordReadResult> GetAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, Guid id, CancellationToken cancellationToken = default,
        ApplicationTransaction? tx = null);

    /// <summary>Count, sum, avg, min or max over every row the caller may see (#101, #104),
    /// optionally grouped by one readable field (at most 200 groups).</summary>
    Task<RecordAggregateResult> AggregateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordAggregate aggregate,
        CancellationToken cancellationToken = default);

    /// <summary>Every readable field of the matching rows for CSV/XLSX export (#102), under
    /// the same permissions, Partner scope and filters as <see cref="QueryAsync"/>; refuses
    /// when more than <paramref name="limit"/> rows match.</summary>
    Task<RecordExportResult> ExportAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordQuery query, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Merges submitted fields into a Business Record after checking its revision and
    /// validating against the asking Release's Data Model Version (ADR-0009 amendment).</summary>
    /// <param name="auditPath">The path that wrote the record in the <c>record.updated</c>
    /// audit row: "api", "form", "endpoint" or "workflow" (#249).</param>
    /// <param name="releaseNo">The Release that pinned the Form (#235): Lookup values are
    /// re-checked against its pinned Lookup and Data Operation. Null uses the active Release.</param>
    Task<RecordWriteResult> UpdateAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, Guid id, int revision, string data, int dataModelVersion,
        string? formContent = null, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default, string auditPath = "api", int? releaseNo = null);

    /// <summary>T23 (email approval, ADR-0061): verifies the ticket's immutable Attachment
    /// source and Record field binding under the Record's advisory lock, which also serializes
    /// ordinary Record Attachment updates. With a caller transaction the lock lives to commit.</summary>
    Task<RecordSourceOutcome> CheckEmailApprovalSourceAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid recordId, string field,
        Guid attachmentId, string sourceSha256, string documentId, string fileId,
        string versionId, TaskAttachmentPin pin, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default);

    /// <summary>The field definitions of the Entity's latest published Data Model Version,
    /// or null when the Entity has none (the Form Publish binding check, issue #69, #70).</summary>
    Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default);

    /// <summary>Raw JSON of the Entity's latest Data Model Version, or null (ADR-0018).
    /// Publish compares a Draft to this row, not to the active Release pin.</summary>
    Task<string?> GetLatestDefinitionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default);

    /// <summary>Throws <see cref="StorageSwitchStartedException"/> when the Entity's Storage Mode
    /// switch has started and the content differs from its latest Version (#503). The pre-Publish pass asks before Elsa or DDL runs;
    /// <see cref="SaveDataModelVersionAsync"/> asks again under the row lock.</summary>
    Task RefuseStartedSwitchAsync(Guid applicationId, string entity, string content,
        CancellationToken cancellationToken = default);

    /// <summary>The Partner Owner of a Business Record (null for an internal record), so
    /// Workflows can snapshot it onto the Human Task without touching business tables (#77).</summary>
    Task<Guid?> GetPartnerOwnerAsync(Guid applicationId, Guid recordId,
        CancellationToken cancellationToken = default);
}

public sealed record DataModelField(
    string Name, string Type, bool Required,
    decimal? Min, decimal? Max, int? MinLength, int? MaxLength, string? Format,
    int? Precision = null, int? Scale = null, string? RequiredLanguages = null,
    int? MinRows = null, int? MaxRows = null, IReadOnlyList<DataModelField>? Fields = null,
    bool Retired = false, string? CopyFrom = null);

public enum RecordOutcome
{
    Ok,
    /// <summary>No published Data Model Version exists for the Entity.</summary>
    UnknownEntity,
    /// <summary>The actor holds no permission for the operation, or wrote unwritable fields.</summary>
    Denied,
    /// <summary>The payload violates the Data Model Version's constraints.</summary>
    Invalid,
    /// <summary>No record with that id exists in this Application for the Entity.</summary>
    NotFound,
    /// <summary>The record changed since the caller read it.</summary>
    StaleRevision,
    /// <summary>The caller sent the reserved partner_owner_id column in the payload.</summary>
    PartnerOwnerNotSettable,
    /// <summary>The matching rows exceed the export cap (#102).</summary>
    TooMany,
}

public sealed record RecordExportResult(RecordOutcome Outcome,
    IReadOnlyList<BusinessRecord>? Records = null, IReadOnlyList<string>? Fields = null,
    string? UnreadableField = null, string? Error = null);

public sealed record RecordError(string Field, string Message);

public enum LookupCheck { Found, Missing, Unavailable }

/// <summary>Re-checks one submitted Lookup value against a fresh Data Operation call (#235).
/// Implemented by the Api host so Records never reads Applications or a Data Source itself.</summary>
public interface ILookupValidator
{
    Task<LookupCheck> ValidateAsync(Guid applicationId, int? releaseNo, string lookupKey, string value,
        JsonObject filteredSubmission, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default);
}

public sealed record RecordWriteResult(
    RecordOutcome Outcome,
    Guid? Id = null,
    int? DataModelVersion = null,
    IReadOnlyList<RecordError>? Errors = null,
    IReadOnlyList<string>? UnwritableFields = null,
    BusinessRecord? Record = null,
    int? CurrentRevision = null);

public sealed record BusinessRecord(Guid Id, int DataModelVersion, JsonObject Data, int Revision);

public sealed record RecordReadResult(RecordOutcome Outcome, BusinessRecord? Record = null);

public enum RecordSourceOutcome { Ok, SourceChanged, Unavailable }

// Runs as egx_records under the target Application's scope (001_shared_tables.sql). Access
// evaluates permissions (ADR-0047); the connection string is read lazily so composing the
// host never requires database configuration.
internal sealed class RecordsModule(Func<string> connectionString, IAccess access, IPartnerScope partnerScope,
    ILookupValidator? lookupValidator = null, Func<IAttachments?>? attachments = null) : IRecords
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task SaveDataModelVersionAsync(Guid applicationId, Guid actorId, string entity, int version,
        string definition, ApplicationTransaction transaction, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity))
            throw new ArgumentException("An Entity needs a name.", nameof(entity));
        var fields = DataModelDefinition.Parse(definition);
        ManagedTables.ValidateIdentifiers(entity, fields);
        var storage = DataModelDefinition.StorageMode(definition);
        if (storage == ManagedTables.ManagedStorage)
            ManagedTables.ValidateManagedTypes(fields);
        transaction.SetRole("egx_records");
        // The pre-Publish pass collects every error; this is the append that cannot skip it.
        string? table = null;
        IReadOnlyList<PlanStep>? plan = null;
        await StorageSwitch.RefuseStartedAsync(transaction.Connection, transaction.Transaction, applicationId,
            entity, definition, forShare: true, cancellationToken);
        var previous = await LatestDefinitionJsonAsync(transaction.Connection, applicationId, entity,
            cancellationToken, transaction.Transaction);
        if (previous is not null)
        {
            if (DataModelDefinition.StorageMode(previous) != storage)
                throw new ArgumentException($"Storage Mode cannot change for Entity \"{entity}\" (only #100).");
            var errors = DataModelChanges.Validate(previous, definition);
            if (errors.Count > 0)
                throw new InvalidDataModelChangeException(errors);
            // egx_records has no grant on applications.applications; the worker resolves the
            // slug from the registry. Here records.managed_tables already names the live table.
            table = storage == ManagedTables.ManagedStorage
                ? await ManagedTableNameAsync(transaction.Connection, applicationId, entity,
                    transaction.Transaction, cancellationToken) ?? $"app_pending.{entity}"
                : "records.business_records";
            plan = MigrationPlanner.Plan(table, previous, definition);
        }
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
            VALUES ($1, $2, $3, $4::jsonb, $5)
            """, transaction.Connection, transaction.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(version);
        cmd.Parameters.AddWithValue(definition);
        cmd.Parameters.AddWithValue(actorId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (plan is not null)
        {
            for (var step = 0; step < plan.Count; step++)
                if (plan[step].Copy is { } copy)
                    await MigrationPlanner.ExecuteCopyLoopAsync(transaction.Connection, applicationId, entity,
                        version, step, plan[step].Sql, table!, copy, cancellationToken, transaction.Transaction);
        }
    }

    public async Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, string data,
        string? formContent = null, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default, PartnerScope? partnerOverride = null,
        int? releaseNo = null)
    {
        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(data);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Invalid(new RecordError("$", "The record is not valid JSON."));
        }
        if (payload.ValueKind != JsonValueKind.Object)
            return Invalid(new RecordError("$", "A Business Record is a JSON object."));

        // Deny by default (ADR-0047), before any validation detail could leak.
        if (!await access.CanAsync(applicationId, actorId, groups, "create", entity, cancellationToken))
            return new RecordWriteResult(RecordOutcome.Denied);
        if (RecordPartnerScope.HasCallerPartnerOwner(payload))
            return new RecordWriteResult(RecordOutcome.PartnerOwnerNotSettable);

        var partner = partnerOverride
            ?? await partnerScope.ResolveAsync(applicationId, actorId, groups ?? [], cancellationToken);
        if (tx is not null)
        {
            // The caller's transaction may start as another module's role (#178: the start row
            // and the record commit together).
            tx.SetRole("egx_records");
            return await CreateInTransactionAsync(tx.Connection, tx.Transaction, applicationId, actorId,
                groups, entity, dataModelVersion, formContent, payload, partner, releaseNo, cancellationToken);
        }
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            conn => CreateInTransactionAsync(conn, null, applicationId, actorId, groups, entity,
                dataModelVersion, formContent, payload, partner, releaseNo, cancellationToken), groups);
    }

    private async Task<RecordWriteResult> CreateInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, string? formContent,
        JsonElement payload, PartnerScope partner, int? releaseNo, CancellationToken cancellationToken)
    {
        var versionModel = await VersionModelAsync(conn, transaction, applicationId, entity, dataModelVersion,
            cancellationToken);
        if (versionModel is null)
            return new RecordWriteResult(RecordOutcome.UnknownEntity);
        var (fields, storage) = versionModel.Value;
        JsonObject? filteredSubmission = null;

        // ADR-0007: a Form submission is re-evaluated here. Hidden fields were cleared
        // in the browser, but a crafted request may still carry them; they are not part
        // of the record. Calculations are recomputed, never trusted from the client.
        // Only the active Form bound to this Entity applies; another Entity's Form must
        // never filter this payload.
        if (formContent is not null
            && string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
        {
            var rules = FormRules.Apply(formContent, JsonNode.Parse(payload.GetRawText())!.AsObject());
            if (rules.Errors.Count > 0)
                return Invalid(rules.Errors.Select(error => new RecordError(error.Field, error.Message)).ToArray());

            var formErrors = FormioValidation.ValidateSubmission(formContent, rules.Data);
            if (formErrors.Count > 0)
                return Invalid(formErrors.Select(e => new RecordError(e.Key, e.Rule)).ToArray());

            // A Form.io day component submits dd/MM/yyyy (or MM/dd/yyyy); the Data Model
            // stores the calendar date as YYYY-MM-DD.
            FormioValidation.CanonicalizeDayValues(formContent, rules.Data);
            FormioValidation.DropButtonValues(formContent, rules.Data);
            filteredSubmission = rules.Data;
            using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
            payload = filtered.RootElement.Clone();
        }

        payload = WithoutEmptyAttachments(fields, payload);

        // Entity-level create never opens a field: every written field needs its own
        // write grant, and one unwritable field rejects the whole record.
        var unwritable = new List<string>();
        foreach (var property in payload.EnumerateObject())
        {
            var field = fields.FirstOrDefault(candidate => candidate.Name == property.Name);
            if (field is null) continue;
            if (!await access.CanAsync(applicationId, actorId, groups, "write",
                    $"{entity}.{property.Name}", cancellationToken))
            {
                unwritable.Add(property.Name);
                continue;
            }
            if (field.Type == "list" && property.Value.ValueKind == JsonValueKind.Array)
                await CheckUnwritableSubsAsync(applicationId, actorId, groups, entity, field,
                    property.Value, storedRows: null, unwritable, cancellationToken);
        }
        if (unwritable.Count > 0)
            return new RecordWriteResult(RecordOutcome.Denied, UnwritableFields: unwritable);

        var errors = Validate(fields, payload);
        if (errors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: errors);

        // #235: a submitted Lookup key is re-checked against the Release's pinned Data
        // Operation, never the display cache; the key is stored, the label is never trusted.
        var lookupErrors = await LookupErrorsAsync(applicationId, actorId, groups, entity, formContent,
            filteredSubmission, releaseNo, cancellationToken);
        if (lookupErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: lookupErrors);

        // #79: an Attachment id in an attachment-typed field binds only a Clean, unbound
        // Attachment of the same Application, Partner and field, uploaded by the caller or
        // the task assignee. The rows are locked before the record is written.
        var bindings = AttachmentBinding.Values(fields, payload);
        var bindErrors = await AttachmentBinding.LockAsync(conn, transaction, applicationId, actorId,
            bindings, partner, recordId: null, taskAssigneeId: null, cancellationToken);
        if (bindErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: bindErrors);

        // Dates and decimals are stored as canonical text (ADR-0007): datetime in UTC,
        // decimal as the plain decimal it was sent as.
        var canonical = Canonicalize(fields, payload);
        var id = Guid.NewGuid();
        var switchState = await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity, forShare: true, cancellationToken);
        if (switchState == StorageSwitchState.Done || (switchState is null && storage == ManagedTables.ManagedStorage))
        {
            var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
            if (target is null)
                return new RecordWriteResult(RecordOutcome.UnknownEntity);
            var latest = switchState == StorageSwitchState.Done
                ? await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction)
                : null;
            await InsertManagedAsync(conn, transaction, target.Value, latest?.Fields ?? fields, id, applicationId,
                dataModelVersion, canonical, partner.PartnerId, cancellationToken);
        }
        else
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO records.business_records (id, application_id, entity, data_model_version, data, partner_owner_id)
                VALUES ($1, $2, $3, $4, $5::jsonb, $6)
                """,
                conn, transaction);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(dataModelVersion);
            cmd.Parameters.AddWithValue(canonical.ToJsonString());
            cmd.Parameters.AddWithValue(partner.PartnerId is { } owner ? owner : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            if (switchState is StorageSwitchState.Backfilling or StorageSwitchState.DualWrite or StorageSwitchState.CutOver)
            {
                var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
                if (target is null)
                    return new RecordWriteResult(RecordOutcome.UnknownEntity);
                var latest = await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction);
                await InsertManagedAsync(conn, transaction, target.Value, latest?.Fields ?? fields, id, applicationId,
                    dataModelVersion, canonical, partner.PartnerId, cancellationToken);
            }
        }
        await AttachmentBinding.BindAsync(conn, transaction, applicationId, id, bindings, cancellationToken);
        return new RecordWriteResult(RecordOutcome.Ok, id, dataModelVersion);
    }

    public async Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, RecordQuery query,
        CancellationToken cancellationToken = default, ApplicationTransaction? tx = null)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordQueryResult(RecordOutcome.Denied);

        if (tx is not null)
        {
            tx.SetRole("egx_records");
            return await QueryInTransactionAsync(tx.Connection, tx.Transaction, applicationId, actorId,
                groups, entity, dataModelVersion, query, cancellationToken);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => QueryInTransactionAsync(conn, null, applicationId, actorId, groups, entity,
                dataModelVersion, query, cancellationToken));
    }

    private async Task<RecordQueryResult> QueryInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, RecordQuery query,
        CancellationToken cancellationToken)
    {
        var versionModel = await VersionModelAsync(conn, transaction, applicationId, entity, dataModelVersion,
            cancellationToken);
        if (versionModel is null)
            return new RecordQueryResult(RecordOutcome.UnknownEntity);
        var (fields, storage) = versionModel.Value;
        var (visible, visibleSubs) = await VisibleFieldsAsync(applicationId, actorId, groups, entity, fields,
            cancellationToken);

        if (storage == ManagedTables.ManagedStorage
            || await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity, forShare: false, cancellationToken)
                == StorageSwitchState.Done)
            return await QueryManagedAsync(conn, transaction, applicationId, entity, fields, visible,
                query, cancellationToken);

        var built = RecordQueryBuilder.Build(fields, visible, query, storage,
            "records.business_records", applicationId, entity);
        if (built.Error is not null)
            return built.Error;
        var records = new List<BusinessRecord>();
        long total = 0;
        await using (var cmd = new NpgsqlCommand(built.Sql!.Sql, conn, transaction))
        {
            foreach (var parameter in built.Sql.Parameters)
                cmd.Parameters.Add(parameter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt64(4);
                var data = JsonNode.Parse(reader.GetString(2))!.AsObject();
                var stripped = new JsonObject();
                foreach (var (key, value) in data.ToList())
                    if (visible.Contains(key))
                        stripped[key] = StripSubs(value, visibleSubs.TryGetValue(key, out var subs) ? subs : null);
                records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped, reader.GetInt32(3)));
            }
        }
        if (records.Count == 0 && query.Skip > 0)
        {
            // count(*) OVER() has no row to read when OFFSET skips the whole result set.
            var count = RecordQueryBuilder.BuildCount(fields, visible, query, storage,
                "records.business_records", applicationId, entity);
            if (count.Error is not null)
                return count.Error;
            await using var countCommand = new NpgsqlCommand(count.Sql!.Sql, conn, transaction);
            foreach (var parameter in count.Sql.Parameters)
                countCommand.Parameters.Add(parameter);
            total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken))!;
        }
        return new RecordQueryResult(RecordOutcome.Ok, records, total);
    }

    // ADR-0047: a field the actor holds no read grant for never leaves Records.
    // shortcut: one permission round trip per model field; batch CanAsync when a
    // wide Entity makes it measurable.
    private async Task<(HashSet<string> Visible, Dictionary<string, HashSet<string>> VisibleSubs)> VisibleFieldsAsync(
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string entity,
        IReadOnlyList<DataModelField> fields, CancellationToken cancellationToken)
    {
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var visibleSubs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!await access.CanReadFieldAsync(applicationId, actorId, groups, entity, field.Name, cancellationToken))
                continue;
            visible.Add(field.Name);
            if (field.Fields is { } subs)
            {
                var subsVisible = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sub in subs)
                    if (await access.CanAsync(applicationId, actorId, groups, "read",
                            $"{entity}.{field.Name}.{sub.Name}", cancellationToken))
                        subsVisible.Add(sub.Name);
                visibleSubs[field.Name] = subsVisible;
            }
        }
        return (visible, visibleSubs);
    }

    public async Task<RecordExportResult> ExportAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordQuery query, int limit,
        CancellationToken cancellationToken = default)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordExportResult(RecordOutcome.Denied);
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => ExportInTransactionAsync(conn, null, applicationId, actorId, groups, entity, query,
                limit, cancellationToken));
    }

    private async Task<RecordExportResult> ExportInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordQuery query, int limit,
        CancellationToken cancellationToken)
    {
        var versionModel = await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction);
        if (versionModel is null)
            return new RecordExportResult(RecordOutcome.UnknownEntity);
        var (_, fields, storage) = versionModel.Value;
        var (visible, visibleSubs) = await VisibleFieldsAsync(applicationId, actorId, groups, entity, fields,
            cancellationToken);
        var fieldNames = fields.Where(field => visible.Contains(field.Name)).Select(field => field.Name).ToArray();

        var switchState = await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity,
            forShare: false, cancellationToken);
        var managed = storage == ManagedTables.ManagedStorage || switchState == StorageSwitchState.Done;
        string targetSql;
        if (managed)
        {
            var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
            if (target is null)
                return new RecordExportResult(RecordOutcome.UnknownEntity);
            targetSql = QualifiedTarget(target.Value);
            storage = ManagedTables.ManagedStorage;
        }
        else
        {
            targetSql = "records.business_records";
        }

        var built = RecordQueryBuilder.BuildExport(fields, visible, query, limit, storage, targetSql,
            applicationId, managed ? null : entity);
        if (built.Error is not null)
            return new RecordExportResult(RecordOutcome.Invalid, Error: built.Error.Error,
                UnreadableField: built.Error.ErrorField);

        var records = new List<BusinessRecord>();
        await using (var cmd = new NpgsqlCommand(built.Sql!.Sql, conn, transaction))
        {
            foreach (var parameter in built.Sql.Parameters)
                cmd.Parameters.Add(parameter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (managed)
                {
                    var data = ReadManagedData(fields, reader, 3);
                    var stripped = new JsonObject();
                    foreach (var (key, value) in data.ToList())
                        if (visible.Contains(key))
                            stripped[key] = value?.DeepClone();
                    records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped,
                        reader.GetInt32(2)));
                }
                else
                {
                    var data = JsonNode.Parse(reader.GetString(2))!.AsObject();
                    var stripped = new JsonObject();
                    foreach (var (key, value) in data.ToList())
                        if (visible.Contains(key))
                            stripped[key] = StripSubs(value,
                                visibleSubs.TryGetValue(key, out var subs) ? subs : null);
                    records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped,
                        reader.GetInt32(3)));
                }
                if (records.Count > limit)
                    return new RecordExportResult(RecordOutcome.TooMany);
            }
        }
        return new RecordExportResult(RecordOutcome.Ok, records, fieldNames);
    }

    public async Task<RecordAggregateResult> AggregateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordAggregate aggregate,
        CancellationToken cancellationToken = default)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordAggregateResult(RecordOutcome.Denied);
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => AggregateInTransactionAsync(conn, null, applicationId, actorId, groups, entity,
                aggregate, cancellationToken));
    }

    private async Task<RecordAggregateResult> AggregateInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, RecordAggregate aggregate,
        CancellationToken cancellationToken)
    {
        var versionModel = await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction);
        if (versionModel is null)
            return new RecordAggregateResult(RecordOutcome.UnknownEntity);
        var (_, fields, storage) = versionModel.Value;
        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
            if (await access.CanReadFieldAsync(applicationId, actorId, groups, entity, field.Name, cancellationToken))
                visible.Add(field.Name);

        string targetSql;
        var switchState = await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity, forShare: false, cancellationToken);
        if (storage == ManagedTables.ManagedStorage || switchState == StorageSwitchState.Done)
        {
            var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
            if (target is null)
                return new RecordAggregateResult(RecordOutcome.UnknownEntity);
            targetSql = QualifiedTarget(target.Value);
            storage = ManagedTables.ManagedStorage;
        }
        else
        {
            targetSql = "records.business_records";
        }
        var built = RecordQueryBuilder.BuildAggregate(fields, visible, aggregate, storage, targetSql,
            applicationId, storage == ManagedTables.ManagedStorage ? null : entity);
        if (built.Error is not null)
            return built.Error;
        var rows = new List<RecordAggregateRow>();
        await using var cmd = new NpgsqlCommand(built.Sql!.Sql, conn, transaction);
        foreach (var parameter in built.Sql.Parameters)
            cmd.Parameters.Add(parameter);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new RecordAggregateRow(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetDecimal(1)));
        return new RecordAggregateResult(RecordOutcome.Ok, rows);
    }

    private static JsonNode? StripSubs(JsonNode? value, HashSet<string>? readableSubs)
    {
        if (readableSubs is null || value is not JsonArray rows)
            return value?.DeepClone();
        var copy = new JsonArray();
        foreach (var row in rows)
        {
            if (row is not JsonObject rowObj)
            {
                copy.Add(row?.DeepClone());
                continue;
            }
            var clean = new JsonObject();
            foreach (var (subKey, subValue) in rowObj.ToList())
                if (subKey == "_rowId" || readableSubs.Contains(subKey))
                    clean[subKey] = subValue?.DeepClone();
            copy.Add(clean);
        }
        return copy;
    }

    public async Task<RecordReadResult> GetAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid id, CancellationToken cancellationToken = default,
        ApplicationTransaction? tx = null)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordReadResult(RecordOutcome.Denied);

        if (tx is not null)
        {
            tx.SetRole("egx_records");
            return await GetInTransactionAsync(tx.Connection, tx.Transaction, applicationId, actorId,
                groups, entity, id, cancellationToken);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => GetInTransactionAsync(conn, null, applicationId, actorId, groups, entity, id,
                cancellationToken));
    }

    private async Task<RecordReadResult> GetInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid id, CancellationToken cancellationToken)
    {
        var switchState = await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity, forShare: false, cancellationToken);
        if (await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction) is { } latest
            && (switchState == StorageSwitchState.Done
                || (switchState is null && latest.Storage == ManagedTables.ManagedStorage)))
            return await GetManagedAsync(conn, transaction, applicationId, actorId, groups, entity, id,
                latest.Fields, cancellationToken);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, data_model_version, data, revision FROM records.business_records
            WHERE id = $1 AND entity = $2
            """, conn, transaction);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(entity);
        Guid recordId;
        int dataModelVersion, revision;
        string rawData;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new RecordReadResult(RecordOutcome.NotFound);
            recordId = reader.GetGuid(0);
            dataModelVersion = reader.GetInt32(1);
            rawData = reader.GetString(2);
            revision = reader.GetInt32(3);
        }

        var fields = await VersionFieldsAsync(conn, applicationId, entity, dataModelVersion,
            cancellationToken, transaction);
        var data = JsonNode.Parse(rawData)!.AsObject();
        var stripped = new JsonObject();
        foreach (var (key, value) in data.ToList())
        {
            if (!await access.CanReadFieldAsync(applicationId, actorId, groups, entity, key, cancellationToken))
                continue;
            var subs = fields?.FirstOrDefault(field => field.Name == key)?.Fields;
            stripped[key] = await StripSubsAsync(subs, value, applicationId, actorId, groups,
                $"{entity}.{key}", cancellationToken);
        }
        var record = new BusinessRecord(recordId, dataModelVersion, stripped, revision);
        return new RecordReadResult(RecordOutcome.Ok, record);
    }

    private async Task<JsonNode?> StripSubsAsync(IReadOnlyList<DataModelField>? subs, JsonNode? value,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string resource,
        CancellationToken cancellationToken)
    {
        if (subs is null || value is not JsonArray rows)
            return value?.DeepClone();
        var readable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sub in subs)
            if (await access.CanAsync(applicationId, actorId, groups, "read", $"{resource}.{sub.Name}", cancellationToken))
                readable.Add(sub.Name);
        return StripSubs(value, readable);
    }

    public async Task<RecordWriteResult> UpdateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid id, int revision, string data,
        int dataModelVersion, string? formContent = null, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default, string auditPath = "api", int? releaseNo = null)
    {
        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(data);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Invalid(new RecordError("$", "The record is not valid JSON."));
        }
        if (payload.ValueKind != JsonValueKind.Object)
            return Invalid(new RecordError("$", "A Business Record is a JSON object."));

        if (RecordPartnerScope.HasCallerPartnerOwner(payload))
            return new RecordWriteResult(RecordOutcome.PartnerOwnerNotSettable);

        if (tx is not null)
        {
            tx.SetRole("egx_records");
            return await UpdateInTransactionAsync(tx.Connection, tx.Transaction, applicationId, actorId,
                groups, entity, id, revision, payload, dataModelVersion, formContent, auditPath,
                releaseNo, cancellationToken);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => UpdateInTransactionAsync(conn, null, applicationId, actorId,
                groups, entity, id, revision, payload, dataModelVersion, formContent, auditPath,
                releaseNo, cancellationToken));
    }

    public async Task<RecordSourceOutcome> CheckEmailApprovalSourceAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid recordId, string field,
        Guid attachmentId, string sourceSha256, string documentId, string fileId,
        string versionId, TaskAttachmentPin pin, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        async Task<RecordSourceOutcome> Check(NpgsqlConnection conn, NpgsqlTransaction? transaction)
        {
            await LockRecordAsync(conn, transaction, applicationId, entity, recordId, cancellationToken);
            var current = await GetInTransactionAsync(conn, transaction, applicationId, actorId, groups,
                entity, recordId, cancellationToken);
            if (current.Outcome != RecordOutcome.Ok || current.Record is null)
                return RecordSourceOutcome.SourceChanged;
            if (!TryAttachmentId(current.Record.Data, field, out var currentAttachment)
                || currentAttachment != attachmentId)
                return RecordSourceOutcome.SourceChanged;
            var source = await Attachments().SourcePinAsync(applicationId, actorId, groups, attachmentId,
                cancellationToken, pin);
            if (source.Outcome == AttachmentOutcome.Unavailable) return RecordSourceOutcome.Unavailable;
            if (source.Outcome != AttachmentOutcome.Ok || source.Sha256 != sourceSha256
                || source.DocumentId != documentId || source.FileId != fileId
                || source.VersionId != versionId)
                return RecordSourceOutcome.SourceChanged;
            return RecordSourceOutcome.Ok;
        }
        if (tx is not null)
        {
            tx.SetRole("egx_records");
            return await Check(tx.Connection, tx.Transaction);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId,
            groups, (conn, _) => Check(conn, null), cancellationToken);
    }

    private IAttachments Attachments() => attachments?.Invoke() ?? throw new InvalidOperationException(
        "The Records module's Attachments are required for an email approval source check.");

    // Serializes Email Approval source checks with ordinary Record Attachment updates; the
    // transaction-scoped lock is taken by both under the same key and namespace.
    internal static async Task LockRecordAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, string entity, Guid recordId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(245, hashtext($1))", conn, transaction);
        cmd.Parameters.AddWithValue($"{applicationId:N}:{entity}:{recordId:N}");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool TryAttachmentId(JsonObject data, string field, out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        return data.TryGetPropertyValue(field, out var node) && node is JsonValue value
            && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out attachmentId);
    }

    private async Task<RecordWriteResult> UpdateInTransactionAsync(
        NpgsqlConnection conn, NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid id, int revision, JsonElement payload,
        int dataModelVersion, string? formContent, string auditPath, int? releaseNo,
        CancellationToken cancellationToken)
    {
        JsonObject? filteredSubmission = null;
        await LockRecordAsync(conn, transaction, applicationId, entity, id, cancellationToken);
        var switchState = await StorageSwitch.LockStateAsync(conn, transaction, applicationId, entity, forShare: true, cancellationToken);
        if (await VersionModelAsync(conn, transaction, applicationId, entity, dataModelVersion,
                cancellationToken) is { } versionModel
            && (switchState == StorageSwitchState.Done
                || (switchState is null && versionModel.Storage == ManagedTables.ManagedStorage)))
            return await UpdateManagedAsync(conn, transaction, applicationId, actorId, groups, entity, id,
                revision, payload, dataModelVersion, versionModel.Fields, formContent, auditPath,
                releaseNo, cancellationToken);

        await using var select = new NpgsqlCommand(
            """
            SELECT data, revision, partner_owner_id FROM records.business_records
            WHERE id = $1 AND entity = $2
            """, conn, transaction);
        select.Parameters.AddWithValue(id);
        select.Parameters.AddWithValue(entity);
        JsonObject stored;
        int storedRevision;
        Guid? recordPartner;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new RecordWriteResult(RecordOutcome.NotFound);
            stored = JsonNode.Parse(reader.GetString(0))!.AsObject();
            storedRevision = reader.GetInt32(1);
            recordPartner = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        }

        if (storedRevision != revision)
            return new RecordWriteResult(RecordOutcome.StaleRevision, CurrentRevision: storedRevision);

        await using var modelCmd = new NpgsqlCommand(
            """
            SELECT version, definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 AND version = $3
            """, conn, transaction);
        modelCmd.Parameters.AddWithValue(applicationId);
        modelCmd.Parameters.AddWithValue(entity);
        modelCmd.Parameters.AddWithValue(dataModelVersion);
        (int Version, IReadOnlyList<DataModelField> Fields) model;
        await using (var reader = await modelCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new RecordWriteResult(RecordOutcome.UnknownEntity);
            model = (reader.GetInt32(0), DataModelDefinition.Parse(reader.GetString(1)));
        }

        var completedCells = new HashSet<string>(StringComparer.Ordinal);
        if (formContent is not null
            && string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
        {
            var rules = FormRules.Apply(formContent, JsonNode.Parse(payload.GetRawText())!.AsObject());
            if (rules.Errors.Count > 0)
                return Invalid(rules.Errors.Select(error => new RecordError(error.Field, error.Message)).ToArray());
            completedCells = CompleteListRows(model.Fields, stored, rules.Data);

            var formCheckData = stored.DeepClone().AsObject();
            foreach (var item in rules.Data)
                formCheckData[item.Key] = item.Value?.DeepClone();
            var formErrors = FormioValidation.ValidateSubmission(formContent, formCheckData);
            if (formErrors.Count > 0)
                return Invalid(formErrors.Select(error => new RecordError(error.Key, error.Rule)).ToArray());

            FormioValidation.CanonicalizeDayValues(formContent, rules.Data);
            FormioValidation.DropButtonValues(formContent, rules.Data);
            filteredSubmission = rules.Data;
            using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
            payload = filtered.RootElement.Clone();
        }
        else
        {
            var submitted = JsonNode.Parse(payload.GetRawText())!.AsObject();
            completedCells = CompleteListRows(model.Fields, stored, submitted);
            using var completed = JsonDocument.Parse(submitted.ToJsonString());
            payload = completed.RootElement.Clone();
        }

        payload = WithoutEmptyAttachments(model.Fields, payload, stored);

        var unwritable = new List<string>();
        foreach (var property in payload.EnumerateObject())
        {
            var field = model.Fields.FirstOrDefault(candidate => candidate.Name == property.Name);
            if (field is null) continue;
            // An unchanged value resent on update is not a write (ADR-0047).
            if (JsonNode.DeepEquals(stored[property.Name], CanonicalValue(field, property.Value)))
                continue;
            if (!await access.CanAsync(applicationId, actorId, groups, "write",
                    $"{entity}.{property.Name}", cancellationToken))
            {
                unwritable.Add(property.Name);
                continue;
            }
            if (field.Type == "list" && property.Value.ValueKind == JsonValueKind.Array)
                await CheckUnwritableSubsAsync(applicationId, actorId, groups, entity, field,
                    property.Value, stored[property.Name] as JsonArray, unwritable, cancellationToken,
                    completedCells);
        }
        if (unwritable.Count > 0)
            return new RecordWriteResult(RecordOutcome.Denied, UnwritableFields: unwritable);

        var merged = stored.DeepClone().AsObject();
        foreach (var property in payload.EnumerateObject())
            merged[property.Name] = CanonicalValue(
                model.Fields.FirstOrDefault(field => field.Name == property.Name), property.Value);

        var errors = Validate(model.Fields, payload, merged, stored);
        if (errors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: errors);

        var lookupErrors = await LookupErrorsAsync(applicationId, actorId, groups, entity, formContent,
            filteredSubmission, releaseNo, cancellationToken);
        if (lookupErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: lookupErrors);

        // #79: the Attachment must already belong to this record (or to none yet).
        var bindings = AttachmentBinding.Values(model.Fields, payload);
        var recordScope = new PartnerScope(recordPartner is null ? "internal" : "partner", recordPartner);
        var bindErrors = await AttachmentBinding.LockAsync(conn, transaction, applicationId, actorId,
            bindings, recordScope, id, taskAssigneeId: null, cancellationToken);
        if (bindErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: bindErrors);

        await using var update = new NpgsqlCommand(
            """
            UPDATE records.business_records
            SET data = $1::jsonb, revision = revision + 1, data_model_version = greatest(data_model_version, $2)
            WHERE id = $3 AND revision = $4
            RETURNING revision, data_model_version
            """, conn, transaction);
        update.Parameters.AddWithValue(merged.ToJsonString());
        update.Parameters.AddWithValue(dataModelVersion);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(revision);
        (int Revision, int Version)? updated;
        await using (var reader = await update.ExecuteReaderAsync(cancellationToken))
            updated = await reader.ReadAsync(cancellationToken)
                ? (reader.GetInt32(0), reader.GetInt32(1))
                : null;
        if (updated is not { } row)
        {
            await using var current = new NpgsqlCommand(
                "SELECT revision FROM records.business_records WHERE id = $1 AND entity = $2", conn, transaction);
            current.Parameters.AddWithValue(id);
            current.Parameters.AddWithValue(entity);
            var latest = (int)(await current.ExecuteScalarAsync(cancellationToken))!;
            return new RecordWriteResult(RecordOutcome.StaleRevision, CurrentRevision: latest);
        }
        var (newRevision, storedVersion) = row;
        await AttachmentBinding.BindAsync(conn, transaction, applicationId, id, bindings, cancellationToken);
        if (switchState is StorageSwitchState.Backfilling or StorageSwitchState.DualWrite or StorageSwitchState.CutOver)
            await DualWriteUpdateAsync(conn, transaction, applicationId, entity, id, storedRevision, stored,
                newRevision, storedVersion, merged, recordPartner, model.Fields, cancellationToken);

        // ADR-0023 / ADR-0053: the audit row commits in the same transaction, naming only
        // the fields whose values changed — never their values.
        var changed = merged.Where(pair => !JsonNode.DeepEquals(stored[pair.Key], pair.Value))
            .Select(pair => pair.Key).ToArray();
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, transaction))
            await timeout.ExecuteNonQueryAsync(cancellationToken);
        await using (var audit = new NpgsqlCommand(
            "SELECT audit.append($1, $2, $3::jsonb)", conn, transaction))
        {
            audit.Parameters.AddWithValue("record.updated");
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(JsonSerializer.Serialize(new
            {
                application = applicationId,
                entity,
                recordId = id,
                fromRevision = revision,
                toRevision = newRevision,
                fields = changed,
                path = auditPath,
            }));
            await audit.ExecuteScalarAsync(cancellationToken);
        }

        var record = new BusinessRecord(id, storedVersion, merged, newRevision);
        return new RecordWriteResult(RecordOutcome.Ok, id, storedVersion, Record: record);
    }

    private static async Task DualWriteUpdateAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, string entity, Guid id, int storedRevision, JsonObject stored,
        int newRevision, int storedVersion, JsonObject merged, Guid? recordPartner,
        IReadOnlyList<DataModelField> versionFields, CancellationToken cancellationToken)
    {
        var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        if (target is null) return;
        var latest = await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction);
        var allFields = latest?.Fields ?? versionFields;
        var columns = ManagedColumns(allFields);
        var columnList = columns.Count == 0
            ? ""
            : ", " + string.Join(", ", columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));

        int? managedRevision = null;
        JsonObject? managedData = null;
        await using (var select = new NpgsqlCommand(
            $"SELECT revision{columnList} FROM {QualifiedTarget(target.Value)} WHERE id = $1 AND application_id = $2",
            conn, transaction))
        {
            select.Parameters.AddWithValue(id);
            select.Parameters.AddWithValue(applicationId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                managedRevision = reader.GetInt32(0);
                managedData = ReadManagedData(allFields, reader, 1);
            }
        }
        if (managedRevision is { } currentRevision
            && (currentRevision != storedRevision || !StorageSwitch.SameValues(stored, managedData!)))
            await StorageSwitch.AppendMismatchAsync(conn, transaction, applicationId, entity, [id], cancellationToken);

        // Upsert: a row the backfill has not reached yet is written now with its new revision,
        // so the later backfill INSERT ... ON CONFLICT (id) DO NOTHING keeps this newer copy.
        using var document = JsonDocument.Parse(merged.ToJsonString());
        var root = document.RootElement;
        var names = new List<string> { "id", "application_id", "partner_owner_id", "revision", "data_model_version" };
        names.AddRange(columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));
        await using var upsert = new NpgsqlCommand { Connection = conn, Transaction = transaction };
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = applicationId });
        upsert.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Uuid,
            Value = recordPartner is { } owner ? owner : DBNull.Value,
        });
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = newRevision });
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = storedVersion });
        foreach (var column in columns)
            upsert.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = ManagedDbType(column.Field),
                Value = ManagedParameterValue(column, root),
            });
        var sets = new List<string>
        {
            "partner_owner_id = EXCLUDED.partner_owner_id",
            "revision = EXCLUDED.revision",
            "data_model_version = EXCLUDED.data_model_version",
        };
        sets.AddRange(columns.Select(column =>
            $"{ManagedTables.QuoteIdentifier(column.Name)} = EXCLUDED.{ManagedTables.QuoteIdentifier(column.Name)}"));
        var placeholders = string.Join(", ", Enumerable.Range(1, upsert.Parameters.Count).Select(index => $"${index}"));
        upsert.CommandText =
            $"INSERT INTO {QualifiedTarget(target.Value)} ({string.Join(", ", names)}) VALUES ({placeholders}) " +
            $"ON CONFLICT (id) DO UPDATE SET {string.Join(", ", sets)}";
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static RecordWriteResult Invalid(params RecordError[] errors) =>
        new(RecordOutcome.Invalid, Errors: errors);

    internal sealed record ManagedColumn(DataModelField Field, string? Language, string Name);

    internal static List<ManagedColumn> ManagedColumns(IReadOnlyList<DataModelField> fields)
    {
        var columns = new List<ManagedColumn>();
        foreach (var field in fields)
        {
            if (field.Type == "localisedText")
            {
                columns.Add(new ManagedColumn(field, "ar", $"{field.Name}_ar"));
                columns.Add(new ManagedColumn(field, "en", $"{field.Name}_en"));
            }
            else if (field.Type == "attachment")
                columns.Add(new ManagedColumn(field, null, $"{field.Name}_id"));
            else
                columns.Add(new ManagedColumn(field, null, field.Name));
        }
        return columns;
    }

    internal static string QualifiedTarget((string Schema, string Table) target) =>
        $"{ManagedTables.QuoteSchemaName(target.Schema)}.{ManagedTables.QuoteIdentifier(target.Table)}";

    private static async Task<string?> ManagedTableNameAsync(NpgsqlConnection conn, Guid applicationId,
        string entity, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        return target is { } value ? $"{value.Schema}.{value.Table}" : null;
    }

    internal static async Task<(string Schema, string Table)?> ManagedTargetAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT schema_name, table_name FROM records.managed_tables WHERE application_id = $1 AND entity = $2",
            conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    internal static NpgsqlDbType ManagedDbType(DataModelField field) => field.Type switch
    {
        "string" or "localisedText" => NpgsqlDbType.Text,
        "number" or "decimal" => NpgsqlDbType.Numeric,
        "integer" => NpgsqlDbType.Bigint,
        "boolean" => NpgsqlDbType.Boolean,
        "date" => NpgsqlDbType.Date,
        "datetime" => NpgsqlDbType.TimestampTz,
        "attachment" => NpgsqlDbType.Uuid,
        _ => throw new ArgumentException($"Unsupported field type \"{field.Type}\"."),
    };

    internal static object ManagedParameterValue(ManagedColumn column, JsonElement data)
    {
        var field = column.Field;
        if (!data.TryGetProperty(field.Name, out var value) || value.ValueKind == JsonValueKind.Null)
            return DBNull.Value;
        if (field.Type == "localisedText")
            return value.ValueKind == JsonValueKind.Object
                   && value.TryGetProperty(column.Language!, out var language)
                   && language.ValueKind == JsonValueKind.String
                ? language.GetString()!
                : DBNull.Value;
        return field.Type switch
        {
            "string" => value.GetString()!,
            "number" => value.GetDecimal(),
            "integer" => value.GetInt64(),
            "boolean" => value.GetBoolean(),
            "date" => DateOnly.ParseExact(value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            "datetime" => DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind).UtcDateTime,
            "decimal" => decimal.Parse(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(),
                NumberStyles.Number, CultureInfo.InvariantCulture),
            "attachment" => Guid.Parse(value.GetString()!),
            _ => throw new ArgumentException($"Unsupported field type \"{field.Type}\"."),
        };
    }

    internal static JsonObject ReadManagedData(IReadOnlyList<DataModelField> fields, NpgsqlDataReader reader,
        int startOrdinal)
    {
        var data = new JsonObject();
        var ordinal = startOrdinal;
        foreach (var field in fields)
        {
            switch (field.Type)
            {
                case "localisedText":
                {
                    var languages = new JsonObject();
                    foreach (var language in new[] { "ar", "en" })
                    {
                        if (!reader.IsDBNull(ordinal))
                            languages[language] = reader.GetString(ordinal);
                        ordinal++;
                    }
                    if (languages.Count > 0)
                        data[field.Name] = languages;
                    break;
                }
                case "attachment":
                    if (!reader.IsDBNull(ordinal))
                        data[field.Name] = reader.GetGuid(ordinal).ToString();
                    ordinal++;
                    break;
                default:
                    if (!reader.IsDBNull(ordinal))
                    {
                        data[field.Name] = field.Type switch
                        {
                            "string" => JsonValue.Create(reader.GetString(ordinal)),
                            "number" => JsonValue.Create(reader.GetDecimal(ordinal)),
                            "integer" => JsonValue.Create(reader.GetInt64(ordinal)),
                            "boolean" => JsonValue.Create(reader.GetBoolean(ordinal)),
                            "date" => JsonValue.Create(reader.GetFieldValue<DateOnly>(ordinal)
                                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                            "datetime" => JsonValue.Create(reader.GetFieldValue<DateTimeOffset>(ordinal).UtcDateTime
                                .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)),
                            "decimal" => JsonValue.Create(reader.GetDecimal(ordinal)
                                .ToString(CultureInfo.InvariantCulture)),
                            _ => throw new ArgumentException($"Unsupported field type \"{field.Type}\"."),
                        };
                    }
                    ordinal++;
                    break;
            }
        }
        return data;
    }

    internal static async Task InsertManagedAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        (string Schema, string Table) target, IReadOnlyList<DataModelField> fields, Guid id,
        Guid applicationId, int dataModelVersion, JsonObject canonical, Guid? partnerOwnerId,
        CancellationToken cancellationToken, int revision = 1, bool onConflictDoNothing = false)
    {
        var columns = ManagedColumns(fields);
        var names = new List<string> { "id", "application_id", "partner_owner_id", "revision", "data_model_version" };
        names.AddRange(columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));
        using var document = JsonDocument.Parse(canonical.ToJsonString());
        var root = document.RootElement;
        await using var cmd = new NpgsqlCommand { Connection = conn, Transaction = transaction };
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = applicationId });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Uuid,
            Value = partnerOwnerId is { } owner ? owner : DBNull.Value,
        });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = revision });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = dataModelVersion });
        foreach (var column in columns)
            cmd.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = ManagedDbType(column.Field),
                Value = ManagedParameterValue(column, root),
            });
        var placeholders = string.Join(", ", Enumerable.Range(1, cmd.Parameters.Count).Select(index => $"${index}"));
        cmd.CommandText =
            $"INSERT INTO {QualifiedTarget(target)} ({string.Join(", ", names)}) VALUES ({placeholders})" +
            (onConflictDoNothing ? " ON CONFLICT (id) DO NOTHING" : "");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<RecordQueryResult> QueryManagedAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, string entity, IReadOnlyList<DataModelField> fields,
        HashSet<string> visible, RecordQuery query, CancellationToken cancellationToken)
    {
        var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        if (target is null)
            return new RecordQueryResult(RecordOutcome.UnknownEntity);
        var targetSql = QualifiedTarget(target.Value);
        var built = RecordQueryBuilder.Build(fields, visible, query, ManagedTables.ManagedStorage,
            targetSql, applicationId, entity);
        if (built.Error is not null)
            return built.Error;
        var totalOrdinal = 3 + ManagedColumns(fields).Count;
        var records = new List<BusinessRecord>();
        long total = 0;
        await using (var cmd = new NpgsqlCommand(built.Sql!.Sql, conn, transaction))
        {
            foreach (var parameter in built.Sql.Parameters)
                cmd.Parameters.Add(parameter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt64(totalOrdinal);
                var data = ReadManagedData(fields, reader, 3);
                var stripped = new JsonObject();
                foreach (var (key, value) in data.ToList())
                    if (visible.Contains(key))
                        stripped[key] = value?.DeepClone();
                records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped, reader.GetInt32(2)));
            }
        }
        if (records.Count == 0 && query.Skip > 0)
        {
            var count = RecordQueryBuilder.BuildCount(fields, visible, query, ManagedTables.ManagedStorage,
                targetSql, applicationId, entity);
            if (count.Error is not null)
                return count.Error;
            await using var countCommand = new NpgsqlCommand(count.Sql!.Sql, conn, transaction);
            foreach (var parameter in count.Sql.Parameters)
                countCommand.Parameters.Add(parameter);
            total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken))!;
        }
        return new RecordQueryResult(RecordOutcome.Ok, records, total);
    }

    private async Task<RecordReadResult> GetManagedAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string entity, Guid id,
        IReadOnlyList<DataModelField> fields, CancellationToken cancellationToken)
    {
        var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        if (target is null)
            return new RecordReadResult(RecordOutcome.NotFound);
        var columns = ManagedColumns(fields);
        var columnList = columns.Count == 0
            ? ""
            : ", " + string.Join(", ", columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));
        await using var cmd = new NpgsqlCommand(
            $"SELECT id, data_model_version, revision{columnList} FROM {QualifiedTarget(target.Value)} " +
            "WHERE id = $1 AND application_id = $2", conn, transaction);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(applicationId);
        JsonObject data;
        int storedVersion;
        int storedRevision;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new RecordReadResult(RecordOutcome.NotFound);
            storedVersion = reader.GetInt32(1);
            storedRevision = reader.GetInt32(2);
            data = ReadManagedData(fields, reader, 3);
        }
        var stripped = new JsonObject();
        foreach (var (key, value) in data.ToList())
            if (await access.CanReadFieldAsync(applicationId, actorId, groups, entity, key, cancellationToken))
                stripped[key] = value?.DeepClone();
        return new RecordReadResult(RecordOutcome.Ok,
            new BusinessRecord(id, storedVersion, stripped, storedRevision));
    }

    private async Task<RecordWriteResult> UpdateManagedAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string entity, Guid id, int revision,
        JsonElement payload, int dataModelVersion, IReadOnlyList<DataModelField> versionFields,
        string? formContent, string auditPath, int? releaseNo, CancellationToken cancellationToken)
    {
        JsonObject? filteredSubmission = null;
        var target = await ManagedTargetAsync(conn, transaction, applicationId, entity, cancellationToken);
        if (target is null)
            return new RecordWriteResult(RecordOutcome.NotFound);
        var latest = await LatestVersionAsync(conn, applicationId, entity, cancellationToken, transaction);
        var allFields = latest?.Fields ?? versionFields;
        var columns = ManagedColumns(allFields);
        var columnList = columns.Count == 0
            ? ""
            : ", " + string.Join(", ", columns.Select(column => ManagedTables.QuoteIdentifier(column.Name)));
        await using var select = new NpgsqlCommand(
            $"SELECT revision, partner_owner_id, data_model_version{columnList} FROM {QualifiedTarget(target.Value)} " +
            "WHERE id = $1 AND application_id = $2", conn, transaction);
        select.Parameters.AddWithValue(id);
        select.Parameters.AddWithValue(applicationId);
        JsonObject stored;
        int storedRevision;
        Guid? recordPartner;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new RecordWriteResult(RecordOutcome.NotFound);
            storedRevision = reader.GetInt32(0);
            recordPartner = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            stored = ReadManagedData(allFields, reader, 3);
        }
        if (storedRevision != revision)
            return new RecordWriteResult(RecordOutcome.StaleRevision, CurrentRevision: storedRevision);

        if (formContent is not null
            && string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
        {
            var rules = FormRules.Apply(formContent, JsonNode.Parse(payload.GetRawText())!.AsObject());
            if (rules.Errors.Count > 0)
                return Invalid(rules.Errors.Select(error => new RecordError(error.Field, error.Message)).ToArray());
            _ = CompleteListRows(versionFields, stored, rules.Data);
            FormioValidation.CanonicalizeDayValues(formContent, rules.Data);
            FormioValidation.DropButtonValues(formContent, rules.Data);
            filteredSubmission = rules.Data;
            using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
            payload = filtered.RootElement.Clone();
        }
        else
        {
            var submitted = JsonNode.Parse(payload.GetRawText())!.AsObject();
            _ = CompleteListRows(versionFields, stored, submitted);
            using var completed = JsonDocument.Parse(submitted.ToJsonString());
            payload = completed.RootElement.Clone();
        }

        payload = WithoutEmptyAttachments(versionFields, payload, stored);

        var unwritable = new List<string>();
        foreach (var property in payload.EnumerateObject())
            if (versionFields.Any(field => field.Name == property.Name)
                && !await access.CanAsync(applicationId, actorId, groups, "write",
                    $"{entity}.{property.Name}", cancellationToken))
                unwritable.Add(property.Name);
        if (unwritable.Count > 0)
            return new RecordWriteResult(RecordOutcome.Denied, UnwritableFields: unwritable);

        var merged = stored.DeepClone().AsObject();
        foreach (var property in payload.EnumerateObject())
            merged[property.Name] = CanonicalValue(
                versionFields.FirstOrDefault(field => field.Name == property.Name), property.Value);
        var errors = Validate(versionFields, payload, merged, stored);
        if (errors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: errors);

        var lookupErrors = await LookupErrorsAsync(applicationId, actorId, groups, entity, formContent,
            filteredSubmission, releaseNo, cancellationToken);
        if (lookupErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: lookupErrors);

        var bindings = AttachmentBinding.Values(versionFields, payload);
        var recordScope = new PartnerScope(recordPartner is null ? "internal" : "partner", recordPartner);
        var bindErrors = await AttachmentBinding.LockAsync(conn, transaction, applicationId, actorId,
            bindings, recordScope, id, taskAssigneeId: null, cancellationToken);
        if (bindErrors.Count > 0)
            return new RecordWriteResult(RecordOutcome.Invalid, Errors: bindErrors);

        using var document = JsonDocument.Parse(merged.ToJsonString());
        var root = document.RootElement;
        await using var update = new NpgsqlCommand { Connection = conn, Transaction = transaction };
        var sets = new List<string>
        {
            "revision = revision + 1",
            "data_model_version = greatest(data_model_version, $1)",
        };
        update.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Integer,
            Value = dataModelVersion,
        });
        var next = 2;
        foreach (var column in columns)
        {
            sets.Add($"{ManagedTables.QuoteIdentifier(column.Name)} = ${next}");
            update.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = ManagedDbType(column.Field),
                Value = ManagedParameterValue(column, root),
            });
            next++;
        }
        var idParameter = next++;
        var revisionParameter = next++;
        var applicationParameter = next;
        update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
        update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = revision });
        update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = applicationId });
        update.CommandText =
            $"UPDATE {QualifiedTarget(target.Value)} SET {string.Join(", ", sets)} " +
            $"WHERE id = ${idParameter} AND revision = ${revisionParameter} AND application_id = ${applicationParameter} " +
            "RETURNING revision, data_model_version";
        (int Revision, int Version)? updated;
        await using (var reader = await update.ExecuteReaderAsync(cancellationToken))
            updated = await reader.ReadAsync(cancellationToken)
                ? (reader.GetInt32(0), reader.GetInt32(1))
                : null;
        if (updated is not { } row)
        {
            await using var current = new NpgsqlCommand(
                $"SELECT revision FROM {QualifiedTarget(target.Value)} WHERE id = $1 AND application_id = $2",
                conn, transaction);
            current.Parameters.AddWithValue(id);
            current.Parameters.AddWithValue(applicationId);
            return await current.ExecuteScalarAsync(cancellationToken) is int currentRevision
                ? new RecordWriteResult(RecordOutcome.StaleRevision, CurrentRevision: currentRevision)
                : new RecordWriteResult(RecordOutcome.NotFound);
        }
        var (newRevision, storedVersion) = row;
        await AttachmentBinding.BindAsync(conn, transaction, applicationId, id, bindings, cancellationToken);

        var changed = merged.Where(pair => !JsonNode.DeepEquals(stored[pair.Key], pair.Value))
            .Select(pair => pair.Key).ToArray();
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", conn, transaction))
            await timeout.ExecuteNonQueryAsync(cancellationToken);
        await using (var audit = new NpgsqlCommand(
            "SELECT audit.append($1, $2, $3::jsonb)", conn, transaction))
        {
            audit.Parameters.AddWithValue("record.updated");
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(JsonSerializer.Serialize(new
            {
                application = applicationId,
                entity,
                recordId = id,
                fromRevision = revision,
                toRevision = newRevision,
                fields = changed,
                path = auditPath,
            }));
            await audit.ExecuteScalarAsync(cancellationToken);
        }

        return new RecordWriteResult(RecordOutcome.Ok, id, storedVersion,
            Record: new BusinessRecord(id, storedVersion, merged, newRevision));
    }

    public async Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var model = await LatestVersionAsync(conn, applicationId, entity, cancellationToken);
            IReadOnlyList<DataModelField>? definitions = model?.Fields.Where(field => !field.Retired)
                .Select(field => new DataModelField(
                    field.Name, field.Type, field.Required,
                    field.Min, field.Max, field.MinLength, field.MaxLength, field.Format,
                    field.Precision, field.Scale, field.RequiredLanguages,
                    field.MinRows, field.MaxRows, field.Fields,
                    field.Retired, field.CopyFrom)).ToArray();
            return definitions;
        });

    public Task<string?> GetLatestDefinitionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default)
        => ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, conn =>
            LatestDefinitionJsonAsync(conn, applicationId, entity, cancellationToken));

    public Task RefuseStartedSwitchAsync(Guid applicationId, string entity, string content,
        CancellationToken cancellationToken = default)
        => ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await StorageSwitch.RefuseStartedAsync(conn, null, applicationId, entity, content, forShare: false,
                cancellationToken);
            return true;
        });

    public Task<Guid?> GetPartnerOwnerAsync(Guid applicationId, Guid recordId,
        CancellationToken cancellationToken = default)
        => ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT partner_owner_id, true FROM records.business_records
                    WHERE application_id = $1 AND id = $2
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                    if (await reader.ReadAsync(cancellationToken))
                        return reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0);

                var targets = new List<(string Schema, string Table)>();
                await using (var maps = new NpgsqlCommand(
                    "SELECT schema_name, table_name FROM records.managed_tables WHERE application_id = $1", conn))
                {
                    maps.Parameters.AddWithValue(applicationId);
                    await using var reader = await maps.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        targets.Add((reader.GetString(0), reader.GetString(1)));
                }
                foreach (var (schema, table) in targets)
                {
                    await using var managed = new NpgsqlCommand(
                        $"SELECT partner_owner_id, true FROM {ManagedTables.QuoteSchemaName(schema)}." +
                        $"{ManagedTables.QuoteIdentifier(table)} WHERE application_id = $1 AND id = $2", conn);
                    managed.Parameters.AddWithValue(applicationId);
                    managed.Parameters.AddWithValue(recordId);
                    await using var reader = await managed.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                        return reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0);
                }
                return (Guid?)null;
             });

    // The exact Data Model Version the active Release pins (#211): never the newest row.
    private static async Task<IReadOnlyList<DataModelField>?> VersionFieldsAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, int version, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 AND version = $3
            """,
            conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(version);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? DataModelDefinition.Parse(reader.GetString(0))
            : null;
    }

    private static async Task<(IReadOnlyList<DataModelField> Fields, string Storage)?> VersionModelAsync(
        NpgsqlConnection conn, NpgsqlTransaction? transaction, Guid applicationId, string entity, int version,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 AND version = $3
            """,
            conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(version);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var definition = reader.GetString(0);
        return (DataModelDefinition.Parse(definition), DataModelDefinition.StorageMode(definition));
    }

    private static async Task<string?> LatestDefinitionJsonAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2
            ORDER BY version DESC LIMIT 1
            """,
            conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetString(0) : null;
    }

    // The newest stored Data Model Version, used by the Form binding check and Gets.
    internal static async Task<(int Version, IReadOnlyList<DataModelField> Fields, string Storage)?> LatestVersionAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT version, definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2
            ORDER BY version DESC LIMIT 1
            """,
            conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var definition = reader.GetString(1);
        return (reader.GetInt32(0), DataModelDefinition.Parse(definition), DataModelDefinition.StorageMode(definition));
    }

    // #235: every Form field bound to a Lookup is re-checked against a fresh Data Operation
    // call; the submitted value is the key string and the label is never trusted.
    private async Task<List<RecordError>> LookupErrorsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, string? formContent, JsonObject? filteredSubmission,
        int? releaseNo, CancellationToken cancellationToken)
    {
        var errors = new List<RecordError>();
        if (formContent is null
            || !string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
            return errors;
        var lookups = FormioSchema.Lookups(formContent);
        if (lookups.Count == 0)
            return errors;
        var submission = filteredSubmission ?? new JsonObject();
        foreach (var (fieldName, lookupKey) in lookups)
        {
            if (!submission.TryGetPropertyValue(fieldName, out var value) || value is null)
                continue;
            if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var submittedValue))
            {
                errors.Add(new RecordError(fieldName, "Must be a string."));
                continue;
            }
            if (lookupValidator is null)
            {
                errors.Add(new RecordError(fieldName, "lookup_unavailable"));
                continue;
            }
            var outcome = await lookupValidator.ValidateAsync(applicationId, releaseNo, lookupKey,
                submittedValue, submission, actorId, groups ?? [], cancellationToken);
            if (outcome == LookupCheck.Missing)
                errors.Add(new RecordError(fieldName, "lookup_value_not_found"));
            else if (outcome == LookupCheck.Unavailable)
                errors.Add(new RecordError(fieldName, "lookup_unavailable"));
        }
        return errors;
    }

    // #528: Form.io sends "" for an Attachment nobody chose. That is no value: the field is not
    // written, unless the record holds a file, which "" then clears like an explicit null.
    private static JsonElement WithoutEmptyAttachments(IReadOnlyList<DataModelField> fields,
        JsonElement payload, JsonObject? stored = null)
    {
        var empty = fields.Where(field => field.Type == "attachment"
                && payload.TryGetProperty(field.Name, out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0)
            .Select(field => field.Name).ToList();
        if (empty.Count == 0)
            return payload;
        var data = JsonNode.Parse(payload.GetRawText())!.AsObject();
        foreach (var name in empty)
            if (stored?[name] is null)
                data.Remove(name);
            else
                data[name] = null;
        using var document = JsonDocument.Parse(data.ToJsonString());
        return document.RootElement.Clone();
    }

    private static List<RecordError> Validate(
        IReadOnlyList<DataModelField> model, JsonElement payload, JsonObject? merged = null,
        JsonObject? stored = null)
    {
        var errors = new List<RecordError>();
        foreach (var property in payload.EnumerateObject())
            if (!model.Any(field => field.Name == property.Name))
                errors.Add(new RecordError(property.Name, "Unknown field."));

        foreach (var field in model)
        {
            if (!payload.TryGetProperty(field.Name, out var value))
            {
                var missing = merged is null
                    || !merged.TryGetPropertyValue(field.Name, out var existing) || existing is null;
                if (!missing || field.Retired) continue;
                if (field.Type == "localisedText")
                    ValidateLocalised(errors, field, null, field.Name);
                else if (field.Required)
                    errors.Add(new RecordError(field.Name, "Required."));
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null)
            {
                if (field.Retired) continue;
                if (field.Type == "localisedText")
                    ValidateLocalised(errors, field, null, field.Name);
                else if (field.Required)
                    errors.Add(new RecordError(field.Name, "Required."));
                continue;
            }
            if (field.Type == "list")
                ValidateList(errors, field, value, field.Name, stored?[field.Name] as JsonArray);
            else
                ValidateValue(errors, field, value, field.Name);
        }
        return errors;
    }

    private static void ValidateValue(List<RecordError> errors, DataModelField field, JsonElement value, string path)
    {
        switch (field.Type)
        {
            case "string":
                if (value.ValueKind != JsonValueKind.String)
                {
                    errors.Add(new RecordError(path, "Must be a string."));
                    break;
                }
                var text = value.GetString()!;
                if (field.MinLength is { } minLength && text.Length < minLength)
                    errors.Add(new RecordError(path, $"Must be at least {minLength} characters."));
                if (field.MaxLength is { } maxLength && text.Length > maxLength)
                    errors.Add(new RecordError(path, $"Must be at most {maxLength} characters."));
                if (field.Format is { } format && !FormioValidation.MatchesFormat(format, text))
                    errors.Add(new RecordError(path, $"invalid_{format}"));
                break;
            case "number":
                // TryGetDecimal: 1e400 is valid JSON but no decimal; it must be a 400, not a 500.
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
                    errors.Add(new RecordError(path, "Must be a number."));
                else
                    CheckRange(errors, field, number, path);
                break;
            case "integer":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var whole))
                    errors.Add(new RecordError(path, "Must be an integer."));
                else
                    CheckRange(errors, field, whole, path);
                break;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    errors.Add(new RecordError(path, "Must be a boolean."));
                break;
            case "date":
                if (value.ValueKind != JsonValueKind.String
                    || value.GetString() is not { } date
                    || !FormioValidation.MatchesFormat("date", date))
                    errors.Add(new RecordError(path, "Must be a date in YYYY-MM-DD format."));
                break;
            case "datetime":
                if (value.ValueKind != JsonValueKind.String
                    || value.GetString() is not { } timestamp
                    || !FormioValidation.TryParseDateTime(timestamp, out _))
                    errors.Add(new RecordError(path, "Must be a date-time with a UTC offset."));
                break;
            case "attachment":
                // The id of a Clean, bindable Attachment (records.attachments); the
                // write path checks that binding.
                if (value.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(value.GetString(), out _))
                    errors.Add(new RecordError(path, "invalid_attachment"));
                break;
            case "localisedText":
                ValidateLocalised(errors, field, value, path);
                break;
            case "decimal":
                // A string or a JSON number; both carry plain decimal text (never a double).
                var decimalText = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null,
                };
                if (decimalText is null || !PlainDecimal.IsMatch(decimalText)
                    || !decimal.TryParse(decimalText, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                {
                    errors.Add(new RecordError(path, "Must be a plain decimal number."));
                    break;
                }
                var dot = decimalText.IndexOf('.');
                var fraction = dot >= 0 ? decimalText.Length - dot - 1 : 0;
                var scale = field.Scale ?? 0;
                if (fraction > scale)
                {
                    errors.Add(new RecordError(path, $"Must have at most {scale} decimal places."));
                    break;
                }
                var wholeDigits = (field.Precision ?? 28) - scale;
                var limit = 1m;
                for (var digit = 0; digit < wholeDigits; digit++)
                    limit = limit > decimal.MaxValue / 10 ? decimal.MaxValue : limit * 10;
                if (wholeDigits <= 0 ? amount != 0 : amount >= limit || amount <= -limit)
                {
                    errors.Add(new RecordError(path, "Must be a plain decimal number."));
                    break;
                }
                CheckRange(errors, field, amount, path);
                break;
        }
    }

    private static void ValidateList(List<RecordError> errors, DataModelField field, JsonElement value,
        string path, JsonArray? storedRows)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new RecordError(path, "Must be an array."));
            return;
        }
        var count = value.GetArrayLength();
        if (field.MinRows is { } minRows && count < minRows)
            errors.Add(new RecordError(path, $"Must have at least {minRows} rows."));
        if (field.MaxRows is { } maxRows && count > maxRows)
            errors.Add(new RecordError(path, $"Must have at most {maxRows} rows."));

        var storedIds = StoredRowIds(storedRows);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var subs = field.Fields ?? [];
        for (var index = 0; index < count; index++)
        {
            var rowPath = $"{path}[{index}]";
            var row = value[index];
            if (row.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new RecordError(rowPath, "Must be an object."));
                continue;
            }
            foreach (var property in row.EnumerateObject())
            {
                if (property.Name == "_rowId")
                {
                    if (property.Value.ValueKind != JsonValueKind.String
                        || !Guid.TryParse(property.Value.GetString(), out var rowId)
                        || !storedIds.Contains(rowId.ToString())
                        || !seenIds.Add(rowId.ToString()))
                        errors.Add(new RecordError($"{rowPath}._rowId", "Unknown _rowId."));
                }
                else if (!subs.Any(sub => sub.Name == property.Name))
                    errors.Add(new RecordError($"{rowPath}.{property.Name}", "Unknown sub-field."));
            }
            foreach (var sub in subs)
            {
                var subPath = $"{rowPath}.{sub.Name}";
                if (!row.TryGetProperty(sub.Name, out var subValue) || subValue.ValueKind == JsonValueKind.Null)
                {
                    if (sub.Type == "localisedText")
                        ValidateLocalised(errors, sub, null, subPath);
                    else if (sub.Required)
                        errors.Add(new RecordError(subPath, "Required."));
                    continue;
                }
                ValidateValue(errors, sub, subValue, subPath);
            }
        }
    }

    // #378: a submitted row whose _rowId matches a stored row keeps every sub-field the
    // request omitted, exactly as an absent top-level field keeps its stored value. An
    // explicit null is present, so it is a write and is validated/checked like any other.
    // Returns the cells filled here so the permission check can tell an absent cell (not a
    // caller write) from a caller-sent cell.
    private static HashSet<string> CompleteListRows(IReadOnlyList<DataModelField> fields, JsonObject stored, JsonObject submitted)
    {
        var completed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.Type != "list" || field.Fields is not { Count: > 0 } subs)
                continue;
            if (submitted[field.Name] is not JsonArray rows || stored[field.Name] is not JsonArray storedRows)
                continue;
            var byId = storedRows.OfType<JsonObject>()
                .Where(row => row["_rowId"] is JsonValue id && id.TryGetValue<string>(out var text)
                    && Guid.TryParse(text, out _))
                .GroupBy(row => Guid.Parse(row["_rowId"]!.GetValue<string>()).ToString(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var item in rows)
            {
                if (item is not JsonObject row
                    || row["_rowId"] is not JsonValue idValue
                    || !idValue.TryGetValue<string>(out var rowId)
                    || !Guid.TryParse(rowId, out var parsedRowId)
                    || !byId.TryGetValue(parsedRowId.ToString(), out var storedRow))
                    continue;
                foreach (var sub in subs)
                    if (!row.ContainsKey(sub.Name)
                        && storedRow.TryGetPropertyValue(sub.Name, out var storedValue))
                    {
                        row[sub.Name] = storedValue?.DeepClone();
                        completed.Add(CompletedCellKey(field.Name, parsedRowId, sub.Name));
                    }
            }
        }
        return completed;
    }

    private static string CompletedCellKey(string list, Guid rowId, string subField) =>
        $"{list}[{rowId}].{subField}";

    private async Task CheckUnwritableSubsAsync(
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string entity,
        DataModelField field, JsonElement rows, JsonArray? storedRows,
        List<string> unwritable, CancellationToken cancellationToken,
        IReadOnlySet<string>? completedCells = null)
    {
        var subs = field.Fields ?? [];
        var storedById = storedRows?.OfType<JsonObject>()
            .Where(row => row["_rowId"]?.GetValueKind() == JsonValueKind.String)
            .GroupBy(row => row["_rowId"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)
            ?? new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var grants = new Dictionary<string, bool>(StringComparer.Ordinal);
        var reads = new Dictionary<string, bool>(StringComparer.Ordinal);
        async Task<bool> CanReadAsync(string subName)
        {
            if (reads.TryGetValue(subName, out var cached)) return cached;
            var listRead = await access.CanAsync(applicationId, actorId, groups, "read",
                $"{entity}.{field.Name}", cancellationToken);
            var subRead = listRead && await access.CanAsync(applicationId, actorId, groups, "read",
                $"{entity}.{field.Name}.{subName}", cancellationToken);
            return reads[subName] = subRead;
        }
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var rowId = row.TryGetProperty("_rowId", out var id)
                && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            var rowGuid = rowId is not null && Guid.TryParse(rowId, out var parsedRowId)
                ? parsedRowId : (Guid?)null;
            var storedRow = rowGuid is not null && storedById.TryGetValue(rowGuid.Value.ToString(), out var existing)
                ? existing : null;
            foreach (var property in row.EnumerateObject())
            {
                var sub = subs.FirstOrDefault(candidate => candidate.Name == property.Name);
                if (sub is null) continue;
                // A cell CompleteListRows restored from storage is not a caller write.
                if (rowGuid is not null && completedCells?.Contains(
                        CompletedCellKey(field.Name, rowGuid.Value, property.Name)) == true)
                    continue;
                var unchanged = storedRow is not null
                    && JsonNode.DeepEquals(storedRow[property.Name], CanonicalValue(sub, property.Value));
                // An unchanged resend is not a write only when the caller can read the cell;
                // otherwise a right guess must look the same as a wrong one.
                if (unchanged && await CanReadAsync(sub.Name))
                    continue;
                if (!grants.TryGetValue(sub.Name, out var allowed))
                {
                    allowed = await access.CanAsync(applicationId, actorId, groups, "write",
                        $"{entity}.{field.Name}.{sub.Name}", cancellationToken);
                    grants[sub.Name] = allowed;
                }
                if (!allowed && !unwritable.Contains($"{field.Name}.{sub.Name}", StringComparer.Ordinal))
                    unwritable.Add($"{field.Name}.{sub.Name}");
            }
        }
    }

    private static HashSet<string> StoredRowIds(JsonArray? storedRows) =>
        [.. storedRows?.OfType<JsonObject>()
            .Where(row => row["_rowId"]?.GetValueKind() == JsonValueKind.String)
            .Select(row => row["_rowId"]!.GetValue<string>()) ?? []];

    // A Localised Text value is one object holding both languages (ADR-0038): every present
    // language is a string and obeys the field's lengths, and requiredLanguages decides which
    // languages must be non-empty.
    private static void ValidateLocalised(List<RecordError> errors, DataModelField field,
        JsonElement? value, string path)
    {
        string? ar = null, en = null;
        if (value is { ValueKind: JsonValueKind.Object } pair)
        {
            foreach (var language in pair.EnumerateObject())
            {
                if (language.Name is not ("ar" or "en"))
                {
                    errors.Add(new RecordError($"{path}.{language.Name}", "Unknown language."));
                    continue;
                }
                if (language.Value.ValueKind != JsonValueKind.String)
                {
                    errors.Add(new RecordError($"{path}.{language.Name}", "Must be a string."));
                    continue;
                }
                var text = language.Value.GetString() ?? "";
                if (language.Name == "ar") ar = text;
                else en = text;
                CheckLanguageLength(errors, field, $"{path}.{language.Name}", text);
            }
        }
        else if (value is not null)
        {
            errors.Add(new RecordError(path, "Must be an object with ar and en."));
            return;
        }

        if (field.RequiredLanguages is "both" or "ar" && string.IsNullOrEmpty(ar))
            errors.Add(new RecordError($"{path}.ar", "Required."));
        if (field.RequiredLanguages is "both" or "en" && string.IsNullOrEmpty(en))
            errors.Add(new RecordError($"{path}.en", "Required."));
        if (field.RequiredLanguages == "either" && string.IsNullOrEmpty(ar) && string.IsNullOrEmpty(en))
            errors.Add(new RecordError(path, "At least one language is required."));
    }

    private static void CheckLanguageLength(List<RecordError> errors, DataModelField field,
        string path, string text)
    {
        // An empty string is the same as a missing language, so a minimum length never
        // contradicts an optional language.
        if (text.Length == 0) return;
        if (field.MinLength is { } minLength && text.Length < minLength)
            errors.Add(new RecordError(path, $"Must be at least {minLength} characters."));
        if (field.MaxLength is { } maxLength && text.Length > maxLength)
            errors.Add(new RecordError(path, $"Must be at most {maxLength} characters."));
    }

    // Plain decimal only: no exponent, no leading +, no bare decimal point.
    private static readonly Regex PlainDecimal = new(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant);

    // The stored form of the typed values (ADR-0007): datetime in UTC, decimal as the
    // plain text it was sent as, trailing zeros kept; other types are copied unchanged.
    private static JsonObject Canonicalize(IReadOnlyList<DataModelField> model, JsonElement payload)
    {
        var canonical = new JsonObject();
        foreach (var property in payload.EnumerateObject())
        {
            var field = model.FirstOrDefault(candidate => candidate.Name == property.Name);
            canonical[property.Name] = CanonicalValue(field, property.Value);
        }
        return canonical;
    }

    private static JsonNode? CanonicalValue(DataModelField? field, JsonElement value) => field?.Type switch
    {
        "datetime" when value.ValueKind == JsonValueKind.String
            && FormioValidation.TryParseDateTime(value.GetString()!, out var timestamp) =>
            JsonValue.Create(timestamp.ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)),
        "decimal" when DecimalText(value) is { } text
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) =>
            JsonValue.Create(amount.ToString(CultureInfo.InvariantCulture)),
        "list" when value.ValueKind == JsonValueKind.Array =>
            CanonicalList(field.Fields ?? [], value),
        _ => JsonNode.Parse(value.GetRawText()),
    };

    private static JsonArray CanonicalList(IReadOnlyList<DataModelField> subs, JsonElement rows)
    {
        var canonical = new JsonArray();
        foreach (var row in rows.EnumerateArray())
        {
            // Validate runs after the merge on Update, so a malformed row must survive here.
            if (row.ValueKind != JsonValueKind.Object)
            {
                canonical.Add(JsonNode.Parse(row.GetRawText()));
                continue;
            }
            var obj = new JsonObject
            {
                ["_rowId"] = row.TryGetProperty("_rowId", out var id) && Guid.TryParse(id.GetString(), out var rowId)
                    ? rowId.ToString()
                    : Guid.NewGuid().ToString(),
            };
            foreach (var sub in subs)
                if (row.TryGetProperty(sub.Name, out var subValue))
                    obj[sub.Name] = CanonicalValue(sub, subValue);
            canonical.Add(obj);
        }
        return canonical;
    }

    private static string? DecimalText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static void CheckRange(List<RecordError> errors, DataModelField field, decimal value, string path)
    {
        if (field.Min is { } min && value < min)
            errors.Add(new RecordError(path, $"Must be at least {min}."));
        if (field.Max is { } max && value > max)
            errors.Add(new RecordError(path, $"Must be at most {max}."));
    }
}

// The single Partner-scope seam for Business Records (ADR-0022, issue #77): resolves the
// actor on the server, opens the scope the RESTRICTIVE policy requires, and rejects any
// caller-supplied partner_owner_id.
internal static class RecordPartnerScope
{
    public static bool HasCallerPartnerOwner(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("partner_owner_id", out _);

    public static async Task<T> RunAsync<T>(IPartnerScope partnerScope, string connectionString,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        Func<NpgsqlConnection, PartnerScope, Task<T>> work, CancellationToken cancellationToken = default)
    {
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(connectionString, applicationId, actorId, partner,
            conn => work(conn, partner), groups);
    }
}

public static partial class RecordsModuleRegistration
{
    public static IServiceCollection AddRecordsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.AddSingleton<IRecords>(sp =>
            new RecordsModule(() => connectionString(sp), sp.GetRequiredService<IAccess>(),
                sp.GetRequiredService<IPartnerScope>(), sp.GetService<ILookupValidator>(),
                () => sp.GetService<IAttachments>()));
        // #80: Submission Receipts share the Records schema and its RLS.
        services.AddSingleton<ISubmissions>(sp => new SubmissionsModule(
            () => connectionString(sp), sp.GetRequiredService<IPartnerScope>(),
            sp.GetRequiredService<IRecords>()));
        // #79: uploads, authorized downloads and the scan-state poll share the Records
        // schema and its RLS; the host provides the object store (SeaweedFS in production).
        services.AddSingleton<IAttachments>(sp =>
            new AttachmentsModule(() => connectionString(sp), sp.GetRequiredService<IAccess>(),
                sp.GetRequiredService<IPartnerScope>(), sp.GetRequiredService<IAttachmentStore>(),
                sp.GetService<IDocumentStore>(), sp.GetService<IDocumentPushes>()));
        return services;
    }

    /// <summary>ADR-0059: registers the document store and the Attachment push operations. Settings
    /// resolve at service resolution, so a test host can add Mayan configuration after startup.
    /// With <c>Mayan:BaseUrl</c> Mayan EDMS archives the documents; without it they stay in
    /// Genesis's own object store and signing works the same.</summary>
    public static IServiceCollection AddDocumentStore(this IServiceCollection services,
        Func<IServiceProvider, string> connectionString, Func<IServiceProvider, string, string?> setting)
    {
        services.AddSingleton(sp => new MayanOptions(
            setting(sp, "Mayan:BaseUrl") ?? "",
            setting(sp, "Mayan:Username") ?? "",
            setting(sp, "Mayan:Password") ?? "",
            long.TryParse(setting(sp, "Mayan:SourceId"), out var sourceId) ? sourceId : 1,
            setting(sp, "Mayan:OcrLanguage") ?? "ara+eng",
            setting(sp, "Mayan:Token") ?? "",
            setting(sp, "Mayan:TokenFile") ?? "",
            int.TryParse(setting(sp, "Mayan:BodyTimeoutSeconds"), out var bodyTimeout) && bodyTimeout > 0
                ? bodyTimeout : 30));
        services.AddSingleton<IMayanClient>(sp => new MayanClient(new HttpClient(
            new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
        }, sp.GetRequiredService<MayanOptions>()));
        services.AddSingleton<IDocumentStore>(sp => sp.GetRequiredService<MayanOptions>() is { Enabled: true } mayan
            ? new MayanDocumentStore(() => connectionString(sp), sp.GetRequiredService<IMayanClient>(), mayan)
            : new ObjectDocumentStore(sp.GetRequiredService<IAttachmentStore>()));
        services.AddSingleton<IDocumentPushes>(sp => new DocumentPushes(
            () => connectionString(sp),
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<IAttachmentStore>(),
            sp.GetRequiredService<EgxGenesis.Modules.Audit.IAudit>(),
            sp.GetService<IDocumentIncidentSink>()));
        // ADR-0060 (T8): the Signature Step service shares the stores and settings.
        services.AddSignatures(connectionString, setting);
        return services;
    }
}
