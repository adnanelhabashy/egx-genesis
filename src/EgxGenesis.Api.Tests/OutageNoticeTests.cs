using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class OutageNoticeTests(SharedTablesFixture db, BffLoginFixture fixture)
    : IClassFixture<SharedTablesFixture>, IClassFixture<BffLoginFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TaskId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly IOutageNotices notices = new ServiceCollection()
        .AddOutageNoticesModule(() => SharedTablesFixture.ConnectionStringFor("app"))
        .BuildServiceProvider()
        .GetRequiredService<IOutageNotices>();

    private static readonly DateTimeOffset StartsAt = new(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EndsAt = new(2026, 1, 10, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Admin_creates_and_closes_notice()
    {
        await SeedApplicationsAsync();
        using var browser = fixture.CreateBrowser();
        await LoginAsAdminAsync(browser);

        var created = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = AppA, startsAt = StartsAt, endsAt = EndsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var notice = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var id = notice.GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(AppA, notice.GetProperty("scopeApplicationId").GetGuid());
        Assert.Equal("Open", notice.GetProperty("state").GetString());
        Assert.Equal("Database failover", notice.GetProperty("reason").GetString());
        Assert.True(notice.GetProperty("createdBy").GetGuid() != Guid.Empty);

        var global = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = (Guid?)null, startsAt = StartsAt, endsAt = EndsAt, reason = "Site maintenance" });
        Assert.Equal(HttpStatusCode.Created, global.StatusCode);
        var globalBody = JsonDocument.Parse(await global.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, globalBody.GetProperty("scopeApplicationId").ValueKind);

        var closed = await SendAsync(browser, HttpMethod.Post, $"/api/admin/outage-notices/{id}/close", new { });
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        var closedBody = JsonDocument.Parse(await closed.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(id, closedBody.GetProperty("id").GetGuid());
        Assert.Equal("Closed", closedBody.GetProperty("state").GetString());
        Assert.Equal(0, closedBody.GetProperty("extendedTaskCount").GetInt32());

        var again = await SendAsync(browser, HttpMethod.Post, $"/api/admin/outage-notices/{id}/close", new { });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("notice_already_closed", await ErrorCodeAsync(again));

        using var missing = await SendAsync(browser, HttpMethod.Post,
            $"/api/admin/outage-notices/{Guid.NewGuid()}/close", new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("notice_not_found", await ErrorCodeAsync(missing));

        using var emptyReason = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = AppA, startsAt = StartsAt, endsAt = EndsAt, reason = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyReason.StatusCode);
        Assert.Equal("invalid_notice", await ErrorCodeAsync(emptyReason));

        using var inverted = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = AppA, startsAt = EndsAt, endsAt = StartsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);
        Assert.Equal("invalid_notice", await ErrorCodeAsync(inverted));

        using var unknownApp = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = Guid.NewGuid(), startsAt = StartsAt, endsAt = EndsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.NotFound, unknownApp.StatusCode);
        Assert.Equal("unknown_application", await ErrorCodeAsync(unknownApp));
    }

    [Fact]
    public async Task Notice_audited()
    {
        await SeedApplicationsAsync();
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        using var browser = fixture.CreateBrowser();
        await LoginAsAdminAsync(browser);
        var marker = await db.AdminQuerySingleAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

        using var created = await SendAsync(browser, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = AppA, startsAt = StartsAt, endsAt = EndsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var closed = await SendAsync(browser, HttpMethod.Post, $"/api/admin/outage-notices/{id}/close", new { });
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);

        var rows = await db.AdminQueryAsync(
            """
            SELECT event_type, actor, details->>'notice', details->>'scope',
                   details->>'startsAt', details->>'endsAt', details->>'reason',
                   details->>'extendedTaskCount'
            FROM audit.audit_records
            WHERE seq > $1 AND event_type IN ('outage_notice.created', 'outage_notice.closed')
            ORDER BY seq
            """,
            reader => new
            {
                EventType = reader.GetString(0),
                Actor = reader.GetString(1),
                Notice = reader.GetString(2),
                Scope = reader.GetString(3),
                StartsAt = reader.GetString(4),
                EndsAt = reader.GetString(5),
                Reason = reader.GetString(6),
                ExtendedTaskCount = reader.IsDBNull(7) ? null : reader.GetString(7),
            },
            marker);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(adminId.ToString(), row.Actor);
            Assert.Equal(id.ToString(), row.Notice);
            Assert.Equal(AppA.ToString(), row.Scope);
            Assert.Equal("2026-01-10T09:00:00Z", row.StartsAt);
            Assert.Equal("2026-01-10T11:00:00Z", row.EndsAt);
            Assert.Equal("Database failover", row.Reason);
        });
        Assert.Equal("outage_notice.created", rows[0].EventType);
        Assert.Null(rows[0].ExtendedTaskCount);
        Assert.Equal("outage_notice.closed", rows[1].EventType);
        Assert.Equal("0", rows[1].ExtendedTaskCount);
    }

    [Fact]
    public async Task Non_admin_and_anonymous_callers_cannot_create_or_close_notices()
    {
        await SeedApplicationsAsync();
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.PostAsJsonAsync(
            new Uri(BffLoginFixture.PlatformOrigin, "/api/admin/outage-notices"),
            new { scopeApplicationId = AppA, startsAt = StartsAt, endsAt = EndsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        using var member = fixture.CreateBrowser();
        await LoginAsync(member, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var forbidden = await SendAsync(member, HttpMethod.Post, "/api/admin/outage-notices",
            new { scopeApplicationId = AppA, startsAt = StartsAt, endsAt = EndsAt, reason = "Database failover" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var forbiddenClose = await SendAsync(member, HttpMethod.Post,
            $"/api/admin/outage-notices/{Guid.NewGuid()}/close", new { });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenClose.StatusCode);

        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM applications.outage_notices"));
    }

    [Fact]
    public async Task Deadline_inside_notice_is_extended()
    {
        await SeedApplicationsAsync();
        var dueAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        var beforeStart = Guid.NewGuid();
        var atEnd = Guid.NewGuid();
        var completed = Guid.NewGuid();
        await SeedTaskAsync(AppA, TaskId, dueAt);
        await SeedTaskAsync(AppA, beforeStart, dueAt.AddHours(-2));
        await SeedTaskAsync(AppA, atEnd, EndsAt.UtcDateTime);
        await SeedTaskAsync(AppA, completed, dueAt.AddMinutes(30), state: "Completed");

        var notice = await notices.CreateAsync(AppA, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "database failover", UserU);
        await notices.CloseAsync(notice.Id, UserU);

        Assert.Equal(dueAt.AddHours(2), await DueAtAsync(TaskId));
        Assert.Equal(dueAt.AddHours(-2), await DueAtAsync(beforeStart));
        Assert.Equal(EndsAt.UtcDateTime, await DueAtAsync(atEnd));
        Assert.Equal(dueAt.AddMinutes(30), await DueAtAsync(completed));
    }

    [Fact]
    public async Task Pending_timer_moves_with_due_at()
    {
        await SeedApplicationsAsync();
        var dueAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        await SeedTaskAsync(AppA, TaskId, dueAt);
        var reminderAt = new DateTime(2026, 1, 10, 9, 30, 0, DateTimeKind.Utc);
        var escalationAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        var sentAt = new DateTime(2026, 1, 10, 8, 30, 0, DateTimeKind.Utc);
        await SeedTimerAsync(TaskId, "reminder", reminderAt);
        await SeedTimerAsync(TaskId, "escalation", escalationAt);
        await SeedTimerAsync(TaskId, "reminder", sentAt, sent: true);

        var notice = await notices.CreateAsync(AppA, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "database failover", UserU);
        await notices.CloseAsync(notice.Id, UserU);

        var timers = await db.AdminQueryAsync(
            "SELECT kind, fire_at FROM workflows.human_task_timers WHERE human_task_id = $1 ORDER BY fire_at",
            reader => (Kind: reader.GetString(0), FireAt: reader.GetDateTime(1)), TaskId);
        Assert.Equal(
            [("reminder", sentAt), ("reminder", reminderAt.AddHours(2)), ("escalation", escalationAt.AddHours(2))],
            timers);
    }

    [Fact]
    public async Task Extension_recorded_per_task()
    {
        await SeedApplicationsAsync();
        var appB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        await SeedAppAsync(appB, "app-b");
        var dueAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        var taskB = Guid.NewGuid();
        await SeedTaskAsync(AppA, TaskId, dueAt);
        await SeedTaskAsync(appB, taskB, dueAt.AddMinutes(15));

        var scoped = await notices.CreateAsync(AppA, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "database failover", UserU);
        await notices.CloseAsync(scoped.Id, UserU);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM workflows.deadline_extensions WHERE notice_id = $1", scoped.Id));

        var global = await notices.CreateAsync(null, StartsAt.AddHours(1).UtcDateTime,
            EndsAt.AddHours(1).UtcDateTime, "site maintenance", UserU);
        var result = await notices.CloseAsync(global.Id, UserU);
        Assert.Equal(NoticeCloseStatus.Extended, result.Status);
        Assert.Equal(1, result.ExtendedTaskCount);

        var extensions = await db.AdminQueryAsync(
            """
            SELECT application_id, human_task_id, old_due_at, new_due_at
            FROM workflows.deadline_extensions WHERE notice_id = $1 ORDER BY application_id
            """,
            reader => (App: reader.GetGuid(0), Task: reader.GetGuid(1),
                       Old: reader.GetDateTime(2), New: reader.GetDateTime(3)),
            global.Id);
        Assert.Equal([(appB, taskB, dueAt.AddMinutes(15), dueAt.AddMinutes(15).AddHours(2))], extensions);

        var events = await db.AdminQueryAsync(
            """
            SELECT application_id, human_task_id, actor_id
            FROM workflows.human_task_events
            WHERE event = 'deadline.extended' ORDER BY seq
            """,
            reader => (App: reader.GetGuid(0), Task: reader.GetGuid(1), Actor: reader.GetGuid(2)));
        Assert.Equal([(AppA, TaskId, UserU), (appB, taskB, UserU)], events);
        Assert.Equal(dueAt.AddHours(2), await DueAtAsync(TaskId));
        Assert.Equal(dueAt.AddMinutes(15).AddHours(2), await DueAtAsync(taskB));
    }

    [Fact]
    public async Task Idempotent_extension()
    {
        await SeedApplicationsAsync();
        var dueAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        await SeedTaskAsync(AppA, TaskId, dueAt);
        await SeedTimerAsync(TaskId, "reminder", dueAt.AddMinutes(-15));

        var notice = await notices.CreateAsync(AppA, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "database failover", UserU);
        var first = await notices.CloseAsync(notice.Id, UserU);
        Assert.Equal(NoticeCloseStatus.Extended, first.Status);
        Assert.Equal(1, first.ExtendedTaskCount);

        var second = await notices.CloseAsync(notice.Id, UserU);
        Assert.Equal(NoticeCloseStatus.AlreadyClosed, second.Status);
        Assert.Equal(0, second.ExtendedTaskCount);

        Assert.Equal(dueAt.AddHours(2), await DueAtAsync(TaskId));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM workflows.deadline_extensions WHERE notice_id = $1", notice.Id));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM workflows.human_task_events WHERE event = 'deadline.extended'"));
        Assert.Equal(1L, await CountAsync(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'outage_notice.closed' AND details->>'notice' = $1::text",
            notice.Id));

        var missing = await notices.CloseAsync(Guid.NewGuid(), UserU);
        Assert.Equal(NoticeCloseStatus.NotFound, missing.Status);
    }

    [Fact]
    public async Task Banner_shows_only_notice_text()
    {
        await SeedApplicationsAsync();
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var hr = (await applications.FindBySlugAsync("hr"))!;
        var procurement = (await applications.FindBySlugAsync("procurement"))!;
        var memberId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await fixture.Factory.Services.GetRequiredService<EgxGenesis.Modules.Access.IAccess>()
            .GrantMembershipAsync(hr.Id, memberId, creator: false, reviewer: false);
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("records"), hr.Id,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO records.business_records (id, application_id, data) VALUES ($1, $2, '{\"salary\":\"999000\"}'::jsonb)",
                    conn);
                cmd.Parameters.AddWithValue(Guid.NewGuid());
                cmd.Parameters.AddWithValue(hr.Id);
                return await cmd.ExecuteNonQueryAsync();
            });

        var global = await notices.CreateAsync(null, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "Global maintenance", UserU);
        var scopedA = await notices.CreateAsync(hr.Id, StartsAt.AddDays(1).UtcDateTime,
            EndsAt.AddDays(1).UtcDateTime, "HR failover", UserU);
        await notices.CreateAsync(procurement.Id, StartsAt.AddDays(2).UtcDateTime, EndsAt.AddDays(2).UtcDateTime,
            "Procurement confidential outage", UserU);

        using var anonymous = fixture.CreateBrowser();
        using var denied = await anonymous.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/runtime/outage-notices"));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var browser = fixture.CreateBrowser();
        var appOrigin = BffLoginFixture.HrOrigin;
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(appOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(attempt.LoggedIn);
        using var response = await browser.GetAsync(new Uri(appOrigin, "/api/runtime/outage-notices"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var items = json.RootElement.GetProperty("notices").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(scopedA.Id, items[0].GetProperty("id").GetGuid());
        Assert.Equal(global.Id, items[1].GetProperty("id").GetGuid());
        Assert.Equal("HR failover", items[0].GetProperty("reason").GetString());
        foreach (var item in items)
        {
            Assert.Equal(4, item.EnumerateObject().Count());
            Assert.True(item.TryGetProperty("startsAt", out _));
            Assert.True(item.TryGetProperty("endsAt", out _));
        }
        Assert.DoesNotContain("Procurement confidential outage", body);
        Assert.DoesNotContain("999000", body);
        Assert.DoesNotContain(procurement.Id.ToString(), body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Extended_deadline_is_returned()
    {
        await SeedApplicationsAsync();
        var hr = (await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr"))!;
        var memberId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await fixture.Factory.Services.GetRequiredService<EgxGenesis.Modules.Access.IAccess>()
            .GrantMembershipAsync(hr.Id, memberId, creator: false, reviewer: false);

        var dueAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        await SeedTaskAsync(hr.Id, TaskId, dueAt, assigneeId: memberId);
        var notice = await notices.CreateAsync(hr.Id, StartsAt.UtcDateTime, EndsAt.UtcDateTime,
            "database failover", UserU);
        await notices.CloseAsync(notice.Id, UserU);

        using var browser = fixture.CreateBrowser();
        var attempt = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(BffLoginFixture.HrOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(attempt.LoggedIn);
        using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var task = json.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == TaskId);
        Assert.Equal(new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero),
            task.GetProperty("dueAt").GetDateTimeOffset());
    }

    private async Task<long> CountAsync(string sql, Guid id) =>
        (await db.AdminQueryAsync(sql, reader => reader.GetInt64(0), id)).Single();

    private async Task SeedAppAsync(Guid id, string slug) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("applications"), null,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, $3) ON CONFLICT (id) DO NOTHING",
                    conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(slug);
                cmd.Parameters.AddWithValue(slug);
                return await cmd.ExecuteNonQueryAsync();
            });

    private Task SeedTimerAsync(Guid taskId, string kind, DateTime fireAt, bool sent = false) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), AppA,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.human_task_timers (id, application_id, human_task_id, kind, fire_at, sent_at)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    """, conn);
                cmd.Parameters.AddWithValue(Guid.NewGuid());
                cmd.Parameters.AddWithValue(AppA);
                cmd.Parameters.AddWithValue(taskId);
                cmd.Parameters.AddWithValue(kind);
                cmd.Parameters.AddWithValue(fireAt);
                cmd.Parameters.AddWithValue(sent ? fireAt : DBNull.Value);
                return await cmd.ExecuteNonQueryAsync();
            });

    private async Task SeedApplicationsAsync()
    {
        await db.ResetDataAsync();
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("applications"), null,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO applications.applications (id, slug, name) VALUES ($1, 'app-a', 'App A') ON CONFLICT (id) DO NOTHING",
                    conn);
                cmd.Parameters.AddWithValue(AppA);
                return await cmd.ExecuteNonQueryAsync();
            });
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, string path, object body)
    {
        var token = await BffLoginFixture.CsrfTokenAsync(browser, BffLoginFixture.PlatformOrigin);
        using var request = new HttpRequestMessage(method, new Uri(BffLoginFixture.PlatformOrigin, path))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private async Task LoginAsAdminAsync(HttpClient browser) =>
        await LoginAsync(browser, "sara.adel", "sara-dev-only");

    private static async Task LoginAsync(HttpClient browser, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private async Task SeedTaskAsync(Guid applicationId, Guid taskId, DateTime dueAt,
        string state = "Pending", Guid? assigneeId = null)
    {
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.human_tasks (id, application_id, assignee_id, due_at, state, workflow_instance_id)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    """, conn);
                cmd.Parameters.AddWithValue(taskId);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(assigneeId ?? UserU);
                cmd.Parameters.AddWithValue(dueAt);
                cmd.Parameters.AddWithValue(state);
                cmd.Parameters.AddWithValue(taskId.ToString());
                return await cmd.ExecuteNonQueryAsync();
            });
    }

    private async Task<DateTime> DueAtAsync(Guid taskId) =>
        (await db.AdminQueryAsync("SELECT due_at FROM workflows.human_tasks WHERE id = $1",
            reader => reader.GetDateTime(0), taskId)).Single();
}
