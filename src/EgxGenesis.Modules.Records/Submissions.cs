using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public sealed record SubmissionAttachment(string Field, string Name, string Sha256);

public sealed record SubmissionReceipt(
    Guid Id, Guid ApplicationId, Guid RecordId, int SubmissionNo, string ReceiptRef,
    DateTimeOffset SubmittedAt, string ContentSha256, string SubmittedBy,
    JsonObject Data, JsonArray Attachments, Guid? HumanTaskId = null)
{
    /// <summary>The Receipt with step-hidden fields (#400) removed from its data and
    /// Attachments. The content hash still covers the whole frozen snapshot.</summary>
    public SubmissionReceipt WithoutFields(IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0)
            return this;
        var data = new JsonObject();
        foreach (var (key, value) in Data)
            data[key] = value?.DeepClone();
        FormioSchema.RemoveHiddenFields(data, hidden);
        var attachments = new JsonArray();
        foreach (var item in Attachments)
            if (item?["field"]?.GetValue<string>() is not { } field || !hidden.Contains(field))
                attachments.Add(item?.DeepClone());
        return this with { Data = data, Attachments = attachments };
    }
}

/// <summary>A Form Submission attachment value is missing, not Clean, or lacks a
/// lowercase SHA-256 (issue #80). Completing the step is refused with invalid_attachment.</summary>
public sealed class InvalidSubmissionAttachmentException(string field)
    : Exception($"The Attachment in field \"{field}\" is not a Clean, hashed Attachment.")
{
    public string Field { get; } = field;
}

// Immutable Form Submissions and Submission Receipts (ADR-0029, issue #80). FreezeAsync
// runs inside the caller's shared transaction so the record update, the task completion,
// the Submission and its audit row commit or roll back together (ADR-0053).
public interface ISubmissions
{
    /// <summary>Freezes the Business Record's current data and Clean Attachments as the next
    /// numbered Submission for this Human Task, writes submission.created to the audit and
    /// returns its Receipt, all inside <paramref name="transaction"/>.</summary>
    Task<SubmissionReceipt> FreezeAsync(ApplicationTransaction transaction, Guid applicationId,
        Guid actorId, Guid humanTaskId, CancellationToken cancellationToken = default);

    /// <summary>The stored Receipt for a submitter or a caller who may read the Business
    /// Record; null for another Partner, an unreadable record or a missing number.</summary>
    Task<SubmissionReceipt?> GetAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, Guid recordId, int submissionNo, CancellationToken cancellationToken = default);

    /// <summary>The stored Receipts of a Business Record the caller submitted or may read,
    /// newest first. An Attachment is kept only while its scan state is Clean (#241).</summary>
    Task<IReadOnlyList<SubmissionReceipt>> ListAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid recordId, int take = 100,
        CancellationToken cancellationToken = default);

    /// <summary>The Receipt already frozen for this Human Task, if any (a replay).</summary>
    Task<SubmissionReceipt?> GetByTaskAsync(Guid applicationId, Guid humanTaskId,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the Business Record has any frozen Submission, under the caller's
    /// Application and Partner scope; a withdrawal after submission is refused (#80).</summary>
    Task<bool> HasSubmissionsAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        Guid recordId, CancellationToken cancellationToken = default);
}

internal sealed class SubmissionsModule(Func<string> connectionString, IPartnerScope partnerScope,
    IRecords records) : ISubmissions
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task<SubmissionReceipt> FreezeAsync(ApplicationTransaction transaction, Guid applicationId,
        Guid actorId, Guid humanTaskId, CancellationToken cancellationToken = default)
    {
        // Each module touches only its own schema; the caller opened the shared egx_app
        // transaction, so switch roles around the task and record reads (ADR-0053).
        transaction.SetRole("egx_workflows");
        Guid recordId;
        string formKey;
        int formVersion;
        await using (var task = new NpgsqlCommand(
            """
            SELECT record_id, form_key, form_version
            FROM workflows.human_tasks
            WHERE application_id = $1 AND id = $2
            """, transaction.Connection, transaction.Transaction))
        {
            task.Parameters.AddWithValue(applicationId);
            task.Parameters.AddWithValue(humanTaskId);
            await using var reader = await task.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The Human Task to submit does not exist.");
            recordId = reader.GetGuid(0);
            formKey = reader.GetString(1);
            formVersion = reader.GetInt32(2);
        }

        transaction.SetRole("egx_records");
        string entity;
        int dataModelVersion;
        string dataText;
        Guid? partnerOwner;
        await using (var record = new NpgsqlCommand(
            """
            SELECT entity, data_model_version, data::text, partner_owner_id
            FROM records.business_records
            WHERE application_id = $1 AND id = $2
            """, transaction.Connection, transaction.Transaction))
        {
            record.Parameters.AddWithValue(applicationId);
            record.Parameters.AddWithValue(recordId);
            await using var reader = await record.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The Business Record of the Submission Point does not exist.");
            entity = reader.GetString(0);
            dataModelVersion = reader.GetInt32(1);
            dataText = reader.GetString(2);
            partnerOwner = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        }

        string? definition = null;
        await using (var model = new NpgsqlCommand(
            """
            SELECT definition::text FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 AND version = $3
            """, transaction.Connection, transaction.Transaction))
        {
            model.Parameters.AddWithValue(applicationId);
            model.Parameters.AddWithValue(entity);
            model.Parameters.AddWithValue(dataModelVersion);
            definition = await model.ExecuteScalarAsync(cancellationToken) as string;
        }

        var fields = FieldTypes(definition);
        var data = JsonNode.Parse(dataText)!.AsObject();
        var attachmentFields = new List<(string Field, Guid Id)>();
        foreach (var (name, type) in fields)
        {
            if (type != "attachment") continue;
            if (!data.TryGetPropertyValue(name, out var value) || value is null) continue;
            if (value.GetValueKind() != JsonValueKind.String
                || !Guid.TryParse(value.GetValue<string>(), out var attachmentId))
                throw new InvalidSubmissionAttachmentException(name);
            attachmentFields.Add((name, attachmentId));
        }

        var attachments = new JsonArray();
        if (attachmentFields.Count > 0)
        {
            var rows = new Dictionary<Guid, (string FileName, string Sha256, string ScanState)>();
            await using (var read = new NpgsqlCommand(
                """
                SELECT id, file_name, sha256, scan_state
                FROM records.attachments
                WHERE application_id = $1 AND id = ANY($2)
                """, transaction.Connection, transaction.Transaction))
            {
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(attachmentFields.Select(entry => entry.Id).Distinct().ToArray());
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    rows[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2), reader.GetString(3));
            }
            foreach (var (field, id) in attachmentFields)
            {
                if (!rows.TryGetValue(id, out var row) || row.ScanState != "Clean" || !IsSha256(row.Sha256))
                    throw new InvalidSubmissionAttachmentException(field);
                attachments.Add(new JsonObject
                {
                    ["field"] = field,
                    ["name"] = row.FileName,
                    ["sha256"] = row.Sha256,
                });
            }
        }

        // #157 decided labels are snapshotted into the Submission. The record data is
        // copied verbatim, so any reference/lookup label already resolved on the record
        // stays frozen exactly as submitted, and later edits never change it.
        var dataJson = data.ToJsonString();
        var attachmentsJson = attachments.ToJsonString();
        SubmissionReceipt receipt;
        await using (var insert = new NpgsqlCommand(
            """
            WITH allocated AS (
                INSERT INTO records.submission_counters (application_id, last_no)
                VALUES ($1, 1)
                ON CONFLICT (application_id) DO UPDATE
                    SET last_no = records.submission_counters.last_no + 1
                RETURNING last_no
            )
            INSERT INTO records.form_submissions
                (id, application_id, partner_owner_id, submission_no, record_id, human_task_id,
                 form_key, form_version, data, attachments, content_sha256, submitted_by, submitted_at,
                 receipt_ref)
            SELECT $2::uuid, $1::uuid, $3::uuid, allocated.last_no, $4::uuid, $5::uuid,
                   $6::text, $7::integer, $8::jsonb, $9::jsonb,
                   encode(public.digest(
                       jsonb_build_array($4::uuid, $6::text, $7::integer, $8::jsonb, $9::jsonb)::text,
                       'sha256'), 'hex'),
                   $10::text, now(),
                   'EGX-' || substr(replace($1::uuid::text, '-', ''), 1, 8) || '-'
                     || to_char(now() AT TIME ZONE 'UTC', 'YYYY') || '-'
                     || lpad(allocated.last_no::text, 6, '0')
            FROM allocated
            RETURNING id, application_id, record_id, submission_no, receipt_ref, submitted_at,
                      content_sha256, submitted_by, data::text, attachments::text, human_task_id
            """, transaction.Connection, transaction.Transaction))
        {
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(Guid.NewGuid());
            insert.Parameters.AddWithValue(partnerOwner is { } owner ? owner : DBNull.Value);
            insert.Parameters.AddWithValue(recordId);
            insert.Parameters.AddWithValue(humanTaskId);
            insert.Parameters.AddWithValue(formKey);
            insert.Parameters.AddWithValue(formVersion);
            insert.Parameters.AddWithValue(dataJson);
            insert.Parameters.AddWithValue(attachmentsJson);
            insert.Parameters.AddWithValue(actorId.ToString());
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The Form Submission was not stored.");
            receipt = ReadReceipt(reader);
        }

        // ADR-0023 / ADR-0053: the audit row commits in the same transaction; a failure here
        // rolls back the record update, the task completion and the Submission together.
        await using (var audit = new NpgsqlCommand(
            """
            SELECT audit.append('submission.created', $1, jsonb_build_object(
                'submissionId', $2::uuid,
                'receiptRef', $3::text,
                'contentSha256', $4::text,
                'recordId', $5::uuid))
            """, transaction.Connection, transaction.Transaction))
        {
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(receipt.Id);
            audit.Parameters.AddWithValue(receipt.ReceiptRef);
            audit.Parameters.AddWithValue(receipt.ContentSha256);
            audit.Parameters.AddWithValue(receipt.RecordId);
            await audit.ExecuteScalarAsync(cancellationToken);
        }
        return receipt;
    }

    public async Task<SubmissionReceipt?> GetAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid recordId, int submissionNo,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        var receipt = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT s.id, s.application_id, s.record_id, s.submission_no, s.receipt_ref,
                           s.submitted_at, s.content_sha256, s.submitted_by, s.data::text,
                           s.attachments::text, s.human_task_id
                    FROM records.form_submissions s
                    JOIN records.business_records r
                      ON r.application_id = s.application_id AND r.id = s.record_id
                    WHERE s.application_id = $1 AND s.record_id = $2
                      AND s.submission_no = $3 AND r.entity = $4
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                cmd.Parameters.AddWithValue(submissionNo);
                cmd.Parameters.AddWithValue(entity);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken) ? ReadReceipt(reader) : null;
            }, groups);

        if (receipt is null)
            return null;
        var read = await records.GetAsync(applicationId, actorId, groups, entity, recordId, cancellationToken);
        var submitter = string.Equals(receipt.SubmittedBy, actorId.ToString(), StringComparison.Ordinal);
        if (read.Outcome != RecordOutcome.Ok && !submitter)
            return null;
        return OnlyReadable(receipt, read);
    }

    public async Task<IReadOnlyList<SubmissionReceipt>> ListAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, Guid recordId, int take = 100,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        if (take < 1)
            return [];
        var read = await records.GetAsync(applicationId, actorId, groups, entity, recordId, cancellationToken);
        var canRead = read.Outcome == RecordOutcome.Ok;
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        var receipts = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT s.id, s.application_id, s.record_id, s.submission_no, s.receipt_ref,
                           s.submitted_at, s.content_sha256, s.submitted_by, s.data::text,
                           s.attachments::text, s.human_task_id
                    FROM records.form_submissions s
                    JOIN records.business_records r
                      ON r.application_id = s.application_id AND r.id = s.record_id
                    WHERE s.application_id = $1 AND s.record_id = $2 AND r.entity = $3
                      AND ($4 OR s.submitted_by = $5)
                    ORDER BY s.submission_no DESC
                    LIMIT $6
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                cmd.Parameters.AddWithValue(entity);
                cmd.Parameters.AddWithValue(canRead);
                cmd.Parameters.AddWithValue(actorId.ToString());
                cmd.Parameters.AddWithValue(take);
                var rows = new List<SubmissionReceipt>();
                await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                    while (await reader.ReadAsync(cancellationToken))
                        rows.Add(ReadReceipt(reader));

                // #241: only a Clean Attachment is offered for download, so a Quarantined,
                // Infected or Failed one is absent from a read, never a disabled row. The id,
                // size and stored type come from the row the authorized download serves.
                var ids = rows.SelectMany(FrozenAttachments).Select(entry => entry.Id).Distinct().ToArray();
                if (ids.Length == 0)
                    return (IReadOnlyList<SubmissionReceipt>)rows;
                var clean = new Dictionary<Guid, (long Size, string ContentType)>();
                await using (var files = new NpgsqlCommand(
                    """
                    SELECT id, size_bytes, stored_content_type
                    FROM records.attachments
                    WHERE application_id = $1 AND id = ANY($2) AND scan_state = 'Clean'
                    """, conn))
                {
                    files.Parameters.AddWithValue(applicationId);
                    files.Parameters.AddWithValue(ids);
                    await using var reader = await files.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        clean[reader.GetGuid(0)] = (reader.GetInt64(1), reader.GetString(2));
                }
                return rows.Select(receipt =>
                {
                    var attachments = new JsonArray();
                    foreach (var (item, id) in FrozenAttachments(receipt))
                        if (clean.TryGetValue(id, out var file))
                        {
                            var link = item.DeepClone().AsObject();
                            link["id"] = id;
                            link["size"] = file.Size;
                            link["contentType"] = file.ContentType;
                            attachments.Add(link);
                        }
                    return receipt with { Attachments = attachments };
                }).ToList();
            }, groups);
        return receipts.Select(receipt => OnlyReadable(receipt, read)).ToList();
    }

    public async Task<bool> HasSubmissionsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid recordId, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT EXISTS (
                        SELECT 1 FROM records.form_submissions
                        WHERE application_id = $1 AND record_id = $2)
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            }, groups);
    }

    public Task<SubmissionReceipt?> GetByTaskAsync(Guid applicationId, Guid humanTaskId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT id, application_id, record_id, submission_no, receipt_ref, submitted_at,
                           content_sha256, submitted_by, data::text, attachments::text, human_task_id
                    FROM records.form_submissions
                    WHERE application_id = $1 AND human_task_id = $2
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(humanTaskId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken) ? ReadReceipt(reader) : null;
            });

    // The Attachment id behind each frozen entry: the frozen data holds it in the entry's field.
    private static IEnumerable<(JsonObject Item, Guid Id)> FrozenAttachments(SubmissionReceipt receipt)
    {
        foreach (var item in receipt.Attachments)
            if (item is JsonObject entry && entry["field"]?.GetValue<string>() is { } field
                && receipt.Data[field]?.GetValueKind() == JsonValueKind.String
                && Guid.TryParse(receipt.Data[field]!.GetValue<string>(), out var id))
                yield return (entry, id);
    }

    // ADR-0047: a field the caller holds no read grant for never leaves Records, so the frozen
    // data and Attachments of a Receipt keep only the fields the caller may read now. The
    // content hash still covers the whole snapshot.
    private static SubmissionReceipt OnlyReadable(SubmissionReceipt receipt, RecordReadResult read)
    {
        var readable = read.Record?.Data ?? [];
        var data = new JsonObject();
        foreach (var (key, value) in receipt.Data)
            if (readable.ContainsKey(key))
                data[key] = value?.DeepClone();
        var attachments = new JsonArray();
        foreach (var item in receipt.Attachments)
            if (item?["field"]?.GetValue<string>() is { } field && readable.ContainsKey(field))
                attachments.Add(item.DeepClone());
        return receipt with { Data = data, Attachments = attachments };
    }

    private static SubmissionReceipt ReadReceipt(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
            reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6),
            reader.GetString(7), JsonNode.Parse(reader.GetString(8))!.AsObject(),
            JsonNode.Parse(reader.GetString(9))!.AsArray(),
            reader.IsDBNull(10) ? null : reader.GetGuid(10));

    private static IReadOnlyList<(string Name, string Type)> FieldTypes(string? definition)
    {
        if (string.IsNullOrWhiteSpace(definition))
            return [];
        using var document = JsonDocument.Parse(definition);
        if (!document.RootElement.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
            return [];
        var parsed = new List<(string, string)>();
        foreach (var field in fields.EnumerateArray())
            if (field.ValueKind == JsonValueKind.Object
                && field.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && field.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                parsed.Add((name.GetString()!, type.GetString()!));
        return parsed;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
