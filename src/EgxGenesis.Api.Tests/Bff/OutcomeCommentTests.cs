using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#382: a Human Task step can require an Outcome Comment for chosen outcomes.
/// The server enforces the rule before any write, stores the trimmed comment on the
/// completion event, shows it to the next assignee and on the record history, and keeps
/// it inside the owning Application.</summary>
[Collection("Postgres")]
public sealed class OutcomeCommentTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private const string SecondUsername = "sara.adel";
    private const string SecondPassword = "sara-dev-only";

    [Fact]
    public async Task Required_comment_missing_is_400_and_task_stays_open()
    {
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var seed = await SeedAsync(commentRequired: ["Reject"]);

        using var detail = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var detailBody = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["Reject"], detailBody.GetProperty("commentRequiredOutcomes").EnumerateArray()
            .Select(outcome => outcome.GetString()!).ToArray());

        foreach (var comment in new string?[] { null, "", "   " })
        {
            using var response = await CompleteAsync(browser, seed, new
            {
                applicationId = seed.ApplicationId,
                revision = 1,
                outcome = "Reject",
                comment,
            });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("comment_required", body.GetProperty("error").GetString());
        }

        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '{seed.TaskId}' AND outcome IS NOT NULL"));
    }

    [Fact]
    public async Task Required_comment_is_stored_trimmed_on_the_completion_event()
    {
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var seed = await SeedAsync(commentRequired: ["Reject"]);

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Reject",
            comment = "  Missing receipt  ",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Completed:2:Reject", await ScalarAsync<string>(
            $"SELECT state || ':' || revision || ':' || outcome FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Missing receipt", await ScalarAsync<string>(
            $"""
            SELECT comment FROM workflows.human_task_events
            WHERE human_task_id = '{seed.TaskId}' AND outcome = 'Reject'
            """));

        // An optional comment is still stored on any outcome when the step does not require it.
        var optional = await SeedAsync();
        using var accepted = await CompleteAsync(browser, optional, new
        {
            applicationId = optional.ApplicationId,
            revision = 1,
            outcome = "Accept",
            comment = "Looks good",
        });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("Looks good", await ScalarAsync<string>(
            $"""
            SELECT comment FROM workflows.human_task_events
            WHERE human_task_id = '{optional.TaskId}' AND outcome = 'Accept'
            """));
    }

    [Fact]
    public async Task Return_with_comment_is_shown_to_the_next_assignee()
    {
        using var first = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var second = await LoginAsync(SecondUsername, SecondPassword);
        var secondActor = await ActorIdAsync(SecondUsername);
        var seed = await SeedAsync(commentRequired: ["Return"], extraAssignees: [secondActor]);

        using var returned = await CompleteAsync(first, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Return",
            comment = "Correct the amount",
        });
        Assert.Equal(HttpStatusCode.OK, returned.StatusCode);

        var nextTaskId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes)
            VALUES ($1, $2, $3, 'Review again', 'Pending', $4, 'activity-2', 'execution-2',
                    $5, 1, $6, '{Accept,Return,Reject}')
            """, nextTaskId, seed.ApplicationId, secondActor, seed.InstanceId, seed.FormKey, seed.RecordId);
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_task_events (application_id, human_task_id, event)
            VALUES ($1, $2, 'created')
            """, seed.ApplicationId, nextTaskId);

        using var detail = await second.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/tasks/{nextTaskId}?applicationId={seed.ApplicationId}"));

        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()).RootElement;
        var previous = body.GetProperty("previousCompletion");
        Assert.Equal("Return", previous.GetProperty("outcome").GetString());
        Assert.Equal("Correct the amount", previous.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task Comment_over_2000_characters_is_400()
    {
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var seed = await SeedAsync();

        using var tooLong = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            comment = new string('x', 2001),
        });

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("comment_too_long",
            JsonDocument.Parse(await tooLong.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));

        // The bound is inclusive: exactly 2000 characters is accepted and stored.
        using var allowed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            comment = new string('y', 2000),
        });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(2000, await ScalarAsync<int>(
            $"SELECT char_length(comment) FROM workflows.human_task_events WHERE human_task_id = '{seed.TaskId}' AND outcome = 'Accept'"));
    }

    [Fact]
    public async Task Another_applications_user_cannot_read_the_comment()
    {
        using var owner = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var seed = await SeedAsync();
        using var completed = await CompleteAsync(owner, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Reject",
            comment = "Confidential rationale",
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        using var other = await LoginAsync(SecondUsername, SecondPassword, BffLoginFixture.ProcurementOrigin);
        var otherActor = await ActorIdAsync(SecondUsername);
        var procurement = await ScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'procurement'");
        // The second user belongs to procurement only, not to the record's Application.
        await ExecuteAccessAsync(seed.ApplicationId,
            "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
            otherActor);
        await ExecuteAccessAsync(seed.ApplicationId,
            "DELETE FROM access.role_grants WHERE application_id = $1 AND grantee_type = 'user' AND grantee = $2",
            otherActor.ToString());
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(procurement, otherActor, creator: false, reviewer: false);

        using var history = await other.GetAsync(new Uri(BffLoginFixture.ProcurementOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/history"));
        var historyText = await history.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
        Assert.DoesNotContain("Confidential rationale", historyText);

        using var detail = await other.GetAsync(new Uri(BffLoginFixture.ProcurementOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        var detailText = await detail.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.DoesNotContain("Confidential rationale", detailText);
    }

    private sealed record Seed(Guid ApplicationId, string Entity, string FormKey, Guid RecordId,
        Guid TaskId, string InstanceId);

    private async Task<HttpClient> LoginAsync(string username, string password, Uri? origin = null)
    {
        var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin ?? BffLoginFixture.HrOrigin,
            "/bff/login"), username, password);
        Assert.True(login.LoggedIn);
        return browser;
    }

    private async Task<Seed> SeedAsync(string[]? commentRequired = null, Guid[]? extraAssignees = null)
    {
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var entity = "Comment" + suffix;
        var formKey = "comment-form-" + suffix;
        var role = "comment-clerk-" + suffix;
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var instanceId = $"instance-{taskId:N}";

        await ExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', $2, 1, 1, $3::jsonb, $4)
            """, hr, formKey, $$"""
            {"title":"v1","name":"Disclosure","entity":"{{entity}}","components":[
              {"type":"textfield","key":"note","label":"Note"}
            ]}
            """, actor);
        await ExecuteAsync(
            """
            INSERT INTO records.data_model_versions
                (application_id, entity, version, definition, published_by)
            VALUES ($1, $2, 1, '{"fields":[{"name":"note","type":"string"}]}'::jsonb, $3)
            """, hr, entity, actor);
        await ExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, $3, '{"note":"Filed"}'::jsonb, 1, 1)
            """, recordId, hr, entity);

        await access.GrantMembershipAsync(hr, actor, creator: false, reviewer: false);
        await access.DefineRoleAsync(hr, role);
        await access.GrantPermissionAsync(hr, role, "read", entity);
        await access.GrantPermissionAsync(hr, role, "read", entity, "note");
        await access.GrantPermissionAsync(hr, role, "write", entity, "note");
        await access.GrantRoleToUserAsync(hr, role, actor);
        foreach (var extra in extraAssignees ?? [])
        {
            await access.GrantMembershipAsync(hr, extra, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(hr, role, extra);
        }

        await ExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes,
                 comment_required_outcomes)
            VALUES ($1, $2, $3, 'Review disclosure', 'Pending', $4, 'activity-1', 'execution-1',
                    $5, 1, $6, '{Accept,Return,Reject}', $7)
            """, taskId, hr, actor, instanceId, formKey, recordId, commentRequired ?? []);
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_task_events (application_id, human_task_id, event)
            VALUES ($1, $2, 'created')
            """, hr, taskId);
        return new Seed(hr, entity, formKey, recordId, taskId, instanceId);
    }

    private Task<HttpResponseMessage> CompleteAsync(HttpClient browser, Seed seed, object body) =>
        SendAsync(browser, seed.TaskId, "complete", body);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, Guid taskId, string action,
        object body)
    {
        using var csrf = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/tasks/{taskId}/{action}"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<Guid> ActorIdAsync(string username) => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, username));

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task ExecuteAccessAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("access"), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue(applicationId);
                foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
                return await cmd.ExecuteNonQueryAsync();
            });
}
