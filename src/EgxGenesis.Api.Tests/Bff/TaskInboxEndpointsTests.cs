using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

[Collection("Postgres")]
public sealed class TaskInboxEndpointsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    internal static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Assignee_reads_and_completes_a_task_without_seeing_Elsa_ids()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        var actor = await ActorIdAsync();
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>()
            .FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        var id = Guid.NewGuid();
        await ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("workflows"), application.Id, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.human_tasks
                        (id, application_id, assignee_id, name, workflow_instance_id, activity_id,
                         allowed_outcomes)
                    VALUES ($1, $2, $3, 'Review disclosure', $4, 'activity-1',
                            '{Accept,Return,Reject}')
                    """, conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(application.Id);
                cmd.Parameters.AddWithValue(actor);
                cmd.Parameters.AddWithValue($"elsa-must-not-leak-{id:N}");
                await cmd.ExecuteNonQueryAsync();
                return 0;
            });

        using var listed = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var json = await listed.Content.ReadAsStringAsync();
        var task = Assert.Single(JsonDocument.Parse(json).RootElement.EnumerateArray());
        Assert.Equal(id, task.GetProperty("id").GetGuid());
        Assert.Equal(1, task.GetProperty("revision").GetInt32());
        Assert.DoesNotContain("elsa-must-not-leak", json);
        Assert.DoesNotContain("bookmark", json, StringComparison.OrdinalIgnoreCase);

        // #67: only the three Flowchart outcomes are accepted; an arbitrary outcome is a 400
        // before any state changes.
        using var invalidOutcome = await SendAsync(browser, id, new
        {
            applicationId = application.Id,
            revision = 1,
            outcome = "Approve",
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidOutcome.StatusCode);

        using var completed = await SendAsync(browser, id, new
        {
            applicationId = application.Id,
            revision = 1,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completion = JsonDocument.Parse(await completed.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, completion.GetProperty("revision").GetInt32());
        Assert.True(completion.GetProperty("processing").GetBoolean());

        using var stale = await SendAsync(browser, id, new
        {
            applicationId = application.Id,
            revision = 1,
            outcome = "Return",
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var wrongApplication = await SendAsync(browser, id, new
        {
            applicationId = Guid.NewGuid(),
            revision = 2,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.NotFound, wrongApplication.StatusCode);
        Assert.True(await ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.completed' AND details->>'humanTaskId' = $1)
            """, id.ToString()));

        using var anonymous = fixture.CreateBrowser();
        using var unauthorized = await anonymous.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [Fact]
    public async Task Role_holder_claims_releases_and_is_refused_reassignment_without_the_right()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        var actor = await ActorIdAsync();
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>()
            .FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        await ExecuteAccess(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'examiner') ON CONFLICT DO NOTHING");
        await ExecuteAccess(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'examiner', 'user', $2) ON CONFLICT DO NOTHING
            """, actor.ToString());
        // The 'reassign' right this test grants below outlives the run in the shared database;
        // remove it so the refusal is checked on a rerun too.
        await ExecuteAccess(application.Id,
            "DELETE FROM access.role_permissions WHERE application_id = $1 AND role_name = 'examiner' AND action = 'reassign'");
        var id = await AddQueuedAsync(application.Id, "examiner");

        using var claim = await SendTaskAsync(browser, id, "claim", new { applicationId = application.Id, revision = 1 });
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await claim.Content.ReadAsStringAsync()).RootElement.GetProperty("revision").GetInt32());

        using var release = await SendTaskAsync(browser, id, "release", new { applicationId = application.Id, revision = 2 });
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);

        // A plain member without the 'reassign' permission is refused.
        using var denied = await SendTaskAsync(browser, id, "reassign", new
        {
            applicationId = application.Id,
            revision = 3,
            assigneeId = actor,
            reason = "Leaver cover",
        });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // The Application Role's defined right allows it; the change and its audit land.
        await ExecuteAccess(application.Id,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'examiner', 'reassign', 'HumanTask', '') ON CONFLICT DO NOTHING
            """);
        using var reassigned = await SendTaskAsync(browser, id, "reassign", new
        {
            applicationId = application.Id,
            revision = 3,
            assigneeId = actor,
            reason = "Leaver cover",
        });
        Assert.Equal(HttpStatusCode.OK, reassigned.StatusCode);

        using var invalid = await SendTaskAsync(browser, id, "reassign", new
        {
            applicationId = application.Id,
            revision = 4,
            assigneeId = Guid.NewGuid(),
            reason = "Leaver cover",
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        Assert.True(await ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.claimed' AND details->>'humanTaskId' = $1)
               AND EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.released' AND details->>'humanTaskId' = $1)
               AND EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.reassigned' AND details->>'humanTaskId' = $1)
            """, id.ToString()));
    }

    [Fact]
    public async Task Excluded_role_holder_is_hidden_refused_and_the_refusals_are_audited()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        var actor = await ActorIdAsync();
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>()
            .FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        var role = $"distinct-l2-{Guid.NewGuid():N}";
        await ExecuteAccess(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)", role);
        await ExecuteAccess(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, 'user', $3)
            """, role, actor.ToString());
        var id = await AddQueuedAsync(application.Id, role, [actor]);

        // The Task Queue hides it from the person the rule excludes.
        using var listed = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.DoesNotContain(id.ToString(), await listed.Content.ReadAsStringAsync());

        using var claim = await SendTaskAsync(browser, id, "claim", new { applicationId = application.Id, revision = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, claim.StatusCode);
        Assert.Equal("distinct_actor",
            JsonDocument.Parse(await claim.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

        using var complete = await SendTaskAsync(browser, id, "complete", new
        {
            applicationId = application.Id,
            revision = 1,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.Forbidden, complete.StatusCode);
        Assert.Equal("distinct_actor",
            JsonDocument.Parse(await complete.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

        Assert.Equal("Queued:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.True(await ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.claim_refused'
                             AND details->>'humanTaskId' = $1 AND details->>'reason' = 'distinct_actor')
               AND EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.completion_refused'
                             AND details->>'humanTaskId' = $1 AND details->>'reason' = 'distinct_actor')
            """, id.ToString()));
    }

    internal static async Task<Guid> AddQueuedAsync(Guid applicationId, string role,
        Guid[]? excludedActorIds = null, string? escalationRole = null)
    {
        var id = Guid.NewGuid();
        await ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("workflows"), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.human_tasks
                        (id, application_id, name, state, assignment_role, assignment_rule,
                         workflow_instance_id, activity_id, activity_instance_id,
                         excluded_actor_ids, escalation_role, allowed_outcomes)
                    VALUES ($1, $2, 'Review disclosure', 'Queued', $3, 'role', $4, 'activity-1', 'execution-1',
                            $5, $6, '{Accept,Return,Reject}')
                    """, conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(role);
                cmd.Parameters.AddWithValue($"elsa-must-not-leak-{id:N}");
                cmd.Parameters.AddWithValue(excludedActorIds ?? []);
                cmd.Parameters.AddWithValue(escalationRole is null ? DBNull.Value : escalationRole);
                await cmd.ExecuteNonQueryAsync();
                return 0;
            });
        return id;
    }

    internal static Task ExecuteAccess(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("access"), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue(applicationId);
                foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
                return await cmd.ExecuteNonQueryAsync();
            });

    private static Task<HttpResponseMessage> SendAsync(HttpClient browser, Guid id, object body) =>
        SendTaskAsync(browser, id, "complete", body);

    internal static async Task<HttpResponseMessage> SendTaskAsync(HttpClient browser, Guid id, string action,
        object body)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/tasks/{id}/{action}"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    internal static async Task<Guid> ActorIdAsync() => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, KeycloakRealm.Username));

    internal static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}

// #177: the Runtime's Task Inbox. On an Application host only that Application's tasks are
// listed; paging and the state filter are validated before any query; the cross-Application
// read on the platform host is audited once per BFF session and Application.
[Collection("Postgres")]
public sealed class TaskInboxRuntimeTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    internal static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Application_host_filters_to_its_application()
    {
        using var browser = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword)).LoggedIn);
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var hr = await applications.FindBySlugAsync("hr");
        var procurement = await applications.FindBySlugAsync("procurement");
        Assert.NotNull(hr);
        Assert.NotNull(procurement);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        foreach (var application in new[] { hr, procurement })
        {
            await access.GrantMembershipAsync(application.Id, actor, false, false);
            await ExecuteAccessAsync(application.Id,
                "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'examiner') ON CONFLICT DO NOTHING");
            await ExecuteAccessAsync(application.Id,
                "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, 'examiner', 'user', $2) ON CONFLICT DO NOTHING",
                actor.ToString());
        }
        var hrTask = await AddQueuedTaskAsync(hr.Id, "examiner");
        var procurementTask = await AddQueuedTaskAsync(procurement.Id, "examiner");

        using var listed = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var ids = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray().Select(task => task.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(hrTask, ids);
        Assert.DoesNotContain(procurementTask, ids);
    }

    [Fact]
    public async Task Runtime_context_names_the_application_or_404_on_the_platform_host()
    {
        using var browser = await LoginAsync(BffLoginFixture.HrOrigin);
        using var onHost = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/runtime/context"));
        Assert.Equal(HttpStatusCode.OK, onHost.StatusCode);
        var body = JsonDocument.Parse(await onHost.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("hr", body.GetProperty("slug").GetString());
        Assert.Equal("HR", body.GetProperty("name").GetString());
        Assert.Equal("internal", body.GetProperty("partnerMode").GetString());
        Assert.NotEqual(Guid.Empty, body.GetProperty("applicationId").GetGuid());

        using var platformBrowser = await LoginAsync(PlatformOrigin);
        using var onPlatform = await platformBrowser.GetAsync(new Uri(PlatformOrigin, "/api/runtime/context"));
        Assert.Equal(HttpStatusCode.NotFound, onPlatform.StatusCode);
        Assert.Equal("not_an_application_host", JsonDocument.Parse(await onPlatform.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Pagination_cap()
    {
        using var browser = await LoginAsync(PlatformOrigin);
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        await AddQueuedTaskAsync(application.Id, $"validate-{Guid.NewGuid():N}");

        foreach (var query in new[] { "take=51", "take=0", "take=many", "skip=-1", "skip=many", "state=Unknown" })
        {
            using var response = await browser.GetAsync(new Uri(PlatformOrigin, $"/api/tasks?{query}"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_query", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        using var defaults = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, defaults.StatusCode);
        using var capped = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks?take=50&skip=0&state=Queued"));
        Assert.Equal(HttpStatusCode.OK, capped.StatusCode);
        Assert.True(JsonDocument.Parse(await capped.Content.ReadAsStringAsync()).RootElement.GetArrayLength() <= 50);
    }

    [Fact]
    public async Task Cross_app_read_audits_once_per_session()
    {
        using var browser = await LoginAsync(PlatformOrigin);
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(application.Id, actor, false, false);
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'audit-reader') ON CONFLICT DO NOTHING");
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, 'audit-reader', 'user', $2) ON CONFLICT DO NOTHING",
            actor.ToString());
        await AddQueuedTaskAsync(application.Id, "audit-reader");

        var before = await CrossApplicationReadsAsync(application.Id, actor);
        using var first = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var after = await CrossApplicationReadsAsync(application.Id, actor);
        Assert.Equal(before + 1, after);

        // A refresh (or a second list in the same BFF session) never re-audits.
        using var second = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(after, await CrossApplicationReadsAsync(application.Id, actor));

        var details = await ScalarAsync<string>(
            """
            SELECT details->>'sessionId' || ':' || (details->>'count' ~ '^[0-9]+$')
            FROM audit.audit_records
            WHERE event_type = 'task_inbox.cross_application_read'
              AND actor = $1 AND details->>'applicationId' = $2
            ORDER BY seq DESC LIMIT 1
            """, actor.ToString(), application.Id.ToString());
        Assert.Matches("^.+:true$", details);
    }

    [Fact]
    public async Task Excluded_actor_sees_nothing()
    {
        using var browser = await LoginAsync(PlatformOrigin);
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        var role = $"excluded-{Guid.NewGuid():N}";
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)", role);
        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, 'user', $3)
            """, role, actor.ToString());
        var id = await AddQueuedTaskAsync(application.Id, role, [actor]);

        using var listed = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.DoesNotContain(id.ToString(), await listed.Content.ReadAsStringAsync());

        // #176 deliberately answers a hidden task and an unknown one the same: 404.
        using var opened = await browser.GetAsync(new Uri(PlatformOrigin,
            $"/api/tasks/{id}?applicationId={application.Id}"));
        Assert.Equal(HttpStatusCode.NotFound, opened.StatusCode);
        Assert.Equal("task_not_found", JsonDocument.Parse(await opened.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Two_user_claim_one_wins()
    {
        using var first = await LoginAsync(PlatformOrigin);
        using var second = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(second, new Uri(PlatformOrigin, "/bff/login"),
            "sara.adel", "sara-dev-only")).LoggedIn);
        var firstActor = await ActorIdAsync(KeycloakRealm.Username);
        var secondActor = await ActorIdAsync("sara.adel");
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        var role = $"claim-{Guid.NewGuid():N}";
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        foreach (var actor in new[] { firstActor, secondActor })
        {
            await access.GrantMembershipAsync(application.Id, actor, false, false);
            await ExecuteAccessAsync(application.Id,
                "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2) ON CONFLICT DO NOTHING",
                role);
            await ExecuteAccessAsync(application.Id,
                """
                INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
                VALUES ($1, $2, 'user', $3) ON CONFLICT DO NOTHING
                """, role, actor.ToString());
        }
        var id = await AddQueuedTaskAsync(application.Id, role);

        var claims = await Task.WhenAll(
            TaskInboxEndpointsTests.SendTaskAsync(first, id, "claim", new { applicationId = application.Id, revision = 1 }),
            TaskInboxEndpointsTests.SendTaskAsync(second, id, "claim", new { applicationId = application.Id, revision = 1 }));
        var bodies = new[] { await claims[0].Content.ReadAsStringAsync(), await claims[1].Content.ReadAsStringAsync() };
        Assert.True(claims[0].StatusCode == HttpStatusCode.OK || claims[1].StatusCode == HttpStatusCode.OK,
            $"claims: {claims[0].StatusCode} {bodies[0]} / {claims[1].StatusCode} {bodies[1]}");
        var won = Assert.Single(claims, claim => claim.StatusCode == HttpStatusCode.OK);
        var lost = Assert.Single(claims, claim => claim.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("stale_revision", JsonDocument.Parse(await lost.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        // A refresh shows the winner's claim and not a second claim button.
        var winner = won == claims[0] ? first : second;
        var tasks = JsonDocument.Parse(await (await winner.GetAsync(new Uri(PlatformOrigin, "/api/tasks")))
            .Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToArray();
        Assert.Contains(tasks, task => task.GetProperty("id").GetGuid() == id
            && task.GetProperty("state").GetString() == "Claimed");
        foreach (var claim in claims) claim.Dispose();
    }

    [Fact]
    public async Task Reassign_requires_permission()
    {
        // ahmed holds no other role on hr, so no earlier grant can make this pass by accident.
        using var browser = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(browser, new Uri(PlatformOrigin, "/bff/login"),
            "ahmed.mahmoud", "ahmed-dev-only")).LoggedIn);
        var actor = await ActorIdAsync("ahmed.mahmoud");
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        var role = $"reassign-{Guid.NewGuid():N}";
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)", role);
        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, 'user', $3)
            """, role, actor.ToString());
        var id = await AddQueuedTaskAsync(application.Id, role);
        using var claim = await TaskInboxEndpointsTests.SendTaskAsync(browser, id, "claim",
            new { applicationId = application.Id, revision = 1 });
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);

        using var refusedRelease = await SendAdminAsync(browser, id, "force-release", new
        {
            applicationId = application.Id,
            revision = 2,
            reason = "Leaver",
        });
        Assert.Equal(HttpStatusCode.Forbidden, refusedRelease.StatusCode);
        using var refusedBulk = await PostAdminAsync(browser, "/api/admin/tasks/reassign", new
        {
            applicationId = application.Id,
            taskIds = new[] { id },
            assigneeId = actor,
            reason = "Leaver cover",
        });
        Assert.Equal(HttpStatusCode.Forbidden, refusedBulk.StatusCode);

        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, $2, 'reassign', 'HumanTask', '') ON CONFLICT DO NOTHING
            """, role);

        using var released = await SendAdminAsync(browser, id, "force-release", new
        {
            applicationId = application.Id,
            revision = 2,
            reason = "Leaver",
        });
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var releasedBody = JsonDocument.Parse(await released.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(3, releasedBody.GetProperty("revision").GetInt32());
        Assert.Equal("Queued", releasedBody.GetProperty("state").GetString());

        // A completed or unknown id is not reassigned and must not reach the audit's id list.
        var missing = Guid.NewGuid();
        using var reassigned = await PostAdminAsync(browser, "/api/admin/tasks/reassign", new
        {
            applicationId = application.Id,
            taskIds = new[] { id, missing },
            assigneeId = actor,
            reason = "Leaver cover",
        });
        Assert.Equal(HttpStatusCode.OK, reassigned.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await reassigned.Content.ReadAsStringAsync())
            .RootElement.GetProperty("reassigned").GetInt32());
        Assert.True(await TaskInboxEndpointsTests.ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.force_released'
                             AND details->>'humanTaskId' = $1 AND details->>'reason' = 'Leaver')
               AND EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.reassigned'
                             AND details->>'humanTaskId' = $1
                             AND details->>'count' = '1'
                             AND details->>'reason' = 'Leaver cover')
            """, id.ToString()));
    }

    [Fact]
    public async Task Reassign_without_reason_is_400()
    {
        using var browser = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(browser, new Uri(PlatformOrigin, "/bff/login"),
            "ahmed.mahmoud", "ahmed-dev-only")).LoggedIn);
        var actor = await ActorIdAsync("ahmed.mahmoud");
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("procurement");
        Assert.NotNull(application);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, actor, false, false);
        var role = $"reassign-reason-{Guid.NewGuid():N}";
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)", role);
        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, 'user', $3)
            """, role, actor.ToString());
        var id = await AddQueuedTaskAsync(application.Id, role);

        // The permission check comes first: no permission and no reason is still a 403.
        using var refused = await TaskInboxEndpointsTests.SendTaskAsync(browser, id, "reassign", new
        {
            applicationId = application.Id,
            revision = 1,
            assigneeId = actor,
        });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, $2, 'reassign', 'HumanTask', '') ON CONFLICT DO NOTHING
            """, role);

        foreach (var reason in new object[] { null!, "   " })
        {
            using var missing = await TaskInboxEndpointsTests.SendTaskAsync(browser, id, "reassign", new
            {
                applicationId = application.Id,
                revision = 1,
                assigneeId = actor,
                reason,
            });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("invalid_reason", JsonDocument.Parse(await missing.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        // Nothing changed and nothing was audited.
        Assert.Equal("Queued:1", await TaskInboxEndpointsTests.ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.False(await TaskInboxEndpointsTests.ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.reassigned' AND details->>'humanTaskId' = $1)
            """, id.ToString()));
    }

    [Fact]
    public async Task Reassign_holder_finds_leavers_tasks()
    {
        using var browser = await LoginAsync(PlatformOrigin);
        var actor = await ActorIdAsync(KeycloakRealm.Username);
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(application.Id, actor, false, false);
        var role = $"leaver-view-{Guid.NewGuid():N}";
        await ExecuteAccessAsync(application.Id,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)", role);
        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, 'user', $3)
            """, role, actor.ToString());
        await ExecuteAccessAsync(application.Id,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, $2, 'reassign', 'HumanTask', '') ON CONFLICT DO NOTHING
            """, role);

        var leaver = Guid.NewGuid();
        var leaverTask = await AddQueuedTaskAsync(application.Id, role);
        var otherTask = await AddQueuedTaskAsync(application.Id, role);
        await WorkflowsAsync(application.Id,
            "UPDATE workflows.human_tasks SET state = 'Claimed', claimed_by = $3 WHERE id = $1 AND application_id = $2",
            leaverTask, application.Id, leaver);

        using var listed = await browser.GetAsync(new Uri(PlatformOrigin,
            $"/api/admin/tasks?application={application.Id}&assignee={leaver}&state=Claimed"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var text = await listed.Content.ReadAsStringAsync();
        var tasks = JsonDocument.Parse(text).RootElement.EnumerateArray().ToArray();
        Assert.Contains(tasks, task => task.GetProperty("id").GetGuid() == leaverTask);
        Assert.DoesNotContain(tasks, task => task.GetProperty("id").GetGuid() == otherTask);
        Assert.DoesNotContain("\"data\"", text);
        Assert.DoesNotContain("formSchema", text);
    }

    [Fact]
    public async Task Admin_sees_no_record_data()
    {
        using var admin = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(admin, new Uri(PlatformOrigin, "/bff/login"),
            "sara.adel", "sara-dev-only")).LoggedIn);
        var application = await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr");
        Assert.NotNull(application);
        await AddQueuedTaskAsync(application.Id, $"admin-view-{Guid.NewGuid():N}");

        using var listed = await admin.GetAsync(new Uri(PlatformOrigin,
            $"/api/admin/tasks?application={application.Id}"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var text = await listed.Content.ReadAsStringAsync();
        var tasks = JsonDocument.Parse(text).RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(tasks);
        Assert.All(tasks, task =>
        {
            Assert.True(task.TryGetProperty("name", out _));
            Assert.True(task.TryGetProperty("state", out _));
            Assert.True(task.TryGetProperty("revision", out _));
            Assert.True(task.TryGetProperty("applicationId", out _));
        });
        Assert.DoesNotContain("\"data\"", text);
        Assert.DoesNotContain("formSchema", text);
        Assert.DoesNotContain("recordId", text);
    }

    private static Task ExecuteAccessAsync(Guid applicationId, string sql, params object[] args) =>
        TaskInboxEndpointsTests.ExecuteAccess(applicationId, sql, args);

    private static Task WorkflowsAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("workflows"), applicationId, null,
            PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
            return await cmd.ExecuteNonQueryAsync();
        });

    private static Task<HttpResponseMessage> SendAdminAsync(HttpClient browser, Guid id, string action, object body) =>
        PostAdminAsync(browser, $"/api/admin/tasks/{id}/{action}", body);

    private static async Task<HttpResponseMessage> PostAdminAsync(HttpClient browser, string path, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(PlatformOrigin, path))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private async Task<HttpClient> LoginAsync(Uri origin)
    {
        var browser = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword)).LoggedIn);
        return browser;
    }

    private static async Task<long> CrossApplicationReadsAsync(Guid applicationId, Guid actor) =>
        await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'task_inbox.cross_application_read'
              AND actor = $1 AND details->>'applicationId' = $2
            """, actor.ToString(), applicationId.ToString());

    private static async Task<Guid> ActorIdAsync(string username) => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, username));

    private static async Task<Guid> AddQueuedTaskAsync(Guid applicationId, string role,
        Guid[]? excludedActorIds = null) => await TaskInboxEndpointsTests.AddQueuedAsync(applicationId, role,
        excludedActorIds);

    internal static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
