using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

/// <summary>#241: the record page's Submissions and Attachment downloads. The record's read
/// permission and Partner scope decide before any Submission is read, so another Partner's
/// Submission looks exactly like one that does not exist; only a Clean Attachment is
/// offered for download.</summary>
[Collection("Postgres")]
public sealed class RecordSubmissionTests(AuditActionFixture db) : IClassFixture<AuditActionFixture>
{
    private static readonly Guid Reviewer = AuditActionFixture.ReviewerUserId;
    private static readonly Guid Admin = AuditActionFixture.AdminUserId;

    private const string Entity = "Disclosure";
    private const string CleanSha = "9f2c4e7a1b3d5f6081a2c3e4d5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718";
    private const string QuarantinedSha = "a3f1c2e4d5b60718293a4b5c6d7e8f909f2c4e7a1b3d5f6081a2c3e4d5f60718";
    private const string LatestSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task Foreign_partner_submission_404()
    {
        var ownerPartner = Guid.NewGuid();
        var foreignPartner = Guid.NewGuid();
        var seed = await SeedSubmittedDisclosureAsync(ownerPartner);
        await SeedPartnerAsync(ownerPartner, Reviewer);
        await SeedPartnerAsync(foreignPartner, Admin);
        try
        {
            using var own = Client(seed.Origin, "reviewer");
            using var foreign = Client(seed.Origin, "admin");
            using var mine = await own.GetAsync(
                new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions/1"));
            using var theirs = await foreign.GetAsync(
                new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions/1"));
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);

            // The list the record page reads is scoped the same way: 404 with no snapshot or Receipt.
            using var ownList = await own.GetAsync(
                new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions"));
            using var foreignList = await foreign.GetAsync(
                new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions"));
            Assert.Equal(HttpStatusCode.OK, ownList.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, foreignList.StatusCode);
            var body = await foreignList.Content.ReadAsStringAsync();
            Assert.Equal("record_not_found",
                JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain("EGX-", body);
            Assert.DoesNotContain(seed.CleanId.ToString(), body);
        }
        finally
        {
            // The Partner membership would follow the user into every later test in this class.
            foreach (var user in new[] { Reviewer, Admin })
                await AdminExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", user);
        }
    }

    [Fact]
    public async Task Submission_snapshot_visible_to_examiner()
    {
        var seed = await SeedSubmittedDisclosureAsync();
        using var examiner = Client(seed.Origin, "reviewer");

        using var response = await examiner.GetAsync(
            new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items").EnumerateArray().ToArray();
        // Newest first.
        Assert.Equal(new[] { 2, 1 }, items.Select(item => item.GetProperty("submissionNo").GetInt32()));
        var latest = items[0];
        Assert.Equal(TimeSpan.Zero,
            DateTimeOffset.Parse(latest.GetProperty("submittedAt").GetString()!).Offset);
        var receipt = latest.GetProperty("receipt");
        Assert.Equal($"EGX-{seed.ApplicationId.ToString("N")[..8]}-2026-000002",
            receipt.GetProperty("receiptRef").GetString());
        Assert.Equal(LatestSha, receipt.GetProperty("contentSha256").GetString());
        var attachment = Assert.Single(latest.GetProperty("attachments").EnumerateArray());
        Assert.Equal(seed.CleanId, attachment.GetProperty("id").GetGuid());
        Assert.Equal("board-decision.pdf", attachment.GetProperty("fileName").GetString());
        Assert.Equal(184320L, attachment.GetProperty("size").GetInt64());
        Assert.Equal("application/pdf", attachment.GetProperty("contentType").GetString());
        Assert.Equal($"/api/attachments/{seed.CleanId}", attachment.GetProperty("downloadUrl").GetString());
    }

    [Fact]
    public async Task Unclean_file_absent()
    {
        var seed = await SeedSubmittedDisclosureAsync();
        using var examiner = Client(seed.Origin, "reviewer");

        using var response = await examiner.GetAsync(
            new Uri(seed.Origin, $"/api/records/{Entity}/{seed.RecordId}/submissions"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        // A Quarantined Attachment is absent, never a disabled row.
        Assert.DoesNotContain("infected.pdf", json);
        Assert.DoesNotContain(seed.QuarantinedId.ToString(), json);
        var items = JsonDocument.Parse(json).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.All(items, item =>
            Assert.Equal(seed.CleanId, Assert.Single(item.GetProperty("attachments").EnumerateArray())
                .GetProperty("id").GetGuid()));
    }

    private sealed record Seed(Guid ApplicationId, Uri Origin, Guid RecordId, Guid CleanId, Guid QuarantinedId);

    // One Disclosure with two frozen Submissions, each naming a Clean and a Quarantined Attachment.
    private async Task<Seed> SeedSubmittedDisclosureAsync(Guid? partnerOwnerId = null)
    {
        var applicationId = Guid.NewGuid();
        var slug = "sub" + Guid.NewGuid().ToString("N")[..10];
        var recordId = Guid.NewGuid();
        var cleanId = Guid.NewGuid();
        var quarantinedId = Guid.NewGuid();
        object partner = partnerOwnerId is { } owner ? owner : DBNull.Value;

        await AdminExecuteAsync(
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, 'Submissions')",
            applicationId, slug);
        await AdminExecuteAsync(
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'reader')",
            applicationId);
        await AdminExecuteAsync(
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'reader', 'read', $2, ''), ($1, 'reader', 'read', $2, 'note'),
                   ($1, 'reader', 'read', $2, 'deed'), ($1, 'reader', 'read', $2, 'extra')
            """, applicationId, Entity);
        foreach (var user in new[] { Reviewer, Admin })
        {
            await AdminExecuteAsync(
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, user);
            await AdminExecuteAsync(
                "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, 'reader', 'user', $2)",
                applicationId, user.ToString());
        }

        await AdminExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version, partner_owner_id)
            VALUES ($1, $2, $3, $4::jsonb, 1, 1, $5)
            """, recordId, applicationId, Entity,
            $$"""{"note":"Filed","deed":"{{cleanId}}","extra":"{{quarantinedId}}"}""", partner);
        await AdminExecuteAsync(
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, stored_content_type, size_bytes,
                 sha256, scan_state, storage_key, uploaded_by, partner_owner_id)
            VALUES ($1, $2, $3, 'deed', 'board-decision.pdf', 'application/pdf', 184320, $4, 'Clean', $5, $6, $7),
                   ($8, $2, $3, 'extra', 'infected.pdf', 'application/pdf', 4096, $9, 'Quarantined', $10, $6, $7)
            """, cleanId, applicationId, recordId, CleanSha, $"clean/{applicationId:N}/{cleanId:N}", Reviewer, partner,
            quarantinedId, QuarantinedSha, $"quarantine/{applicationId:N}/{quarantinedId:N}");

        var data = $$"""{"note":"Filed","deed":"{{cleanId}}","extra":"{{quarantinedId}}"}""";
        var attachments =
            $$"""[{"field":"deed","name":"board-decision.pdf","sha256":"{{CleanSha}}"},{"field":"extra","name":"infected.pdf","sha256":"{{QuarantinedSha}}"}]""";
        for (var number = 1; number <= 2; number++)
        {
            var taskId = Guid.NewGuid();
            await AdminExecuteAsync(
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, assignee_id, name, workflow_instance_id, activity_id,
                     form_key, form_version, record_id, allowed_outcomes, submission_point)
                VALUES ($1, $2, $3, 'Submit disclosure', $4, 'activity-1', 'review', 1, $5, '{Accept,Return,Reject}', true)
                """, taskId, applicationId, Reviewer, $"instance-{taskId:N}", recordId);
            await AdminExecuteAsync(
                """
                INSERT INTO records.form_submissions
                    (id, application_id, partner_owner_id, submission_no, record_id, human_task_id,
                     form_key, form_version, data, attachments, content_sha256, submitted_by, receipt_ref)
                VALUES ($1, $2, $3, $4, $5, $6, 'review', 1, $7::jsonb, $8::jsonb, $9, $10, $11)
                """, Guid.NewGuid(), applicationId, partner, number, recordId, taskId, data, attachments,
                number == 2 ? LatestSha : new string('a', 64), Reviewer.ToString(),
                $"EGX-{applicationId.ToString("N")[..8]}-2026-{number:D6}");
        }

        return new Seed(applicationId, new Uri($"https://{slug}.egx.test"), recordId, cleanId, quarantinedId);
    }

    private async Task SeedPartnerAsync(Guid partnerId, Guid userId)
    {
        await AdminExecuteAsync("INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner')",
            partnerId, $"partner-{partnerId:N}");
        await AdminExecuteAsync("INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)",
            userId, partnerId);
    }

    private HttpClient Client(Uri origin, string role)
    {
        var client = db.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = origin });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    private async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
