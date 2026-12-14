using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

// Optional Due Times, reminders and escalation (ADR-0034, issue #83): all three settings
// are off unless the Creator configures them, a configured reminder fires once, and an
// overdue task escalates to its Escalation Application Role.
[Collection("Postgres")]
public sealed class DueTimeTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("83838383-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("83838383-0000-0000-0000-00000000000b");
    private static readonly Guid Actor = Guid.Parse("83838383-0000-0000-0000-0000000000a0");
    private static readonly Guid Other = Guid.Parse("83838383-0000-0000-0000-0000000000a1");
    private static readonly Guid RecordId = Guid.Parse("83838383-0000-0000-0000-0000000000c0");
    private static readonly DateTimeOffset DueAt = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Timers_table_is_isolated()
    {
        await db.ResetDataAsync();
        var taskId = await OpenTask(AppA, Actor, "instance-isolated");
        await InsertTimerAsync(AppA, taskId, "reminder", DueAt);

        Assert.Equal(1L, await CountTimersAsync(AppA));
        Assert.Equal(0L, await CountTimersAsync(AppB));
        // No Application scope and no worker claim: even the owning Application's row is hidden.
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM workflows.human_task_timers WHERE application_id IS NULL"));

        var module = SharedTablesFixture.ConnectionStringFor("workflows");
        Assert.Equal(0, await ClaimWithWorkerAsync(module, timerWorker: false));
        Assert.Equal(1, await ClaimWithWorkerAsync(module, timerWorker: true));
    }

    [Fact]
    public async Task Due_at_and_timers_written()
    {
        await db.ResetDataAsync();
        var id = await OpenTask(AppA, Actor, "instance-due",
            dueAt: DueAt, reminderOffsetsMinutes: [-10, 5], escalationAfterMinutes: 30,
            escalationRole: "examiner");

        Assert.True(await db.AdminQuerySingleAsync<bool>(
            $"SELECT due_at = '{DueAt:O}'::timestamptz FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal("{-10,5}:30", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT reminder_offsets_minutes::text || ':' || escalation_after_minutes
             FROM workflows.human_tasks WHERE id = '{id}'
             """));
        var timers = await db.AdminQueryAsync(
            $"SELECT kind, fire_at FROM workflows.human_task_timers WHERE human_task_id = '{id}' ORDER BY fire_at",
            row => (row.GetString(0), row.GetFieldValue<DateTimeOffset>(1)));
        Assert.Equal(
            [("reminder", DueAt.AddMinutes(-10)), ("reminder", DueAt.AddMinutes(5)),
             ("escalation", DueAt.AddMinutes(30))], timers);
    }

    [Fact]
    public async Task No_settings_no_timers()
    {
        await db.ResetDataAsync();
        var id = await OpenTask(AppA, Actor, "instance-plain");

        Assert.Equal("::", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT coalesce(due_at::text, '') || ':' || coalesce(reminder_offsets_minutes::text, '')
                    || ':' || coalesce(escalation_after_minutes::text, '')
             FROM workflows.human_tasks WHERE id = '{id}'
             """));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_timers WHERE human_task_id = '{id}'"));
        Assert.Equal(0, await ReminderWorker(new RecordingOutbox()).TickAsync(DueAt.AddDays(1)));
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(5, 10)]
    public async Task Reminder_fires_once(int offsetMinutes, int minutesPastDue)
    {
        await db.ResetDataAsync();
        var outbox = new RecordingOutbox();
        var id = await OpenTask(AppA, Actor, $"instance-reminder-{offsetMinutes}",
            dueAt: DueAt.AddMinutes(5), reminderOffsetsMinutes: [offsetMinutes]);
        var worker = ReminderWorker(outbox);

        Assert.Equal(1, await worker.TickAsync(DueAt.AddMinutes(minutesPastDue)));
        var row = Assert.Single(outbox.Rows);
        Assert.Equal(id, row.HumanTaskId);
        Assert.Equal(Actor, row.UserId);
        Assert.Equal("task.reminder", row.Kind);
        Assert.False(row.Escalated);

        Assert.Equal(0, await worker.TickAsync(DueAt.AddMinutes(minutesPastDue)));
        Assert.Single(outbox.Rows);
    }

    [Fact]
    public async Task Escalation_notifies_and_reassigns()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Other);
        await DefineRoleAsync(AppA, "examiner");
        await GrantRoleAsync(AppA, "examiner", Other);
        var outbox = new RecordingOutbox();
        var id = await OpenTask(AppA, Actor, "instance-escalation",
            dueAt: DueAt, escalationAfterMinutes: 1, escalationRole: "examiner");
        var worker = ReminderWorker(outbox);

        Assert.Equal(1, await worker.TickAsync(DueAt.AddMinutes(1)));
        var row = Assert.Single(outbox.Rows);
        Assert.Equal(id, row.HumanTaskId);
        Assert.Equal(Other, row.UserId);
        Assert.True(row.Escalated);
        Assert.Equal("Escalated:2", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal("escalated:examiner:null", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT event || ':' || to_role || ':' || coalesce(actor_id::text, 'null')
             FROM workflows.human_task_events
             WHERE human_task_id = '{id}' AND event = 'escalated'
             """));

        // The task keeps its assignee; a role holder reassigns it through #67.
        Assert.Equal(TaskActionStatus.Applied, (await Workflows().ReassignTask(
            AppA, id, Other, Other, null, "user", 2)).Status);
        Assert.Equal("Pending:3", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Done_never_fires()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        var completed = await OpenTask(AppA, Actor, "instance-completed",
            dueAt: DueAt, reminderOffsetsMinutes: [0], escalationAfterMinutes: 1,
            escalationRole: "examiner");
        Assert.Equal(TaskCompletionStatus.Completed, (await Workflows().CompleteTask(
            AppA, completed, Actor, [], 1, HumanTaskOutcomes.Accept)).Status);
        var cancelled = await OpenTask(AppA, Actor, "instance-cancelled",
            dueAt: DueAt, reminderOffsetsMinutes: [0], escalationAfterMinutes: 1,
            escalationRole: "examiner");
        await Workflows().MarkInstanceAsync(AppA, "instance-cancelled", state: "Cancelled",
            cancelledBy: Actor);

        var outbox = new RecordingOutbox();
        Assert.Equal(0, await ReminderWorker(outbox).TickAsync(DueAt.AddMinutes(2)));
        Assert.Empty(outbox.Rows);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM workflows.human_task_timers
             WHERE human_task_id IN ('{completed}', '{cancelled}') AND sent_at IS NULL
             """));
    }

    private ReminderWorker ReminderWorker(IOutbox outbox) =>
        new(() => SharedTablesFixture.ConnectionStringFor("workflows"), outbox);

    private IWorkflows Workflows()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        return services.BuildServiceProvider().GetRequiredService<IWorkflows>();
    }

    private Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string workflowInstanceId,
        DateTimeOffset? dueAt = null, IReadOnlyList<int>? reminderOffsetsMinutes = null,
        int? escalationAfterMinutes = null, string? escalationRole = null) =>
        Workflows().OpenTask(applicationId, assigneeId, null, "user", "Review disclosure",
            workflowInstanceId, "activity-1", "execution-1", "review", 1, RecordId,
            [HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return], dueAt, reminderOffsetsMinutes,
            escalationAfterMinutes, distinctFromActivityIds: null, escalationRole);

    private Task InsertTimerAsync(Guid applicationId, Guid taskId, string kind, DateTimeOffset fireAt) =>
        ExecuteAsync(applicationId,
            """
            INSERT INTO workflows.human_task_timers (id, application_id, human_task_id, kind, fire_at)
            VALUES ($1, $2, $3, $4, $5)
            """, Guid.NewGuid(), applicationId, taskId, kind, fireAt);

    private Task<long> CountTimersAsync(Guid applicationId) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT count(*) FROM workflows.human_task_timers", conn);
                return (long)(await cmd.ExecuteScalarAsync())!;
            });

    // The worker's claim, as the egx_workflows role: one row only while it declares the claim.
    private static async Task<int> ClaimWithWorkerAsync(string connectionString, bool timerWorker)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var declare = new NpgsqlCommand(
            "SELECT set_config('app.partner_mode', 'internal', true), set_config('app.timer_worker', $1, true)",
            conn, tx))
        {
            declare.Parameters.AddWithValue(timerWorker ? "on" : "off");
            await declare.ExecuteNonQueryAsync();
        }
        await using var claim = new NpgsqlCommand(
            """
            UPDATE workflows.human_task_timers SET sent_at = now()
            WHERE id = (SELECT id FROM workflows.human_task_timers
                        WHERE sent_at IS NULL ORDER BY fire_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            """, conn, tx);
        var claimed = await claim.ExecuteNonQueryAsync();
        await tx.RollbackAsync();
        return claimed;
    }

    private async Task AddMemberAsync(Guid applicationId, Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId,
            null, PartnerScope.Internal, conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, userId));

    private Task DefineRoleAsync(Guid applicationId, string role) => ExecuteAccessAsync(applicationId,
        "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)",
        applicationId, role);

    private Task GrantRoleAsync(Guid applicationId, string role, Guid userId) => ExecuteAccessAsync(
        applicationId,
        "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, $2, 'user', $3)",
        applicationId, role, userId.ToString());

    private Task ExecuteAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId,
            null, PartnerScope.Internal, conn => ExecuteAsync(conn, sql, args));

    private Task ExecuteAccessAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId,
            null, PartnerScope.Internal, conn => ExecuteAsync(conn, sql, args));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }
}

internal sealed class RecordingOutbox : IOutbox
{
    public List<RecordedNotification> Rows { get; } = [];

    public Task Enqueue(string kind, object payload, string? dedupKey)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload, payload.GetType()));
        var root = json.RootElement;
        Rows.Add(new RecordedNotification(kind, root.GetProperty("userId").GetGuid(), dedupKey,
            root.GetProperty("humanTaskId").GetGuid(),
            root.TryGetProperty("escalated", out var escalated) && escalated.GetBoolean()));
        return Task.CompletedTask;
    }
}

internal sealed record RecordedNotification(string Kind, Guid UserId, string? DedupKey,
    Guid HumanTaskId, bool Escalated);
