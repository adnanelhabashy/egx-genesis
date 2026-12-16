using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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
    Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, int dataModelVersion, string data, string? formContent = null,
        ApplicationTransaction? tx = null, CancellationToken cancellationToken = default,
        PartnerScope? partnerOverride = null);

    /// <summary>The Entity's Business Records with unreadable fields stripped (ADR-0047),
    /// under the Data Model Version the caller resolved from the active Release (#211).</summary>
    Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, int dataModelVersion, CancellationToken cancellationToken = default,
        ApplicationTransaction? tx = null);

    /// <summary>One Business Record of the Entity with unreadable fields stripped (ADR-0047).</summary>
    Task<RecordReadResult> GetAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, Guid id, CancellationToken cancellationToken = default,
        ApplicationTransaction? tx = null);

    /// <summary>Merges submitted fields into a Business Record after checking its revision and
    /// validating against the asking Release's Data Model Version (ADR-0009 amendment).</summary>
    /// <param name="auditPath">The path that wrote the record in the <c>record.updated</c>
    /// audit row: "api", "form", "endpoint" or "workflow" (#249).</param>
    Task<RecordWriteResult> UpdateAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, Guid id, int revision, string data, int dataModelVersion,
        string? formContent = null, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default, string auditPath = "api");

    /// <summary>The field definitions of the Entity's latest published Data Model Version,
    /// or null when the Entity has none (the Form Publish binding check, issue #69, #70).</summary>
    Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default);

    /// <summary>Raw JSON of the Entity's latest Data Model Version, or null (ADR-0018).
    /// Publish compares a Draft to this row, not to the active Release pin.</summary>
    Task<string?> GetLatestDefinitionAsync(Guid applicationId, string entity,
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
    int? MinRows = null, int? MaxRows = null, IReadOnlyList<DataModelField>? Fields = null);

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
}

public sealed record RecordError(string Field, string Message);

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

public sealed record RecordQueryResult(RecordOutcome Outcome, IReadOnlyList<BusinessRecord>? Records = null);

// Runs as egx_records under the target Application's scope (001_shared_tables.sql). Access
// evaluates permissions (ADR-0047); the connection string is read lazily so composing the
// host never requires database configuration.
internal sealed class RecordsModule(Func<string> connectionString, IAccess access, IPartnerScope partnerScope) : IRecords
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task SaveDataModelVersionAsync(Guid applicationId, Guid actorId, string entity, int version,
        string definition, ApplicationTransaction transaction, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity))
            throw new ArgumentException("An Entity needs a name.", nameof(entity));
        DataModelDefinition.Parse(definition);
        transaction.SetRole("egx_records");
        // The pre-Publish pass collects every error; this is the append that cannot skip it.
        var previous = await LatestDefinitionJsonAsync(transaction.Connection, applicationId, entity,
            cancellationToken, transaction.Transaction);
        if (previous is not null)
        {
            var errors = DataModelChanges.Validate(previous, definition);
            if (errors.Count > 0)
                throw new InvalidDataModelChangeException(errors);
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
    }

    public async Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, string data,
        string? formContent = null, ApplicationTransaction? tx = null,
        CancellationToken cancellationToken = default, PartnerScope? partnerOverride = null)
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
                groups, entity, dataModelVersion, formContent, payload, partner, cancellationToken);
        }
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            conn => CreateInTransactionAsync(conn, null, applicationId, actorId, groups, entity,
                dataModelVersion, formContent, payload, partner, cancellationToken), groups);
    }

    private async Task<RecordWriteResult> CreateInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion, string? formContent,
        JsonElement payload, PartnerScope partner, CancellationToken cancellationToken)
    {
        var fields = await VersionFieldsAsync(conn, applicationId, entity, dataModelVersion,
            cancellationToken);
        if (fields is null)
            return new RecordWriteResult(RecordOutcome.UnknownEntity);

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
            using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
            payload = filtered.RootElement.Clone();
        }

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
        await AttachmentBinding.BindAsync(conn, transaction, applicationId, id, bindings, cancellationToken);
        return new RecordWriteResult(RecordOutcome.Ok, id, dataModelVersion);
    }

    public async Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion,
        CancellationToken cancellationToken = default, ApplicationTransaction? tx = null)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordQueryResult(RecordOutcome.Denied);

        if (tx is not null)
        {
            tx.SetRole("egx_records");
            return await QueryInTransactionAsync(tx.Connection, tx.Transaction, applicationId, actorId,
                groups, entity, dataModelVersion, cancellationToken);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => QueryInTransactionAsync(conn, null, applicationId, actorId, groups, entity,
                dataModelVersion, cancellationToken));
    }

    private async Task<RecordQueryResult> QueryInTransactionAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, int dataModelVersion,
        CancellationToken cancellationToken)
    {
        var fields = await VersionFieldsAsync(conn, applicationId, entity, dataModelVersion,
            cancellationToken, transaction);
        if (fields is null)
            return new RecordQueryResult(RecordOutcome.UnknownEntity);

        // ADR-0047: a field the actor holds no read grant for never leaves Records.
        // shortcut: one permission round trip per model field; batch CanAsync when a
        // wide Entity makes it measurable.
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var visibleSubs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!await access.CanAsync(applicationId, actorId, groups, "read",
                    $"{entity}.{field.Name}", cancellationToken))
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

        var records = new List<BusinessRecord>();
        // shortcut: unpaged; the Grid ticket adds paging and filter pushdown.
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, data_model_version, data, revision FROM records.business_records
            WHERE application_id = $1 AND entity = $2
            """, conn, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var data = JsonNode.Parse(reader.GetString(2))!.AsObject();
            var stripped = new JsonObject();
            foreach (var (key, value) in data.ToList())
                if (visible.Contains(key))
                    stripped[key] = StripSubs(value, visibleSubs.TryGetValue(key, out var subs) ? subs : null);
            records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped, reader.GetInt32(3)));
        }
        return new RecordQueryResult(RecordOutcome.Ok, records);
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
            if (!await access.CanAsync(applicationId, actorId, groups, "read",
                    $"{entity}.{key}", cancellationToken))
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
        CancellationToken cancellationToken = default, string auditPath = "api")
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
                cancellationToken);
        }
        return await RecordPartnerScope.RunAsync(partnerScope, ConnectionString(), applicationId, actorId, groups,
            (conn, _) => UpdateInTransactionAsync(conn, null, applicationId, actorId,
                groups, entity, id, revision, payload, dataModelVersion, formContent, auditPath,
                cancellationToken));
    }

    private async Task<RecordWriteResult> UpdateInTransactionAsync(
        NpgsqlConnection conn, NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid id, int revision, JsonElement payload,
        int dataModelVersion, string? formContent, string auditPath, CancellationToken cancellationToken)
    {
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

        if (formContent is not null
            && string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
        {
            var rules = FormRules.Apply(formContent, JsonNode.Parse(payload.GetRawText())!.AsObject());
            if (rules.Errors.Count > 0)
                return Invalid(rules.Errors.Select(error => new RecordError(error.Field, error.Message)).ToArray());

            var formCheckData = stored.DeepClone().AsObject();
            foreach (var item in rules.Data)
                formCheckData[item.Key] = item.Value?.DeepClone();
            var formErrors = FormioValidation.ValidateSubmission(formContent, formCheckData);
            if (formErrors.Count > 0)
                return Invalid(formErrors.Select(error => new RecordError(error.Key, error.Rule)).ToArray());

            FormioValidation.CanonicalizeDayValues(formContent, rules.Data);
            FormioValidation.DropButtonValues(formContent, rules.Data);
            using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
            payload = filtered.RootElement.Clone();
        }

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
                    property.Value, stored[property.Name] as JsonArray, unwritable, cancellationToken);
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

    private static RecordWriteResult Invalid(params RecordError[] errors) =>
        new(RecordOutcome.Invalid, Errors: errors);

    public async Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var model = await LatestVersionAsync(conn, applicationId, entity, cancellationToken);
            IReadOnlyList<DataModelField>? definitions = model?.Fields.Select(field => new DataModelField(
                field.Name, field.Type, field.Required,
                field.Min, field.Max, field.MinLength, field.MaxLength, field.Format,
                field.Precision, field.Scale, field.RequiredLanguages,
                field.MinRows, field.MaxRows, field.Fields)).ToArray();
            return definitions;
        });

    public Task<string?> GetLatestDefinitionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken = default)
        => ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, conn =>
            LatestDefinitionJsonAsync(conn, applicationId, entity, cancellationToken));

    public Task<Guid?> GetPartnerOwnerAsync(Guid applicationId, Guid recordId,
        CancellationToken cancellationToken = default)
        => ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT partner_owner_id FROM records.business_records WHERE application_id = $1 AND id = $2",
                    conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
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

    // The newest stored Data Model Version, for the Publish-time Form binding check only
    // (GetFieldDefinitionsAsync, #63): no Runtime path resolves "latest" (#211).
    private static async Task<(int Version, IReadOnlyList<DataModelField> Fields)?> LatestVersionAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT version, definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2
            ORDER BY version DESC LIMIT 1
            """,
            conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return (reader.GetInt32(0), DataModelDefinition.Parse(reader.GetString(1)));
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
                if (!missing) continue;
                if (field.Type == "localisedText")
                    ValidateLocalised(errors, field, null, field.Name);
                else if (field.Required)
                    errors.Add(new RecordError(field.Name, "Required."));
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null)
            {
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

    private async Task CheckUnwritableSubsAsync(
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string entity,
        DataModelField field, JsonElement rows, JsonArray? storedRows,
        List<string> unwritable, CancellationToken cancellationToken)
    {
        var subs = field.Fields ?? [];
        var storedById = storedRows?.OfType<JsonObject>()
            .Where(row => row["_rowId"]?.GetValueKind() == JsonValueKind.String)
            .GroupBy(row => row["_rowId"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)
            ?? new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var grants = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var storedRow = row.TryGetProperty("_rowId", out var id) && Guid.TryParse(id.GetString(), out var rowId)
                && storedById.TryGetValue(rowId.ToString(), out var existing) ? existing : null;
            foreach (var property in row.EnumerateObject())
            {
                var sub = subs.FirstOrDefault(candidate => candidate.Name == property.Name);
                if (sub is null) continue;
                if (storedRow is not null
                    && JsonNode.DeepEquals(storedRow[property.Name], CanonicalValue(sub, property.Value)))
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

public static class RecordsModuleRegistration
{
    public static IServiceCollection AddRecordsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.AddSingleton<IRecords>(sp =>
            new RecordsModule(() => connectionString(sp), sp.GetRequiredService<IAccess>(),
                sp.GetRequiredService<IPartnerScope>()));
        // #80: Submission Receipts share the Records schema and its RLS.
        services.AddSingleton<ISubmissions>(sp => new SubmissionsModule(
            () => connectionString(sp), sp.GetRequiredService<IPartnerScope>(),
            sp.GetRequiredService<IRecords>()));
        // #79: uploads, authorized downloads and the scan-state poll share the Records
        // schema and its RLS; the host provides the object store (SeaweedFS in production).
        services.AddSingleton<IAttachments>(sp =>
            new AttachmentsModule(() => connectionString(sp), sp.GetRequiredService<IAccess>(),
                sp.GetRequiredService<IPartnerScope>(), sp.GetRequiredService<IAttachmentStore>()));
        return services;
    }
}
