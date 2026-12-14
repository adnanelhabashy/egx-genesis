using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#74 over HTTP: the Admin instance list's page cap answers 400, and the
/// requester's withdraw answers 202 and is audited; anonymous callers get 401.</summary>
[Collection("Postgres")]
public sealed class InstanceAdminHttpTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Page_cap()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        using var response = await browser.GetAsync(new Uri(PlatformOrigin,
            $"/api/admin/applications/{Guid.NewGuid()}/instances?take=101"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("page_too_large", body.GetProperty("error").GetString());
        Assert.Equal(100, body.GetProperty("max").GetInt32());
    }

    [Fact]
    public async Task Withdraw_by_requester_is_202()
    {
        var requester = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var recordId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString("N");
        await AdminExecuteAsync(
            """
            INSERT INTO workflows.workflow_instances
                (application_id, instance_id, definition_key, release_no, started_by, state, record_id, current_step)
            VALUES ($1, $2, 'flow', 1, $3, 'Running', $4, 'review')
            """, hr, instanceId, requester.ToString(), recordId);

        // Anonymous: denied before the record is looked up.
        using (var anonymous = fixture.CreateBrowser())
        {
            using var denied = await anonymous.PostAsync(
                new Uri(BffLoginFixture.HrOrigin, $"/api/runtime/records/Disclosure/{recordId}/withdraw"),
                JsonContent.Create(new { reason = "requested by the applicant" }));
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var response = await WithdrawAsync(browser, recordId);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("withdrawn", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("state").GetString());
        Assert.Equal(requester.ToString(), await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'workflow.instance.withdrawn' AND details->>'recordId' = $1
            ORDER BY seq DESC LIMIT 1
            """, recordId.ToString()));
    }

    [Fact]
    public async Task Withdraw_by_another_user_is_404()
    {
        // A signed-in user who did not start the run cannot withdraw it; the instance keeps
        // running, and nothing is audited as a withdrawal (ADR-0054).
        var requester = Guid.NewGuid();
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var recordId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString("N");
        await AdminExecuteAsync(
            """
            INSERT INTO workflows.workflow_instances
                (application_id, instance_id, definition_key, release_no, started_by, state, record_id, current_step)
            VALUES ($1, $2, 'flow', 1, $3, 'Running', $4, 'review')
            """, hr, instanceId, requester.ToString(), recordId);

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var response = await WithdrawAsync(browser, recordId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("record_not_found", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'workflow.instance.withdrawn' AND details->>'recordId' = $1
            """, recordId.ToString()));
        Assert.Equal("Running", await AdminScalarAsync<string>(
            "SELECT state FROM workflows.workflow_instances WHERE instance_id = $1", instanceId));
    }

    private static async Task<HttpResponseMessage> WithdrawAsync(HttpClient browser, Guid recordId)
    {
        using var csrf = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/runtime/records/Disclosure/{recordId}/withdraw"))
        {
            Content = JsonContent.Create(new { reason = "requested by the applicant" }),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
