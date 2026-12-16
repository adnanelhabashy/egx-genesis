using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#80 over HTTP: completing a Submission Point returns its Receipt, the Receipt
/// route serves the submitter only, and withdrawal after a frozen Submission is 409.</summary>
[Collection("Postgres")]
public sealed class SubmissionsEndpointTests(AuditActionFixture db) : IClassFixture<AuditActionFixture>
{
    private static readonly Guid Reviewer = AuditActionFixture.ReviewerUserId;

    [Fact]
    public async Task Completion_returns_receipt_and_receipt_route_is_404_for_non_readers()
    {
        var applicationId = Guid.NewGuid();
        var slug = "sub" + Guid.NewGuid().ToString("N")[..10];
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await AdminExecuteAsync(
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, 'Submissions')",
            applicationId, slug);
        await AdminExecuteAsync(
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
            applicationId, Reviewer);
        // Deny by default: the Reviewer sees the record's `note` field only with a read grant.
        await AdminExecuteAsync(
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'reader')", applicationId);
        await AdminExecuteAsync(
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'reader', 'read', 'Disclosure', ''), ($1, 'reader', 'read', 'Disclosure', 'note')
            """, applicationId);
        await AdminExecuteAsync(
            "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, 'reader', 'user', $2)",
            applicationId, Reviewer.ToString());
        await AdminExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, 'Disclosure', '{"note":"Filed"}'::jsonb, 1, 1)
            """, recordId, applicationId);
        await AdminExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, workflow_instance_id, activity_id,
                 form_key, form_version, record_id, allowed_outcomes, submission_point)
            VALUES ($1, $2, $3, 'Submit disclosure', $4, 'activity-1',
                    'review', 1, $5, '{Accept,Return,Reject}', true)
            """, taskId, applicationId, Reviewer, $"instance-{taskId:N}", recordId);

        var origin = new Uri($"https://{slug}.egx.test");
        using var reviewer = await ClientAsync(origin, "reviewer");
        using var completed = await reviewer.PostAsJsonAsync(
            new Uri(origin, $"/api/tasks/{taskId}/complete"),
            new { applicationId, revision = 1, outcome = "Accept" });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completion = JsonDocument.Parse(await completed.Content.ReadAsStringAsync()).RootElement;
        var receipt = completion.GetProperty("receipt");
        Assert.Equal(1, receipt.GetProperty("submissionNo").GetInt32());
        Assert.Equal(recordId, receipt.GetProperty("recordId").GetGuid());
        Assert.Equal(Reviewer.ToString(), receipt.GetProperty("submittedBy").GetString());
        Assert.Matches("^[0-9a-f]{64}$", receipt.GetProperty("contentSha256").GetString());

        using var fetched = await reviewer.GetAsync(
            new Uri(origin, $"/api/records/Disclosure/{recordId}/submissions/1"));
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        var body = JsonDocument.Parse(await fetched.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(receipt.GetProperty("id").GetGuid(), body.GetProperty("id").GetGuid());
        Assert.Equal(applicationId, body.GetProperty("applicationId").GetGuid());
        Assert.Equal(receipt.GetProperty("receiptRef").GetString(), body.GetProperty("receiptRef").GetString());
        Assert.Equal(receipt.GetProperty("contentSha256").GetString(),
            body.GetProperty("contentSha256").GetString());
        Assert.Equal("Filed", body.GetProperty("data").GetProperty("note").GetString());

        using var missingNumber = await reviewer.GetAsync(
            new Uri(origin, $"/api/records/Disclosure/{recordId}/submissions/2"));
        Assert.Equal(HttpStatusCode.NotFound, missingNumber.StatusCode);
        Assert.Equal("submission_not_found", JsonDocument.Parse(await missingNumber.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        // A signed-in user who is neither the submitter nor able to read the record gets the same 404.
        using var admin = await ClientAsync(origin, "admin");
        using var denied = await admin.GetAsync(
            new Uri(origin, $"/api/records/Disclosure/{recordId}/submissions/1"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal("submission_not_found", JsonDocument.Parse(await denied.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Withdraw_after_submission_is_409()
    {
        var applicationId = Guid.NewGuid();
        var slug = "sub" + Guid.NewGuid().ToString("N")[..10];
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await AdminExecuteAsync(
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, 'Submissions')",
            applicationId, slug);
        await AdminExecuteAsync(
            "INSERT INTO records.business_records (id, application_id, entity, data) VALUES ($1, $2, 'Disclosure', '{}'::jsonb)",
            recordId, applicationId);
        await AdminExecuteAsync(
            "INSERT INTO workflows.human_tasks (id, application_id, assignee_id) VALUES ($1, $2, $3)",
            taskId, applicationId, Reviewer);
        await AdminExecuteAsync(
            """
            INSERT INTO records.form_submissions
                (id, application_id, submission_no, record_id, human_task_id, form_key, form_version,
                 data, content_sha256, submitted_by, receipt_ref)
            VALUES ($1, $2, 1, $3, $4, 'review', 1, '{}'::jsonb, repeat('a', 64), $5, $6)
            """, Guid.NewGuid(), applicationId, recordId, taskId, Reviewer.ToString(),
            $"EGX-{applicationId.ToString("N")[..8]}-2026-000001");

        var origin = new Uri($"https://{slug}.egx.test");
        using var reviewer = await ClientAsync(origin, "reviewer");
        using var response = await reviewer.PostAsJsonAsync(
            new Uri(origin, $"/api/runtime/records/Disclosure/{recordId}/withdraw"),
            new { reason = "requested by the applicant" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("withdraw_after_submission", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'workflow.instance.withdrawn' AND details->>'recordId' = $1
            """, recordId.ToString()));
    }

    private async Task<HttpClient> ClientAsync(Uri origin, string role)
    {
        var client = db.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = origin });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/bff/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf.GetProperty("token").GetString());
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

    private async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
