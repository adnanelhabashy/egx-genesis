using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>
/// Issue #80 (ADR-0029): a Submission Point freezes a numbered, immutable Form Submission
/// with the server UTC time, content hash and Clean Attachment hashes, returns its Receipt,
/// writes submission.created to the audit, and refuses withdrawal or mutation afterwards.
/// </summary>
[Collection("Postgres")]
public sealed class SubmissionsTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("66666666-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("66666666-0000-0000-0000-00000000000b");
    private static readonly Guid Actor = Guid.Parse("66666666-0000-0000-0000-0000000000a0");
    private static readonly Guid Examiner = Guid.Parse("66666666-0000-0000-0000-0000000000a1");
    private static readonly Guid PartnerUserA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1");
    private static readonly Guid PartnerUserB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb2");
    private static readonly Guid PartnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PartnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private const string Entity = "Disclosure";
    private const string FormKey = "review";
    private const string FormSchema =
        """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note"}]}""";
    private const string DataModel =
        """{"fields":[{"name":"note","type":"string"},{"name":"deed","type":"attachment"}]}""";

    [Fact]
    public async Task Return_then_resubmit_gets_the_next_number()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor, priorSubmissions: 3);
        var returned = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Return);
        Assert.Equal(4, returned.Receipt!.SubmissionNo);
        var replay = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 2, HumanTaskOutcomes.Return);
        Assert.Equal(returned.Receipt.Id, replay.Receipt!.Id);
        Assert.Equal(4, replay.Receipt.SubmissionNo);
        Assert.Equal(4L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.form_submissions WHERE application_id = '{AppA}'"));
        var fourth = await db.AdminQuerySingleAsync<string>(
            $"SELECT content_sha256 FROM records.form_submissions WHERE application_id = '{AppA}' AND submission_no = 4");
        var resubmitted = await Workflows().CompleteTask(
            AppA, await AddSubmissionPointTaskAsync(seed.RecordId), Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(5, resubmitted.Receipt!.SubmissionNo);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, await StoredSubmissionNumbersAsync(AppA));
        Assert.Equal(fourth, await db.AdminQuerySingleAsync<string>(
            $"SELECT content_sha256 FROM records.form_submissions WHERE application_id = '{AppA}' AND submission_no = 4"));
    }

    [Fact]
    public async Task Receipt_fields_match_stored()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var attachmentId = Guid.NewGuid();
        const string sha = "a3f1c2e4d5b60718293a4b5c6d7e8f909f2c4e7a1b3d5f6081a2c3e4d5f60718";
        await AdminExecuteAsync(
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, stored_content_type, size_bytes,
                 sha256, scan_state, storage_key, uploaded_by)
            VALUES ($1, $2, $3, 'deed', 'deed.pdf', 'application/pdf', 10, $4, 'Clean', $5, $6)
            """, attachmentId, AppA, seed.RecordId, sha, $"clean/{AppA:N}/{attachmentId:N}", Actor);
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$"""{"note":"Filed","deed":"{{attachmentId}}"}""", seed.RecordId);

        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var receipt = completed.Receipt!;

        var stored = Assert.Single(await db.AdminQueryAsync(
            $"""
            SELECT id, application_id, record_id, submission_no, receipt_ref, submitted_at,
                   content_sha256, submitted_by, data::text, attachments::text
            FROM records.form_submissions
            WHERE application_id = '{AppA}' AND submission_no = 1
            """,
            reader => new
            {
                Id = reader.GetGuid(0), ApplicationId = reader.GetGuid(1), RecordId = reader.GetGuid(2),
                SubmissionNo = reader.GetInt32(3), ReceiptRef = reader.GetString(4),
                SubmittedAt = reader.GetFieldValue<DateTimeOffset>(5), ContentSha256 = reader.GetString(6),
                SubmittedBy = reader.GetString(7), Data = reader.GetString(8), Attachments = reader.GetString(9),
            }));
        Assert.Equal(stored.Id, receipt.Id);
        Assert.Equal(stored.ApplicationId, receipt.ApplicationId);
        Assert.Equal(stored.RecordId, receipt.RecordId);
        Assert.Equal(stored.SubmissionNo, receipt.SubmissionNo);
        Assert.Equal(stored.ReceiptRef, receipt.ReceiptRef);
        Assert.Equal(stored.SubmittedAt, receipt.SubmittedAt);
        Assert.Equal(stored.ContentSha256, receipt.ContentSha256);
        Assert.Equal(stored.SubmittedBy, receipt.SubmittedBy);
        Assert.Equal(TimeSpan.Zero, receipt.SubmittedAt.Offset);
        Assert.Equal(Actor.ToString(), receipt.SubmittedBy);
        Assert.Equal(
            $"EGX-{AppA.ToString("N")[..8]}-{receipt.SubmittedAt.UtcDateTime:yyyy}-000001",
            receipt.ReceiptRef);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored.Data), receipt.Data));
        Assert.Equal("Filed", receipt.Data["note"]!.GetValue<string>());
        var attachment = Assert.Single(receipt.Attachments)!.AsObject();
        Assert.Equal("deed", attachment["field"]!.GetValue<string>());
        Assert.Equal("deed.pdf", attachment["name"]!.GetValue<string>());
        Assert.Equal(sha, attachment["sha256"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored.Attachments), receipt.Attachments));

        // The stored content hash is the documented recipe over the frozen fields.
        var recomputed = await AdminScalarAsync<string>(
            $"""
            SELECT encode(public.digest(
                       jsonb_build_array(record_id, form_key, form_version, data, attachments)::text,
                       'sha256'), 'hex')
            FROM records.form_submissions
            WHERE application_id = '{AppA}' AND submission_no = 1
            """);
        Assert.Equal(recomputed, receipt.ContentSha256);
        Assert.Matches("^[0-9a-f]{64}$", receipt.ContentSha256);

        // An internal Examiner who may read the record sees the same frozen snapshot.
        var examined = await Submissions().GetAsync(AppA, Examiner, [], Entity, seed.RecordId, 1);
        Assert.NotNull(examined);
        Assert.Equal(receipt.Id, examined!.Id);
        Assert.Equal(receipt.ContentSha256, examined.ContentSha256);
    }

    [Fact]
    public async Task Audit_has_submission()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        var receipt = completed.Receipt!;

        var row = Assert.Single(await db.AdminQueryAsync(
            $"""
            SELECT actor, details->>'submissionId', details->>'receiptRef',
                   details->>'contentSha256', details->>'recordId'
            FROM audit.audit_records
            WHERE event_type = 'submission.created' AND details->>'submissionId' = '{receipt.Id}'
            """,
            reader => new
            {
                Actor = reader.GetString(0), SubmissionId = reader.GetString(1), ReceiptRef = reader.GetString(2),
                ContentSha256 = reader.GetString(3), RecordId = reader.GetString(4),
            }));
        Assert.Equal(Actor.ToString(), row.Actor);
        Assert.Equal(receipt.Id.ToString(), row.SubmissionId);
        Assert.Equal(receipt.ReceiptRef, row.ReceiptRef);
        Assert.Equal(receipt.ContentSha256, row.ContentSha256);
        Assert.Equal(receipt.RecordId.ToString(), row.RecordId);
    }

    [Fact]
    public async Task Crash_leaves_neither()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        await AdminExecuteAsync("ALTER TABLE records.form_submissions DROP CONSTRAINT IF EXISTS reject_submission_for_test");
        await AdminExecuteAsync(
            "ALTER TABLE records.form_submissions ADD CONSTRAINT reject_submission_for_test CHECK (false)");
        try
        {
            using var data = JsonDocument.Parse("""{"note":"Changed by step"}""");
            await Assert.ThrowsAsync<PostgresException>(() =>
                Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept, data.RootElement));
        }
        finally
        {
            await AdminExecuteAsync(
                "ALTER TABLE records.form_submissions DROP CONSTRAINT IF EXISTS reject_submission_for_test");
        }

        // The record update, the task completion, the outbox row and the Submission all rolled back.
        Assert.Equal("Filed:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT data->>'note' || ':' || revision FROM records.business_records WHERE id = '{seed.RecordId}'"));
        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"""
            SELECT count(*) FROM records.form_submissions
            WHERE application_id = '{AppA}' AND record_id = '{seed.RecordId}'
            """));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"""
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'record.updated' AND details->>'recordId' = '{seed.RecordId}'
            """));
    }

    [Fact]
    public async Task Label_snapshot_matches_decision()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var target = Guid.Parse("12121212-0000-0000-0000-000000000001");
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$$"""{"note":"Filed","examiner":{"id":"{{{target}}}","label":"Old Examiner"}}""",
            seed.RecordId);

        // #157 decided yes: the label shown at submit time is snapshotted in the Submission.
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        var snapshot = completed.Receipt!.Data["examiner"]!.AsObject();
        Assert.Equal(target.ToString(), snapshot["id"]!.GetValue<string>());
        Assert.Equal("Old Examiner", snapshot["label"]!.GetValue<string>());

        // Later renames of the source do not rewrite the frozen snapshot.
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$$"""{"note":"Filed","examiner":{"id":"{{{target}}}","label":"New Examiner"}}""",
            seed.RecordId);
        Assert.Equal("Old Examiner", await db.AdminQuerySingleAsync<string>(
            $"""
            SELECT data->'examiner'->>'label' FROM records.form_submissions
            WHERE application_id = '{AppA}' AND record_id = '{seed.RecordId}' AND submission_no = 1
            """));
        Assert.Equal("Old Examiner", (await Submissions().GetAsync(AppA, Actor, [], Entity, seed.RecordId, 1))!
            .Data["examiner"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task Receipt_hides_fields_the_caller_cannot_read()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var attachmentId = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, stored_content_type, size_bytes,
                 sha256, scan_state, storage_key, uploaded_by)
            VALUES ($1, $2, $3, 'deed', 'deed.pdf', 'application/pdf', 10, $4, 'Clean', $5, $6)
            """, attachmentId, AppA, seed.RecordId, new string('a', 64), $"clean/{AppA:N}/{attachmentId:N}", Actor);
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$"""{"note":"Filed","deed":"{{attachmentId}}"}""", seed.RecordId);
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

        // The clerk role may read `note` but not `deed` (SeedAccessAsync); the Receipt keeps
        // the same boundary for the submitter and for another reader.
        foreach (var caller in new[] { Actor, Examiner })
        {
            var receipt = (await Submissions().GetAsync(AppA, caller, [], Entity, seed.RecordId, 1))!;
            Assert.Equal("Filed", receipt.Data["note"]!.GetValue<string>());
            Assert.False(receipt.Data.ContainsKey("deed"));
            Assert.Empty(receipt.Attachments);
            Assert.Equal(completed.Receipt!.ContentSha256, receipt.ContentSha256);
            var listed = Assert.Single(await Submissions().ListAsync(AppA, caller, [], Entity, seed.RecordId));
            Assert.False(listed.Data.ContainsKey("deed"));
        }
    }

    [Fact]
    public async Task Receipt_foreign_partner_is_404()
    {
        await db.ResetDataAsync();
        await SeedPartnerAsync(PartnerA, PartnerUserA);
        await SeedPartnerAsync(PartnerB, PartnerUserB);
        var seed = await SeedSubmissionPointAsync(AppA, PartnerUserA, partnerOwnerId: PartnerA);
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, PartnerUserA, [], 1,
            HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

        Assert.NotNull(await Submissions().GetAsync(AppA, PartnerUserA, [], Entity, seed.RecordId, 1));
        Assert.Null(await Submissions().GetAsync(AppA, PartnerUserB, [], Entity, seed.RecordId, 1));
    }

    [Fact]
    public async Task Earlier_submissions_never_modified()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteRecordsAsync(AppA, "UPDATE records.form_submissions SET data = '{}'::jsonb"));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteRecordsAsync(AppA, "DELETE FROM records.form_submissions"));
        Assert.Equal("42501", delete.SqlState);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.form_submissions WHERE application_id = '{AppA}'"));
    }

    [Fact]
    public async Task Submission_of_other_partner_denied_by_rls()
    {
        await db.ResetDataAsync();
        await SeedPartnerAsync(PartnerA, PartnerUserA);
        await SeedPartnerAsync(PartnerB, PartnerUserB);
        var seed = await SeedSubmissionPointAsync(AppA, PartnerUserA, partnerOwnerId: PartnerA);
        var completed = await Workflows().CompleteTask(AppA, seed.TaskId, PartnerUserA, [], 1,
            HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

        await using var conn = new NpgsqlConnection(SharedTablesFixture.ConnectionStringFor("records"));
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await DeclareAsync(conn, tx, "app.application_id", AppA.ToString());
        // Missing app.partner_mode fails closed on the RESTRICTIVE policy.
        await using (var select = new NpgsqlCommand(
            "SELECT count(*) FROM records.form_submissions", conn, tx))
            Assert.Equal(0L, await select.ExecuteScalarAsync());

        await DeclareAsync(conn, tx, "app.partner_mode", "partner");
        await DeclareAsync(conn, tx, "app.partner_id", PartnerB.ToString());
        await using (var select = new NpgsqlCommand(
            "SELECT count(*) FROM records.form_submissions", conn, tx))
            Assert.Equal(0L, await select.ExecuteScalarAsync());

        await DeclareAsync(conn, tx, "app.partner_id", PartnerA.ToString());
        await using (var select = new NpgsqlCommand(
            "SELECT count(*) FROM records.form_submissions", conn, tx))
            Assert.Equal(1L, await select.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Completion_with_missing_or_unclean_attachment_is_refused()
    {
        await db.ResetDataAsync();
        var seed = await SeedSubmissionPointAsync(AppA, Actor);
        var missing = Guid.NewGuid();
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$"""{"note":"Filed","deed":"{{missing}}"}""", seed.RecordId);
        var refused = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Invalid, refused.Status);
        var error = Assert.Single(refused.Errors!);
        Assert.Equal("deed", error.Field);
        Assert.Equal("invalid_attachment", error.Message);
        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.form_submissions WHERE application_id = '{AppA}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));

        // A quarantined Attachment is refused just like a missing one.
        var quarantined = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, stored_content_type, size_bytes,
                 sha256, scan_state, storage_key, uploaded_by)
            VALUES ($1, $2, $3, 'deed', 'deed.pdf', 'application/pdf', 10, $4, 'Quarantined', $5, $6)
            """, quarantined, AppA, seed.RecordId, new string('b', 64),
            $"quarantine/{AppA:N}/{quarantined:N}", Actor);
        await AdminExecuteAsync(
            "UPDATE records.business_records SET data = $1::jsonb WHERE id = $2",
            $$"""{"note":"Filed","deed":"{{quarantined}}"}""", seed.RecordId);
        var unclean = await Workflows().CompleteTask(AppA, seed.TaskId, Actor, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Invalid, unclean.Status);
        Assert.Equal("invalid_attachment", Assert.Single(unclean.Errors!).Message);
    }

    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private IWorkflows Workflows() => Services().GetRequiredService<IWorkflows>();

    private ISubmissions Submissions() => Services().GetRequiredService<ISubmissions>();

    private sealed record Seed(Guid TaskId, Guid RecordId);

    private async Task<Seed> SeedSubmissionPointAsync(Guid applicationId, Guid actorId,
        int priorSubmissions = 0, Guid? partnerOwnerId = null)
    {
        var recordId = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', $2, 1, 0, $3::jsonb, $4)
            """, applicationId, FormKey, FormSchema, Guid.NewGuid());
        await AdminExecuteAsync(
            """
            INSERT INTO records.data_model_versions
                (application_id, entity, version, definition, published_by)
            VALUES ($1, $2, 1, $3::jsonb, $4)
            """, applicationId, Entity, DataModel, Guid.NewGuid());
        await AdminExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version, partner_owner_id)
            VALUES ($1, $2, $3, $4::jsonb, 1, 1, $5)
            """, recordId, applicationId, Entity, """{"note":"Filed"}""",
            partnerOwnerId is { } owner ? owner : DBNull.Value);
        await SeedAccessAsync(applicationId, actorId);

        if (priorSubmissions > 0)
        {
            await AdminExecuteAsync(
                """
                INSERT INTO records.submission_counters (application_id, last_no)
                VALUES ($1, $2)
                ON CONFLICT (application_id) DO UPDATE SET last_no = EXCLUDED.last_no
                """, applicationId, priorSubmissions);
            for (var number = 1; number <= priorSubmissions; number++)
            {
                var priorTask = Guid.NewGuid();
                await AdminExecuteAsync(
                    "INSERT INTO workflows.human_tasks (id, application_id, assignee_id, state) VALUES ($1, $2, $3, 'Completed')",
                    priorTask, applicationId, actorId);
                await AdminExecuteAsync(
                    """
                    INSERT INTO records.form_submissions
                        (id, application_id, partner_owner_id, submission_no, record_id, human_task_id,
                         form_key, form_version, data, attachments, content_sha256, submitted_by, receipt_ref)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, 1, $8::jsonb, '[]'::jsonb, repeat('0', 64), $9, $10)
                    """, Guid.NewGuid(), applicationId,
                    partnerOwnerId is { } priorOwner ? priorOwner : DBNull.Value, number, recordId, priorTask,
                    FormKey, $$"""{"note":"Prior {{number}}"}""", actorId.ToString(),
                    $"PRIOR-{applicationId:N}-{number:D6}");
            }
        }

        var taskId = await Workflows().OpenTask(applicationId, actorId, null, "user", "Submit disclosure",
            $"instance-{Guid.NewGuid():N}", "activity-submit", "execution-1", FormKey, 1, recordId,
            [HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return, HumanTaskOutcomes.Reject],
            isSubmissionPoint: true);
        return new Seed(taskId, recordId);
    }

    private async Task SeedAccessAsync(Guid applicationId, Guid actorId)
    {
        await AdminExecuteAsync(
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2) ON CONFLICT DO NOTHING",
            applicationId, actorId);
        await AdminExecuteAsync(
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2) ON CONFLICT DO NOTHING",
            applicationId, Examiner);
        await AdminExecuteAsync(
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'clerk') ON CONFLICT DO NOTHING",
            applicationId);
        await AdminExecuteAsync(
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'clerk', 'read', $2, ''),
                   ($1, 'clerk', 'read', $2, 'note'),
                   ($1, 'clerk', 'read', $2, 'examiner'),
                   ($1, 'clerk', 'write', $2, 'note')
            ON CONFLICT DO NOTHING
            """, applicationId, Entity);
        await AdminExecuteAsync(
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'clerk', 'user', $2)
            ON CONFLICT DO NOTHING
            """, applicationId, actorId.ToString());
        await AdminExecuteAsync(
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'clerk', 'user', $2)
            ON CONFLICT DO NOTHING
            """, applicationId, Examiner.ToString());
    }

    private async Task SeedPartnerAsync(Guid partnerId, Guid userId)
    {
        await AdminExecuteAsync(
            "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING",
            partnerId, $"partner-{partnerId:N}", $"Partner {partnerId:N}");
        await AdminExecuteAsync(
            "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2) ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id",
            userId, partnerId);
    }

    private Task<Guid> AddSubmissionPointTaskAsync(Guid recordId) =>
        Workflows().OpenTask(AppA, Actor, null, "user", "Submit disclosure again",
            $"instance-{Guid.NewGuid():N}", "activity-submit-again", "execution-1", FormKey, 1, recordId,
            [HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return, HumanTaskOutcomes.Reject],
            isSubmissionPoint: true);

    private async Task<int[]> StoredSubmissionNumbersAsync(Guid applicationId) =>
        (await db.AdminQueryAsync(
            $"SELECT submission_no FROM records.form_submissions WHERE application_id = '{applicationId}' ORDER BY submission_no",
            reader => reader.GetInt32(0))).ToArray();

    private Task<int> ExecuteRecordsAsync(Guid applicationId, string sql) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("records"), applicationId, null,
            PartnerScope.Internal, conn => ExecuteAsync(conn, sql));

    private static async Task DeclareAsync(NpgsqlConnection conn, NpgsqlTransaction transaction,
        string setting, string value)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn, transaction);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await ExecuteAsync(conn, sql, args);
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }
}
