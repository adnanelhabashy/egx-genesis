using EgxGenesis.Persistence;
using Npgsql;

// The cross-application Task Inbox (ADR-0012, issue #56): a Human Task is visible
// without an Application scope only to its current assignee, and only while they are a
// member of the task's Application. The inbox runs under its own named, SELECT-only
// policy; the tamper-evident audit records for it arrive with #58 (ADR-0023).
[Collection("Postgres")]
public sealed class TaskInboxPolicyTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid UserV = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task AssigneeExcludedByTheDistinctActorRule_SeesNothing()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), AppA, null,
            conn => ExecuteAsync(conn,
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, assignee_id, workflow_instance_id, activity_id, excluded_actor_ids)
                VALUES (gen_random_uuid(), $1, $2, gen_random_uuid()::text, 'activity-1', ARRAY[$2]::uuid[])
                """,
                AppA, UserU));

        Assert.Empty(await InboxAsync(UserU));
    }

    [Fact]
    public async Task MemberAssignee_SeesTheirTasks_AcrossApplications()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddMemberAsync(AppB, UserU);
        await AddTaskAsync(AppA, UserU);
        await AddTaskAsync(AppB, UserU);
        await AddTaskAsync(AppA, UserV); // someone else's task in a shared Application

        var inbox = await InboxAsync(UserU);
        Assert.Equal([AppA, AppB], inbox.Order());
    }

    [Fact]
    public async Task AssigneeWhoIsNotAMember_SeesNothing()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddTaskAsync(AppA, UserV); // V is the assignee but no member of AppA

        var inbox = await InboxAsync(UserV);
        Assert.Empty(inbox);
    }

    // #177 / ADR-0012, negative: being the assignee is not enough; the policy also needs a
    // Membership of the task's own Application.
    [Fact]
    public async Task MemberOfAnotherApplication_SeesAnAssignedTaskOfAnotherApplicationNo()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddTaskAsync(AppB, UserU);

        Assert.Empty(await InboxAsync(UserU));
    }

    [Fact]
    public async Task MemberWhoIsNotTheAssignee_SeesNothing()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddTaskAsync(AppA, UserV);

        var inbox = await InboxAsync(UserU);
        Assert.Empty(inbox);
    }

    [Fact]
    public async Task MissingUserSetting_SeesNothing()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddTaskAsync(AppA, UserU);

        var visible = await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), null, null,
            conn => CountAsync(conn, "SELECT count(*) FROM workflows.human_tasks"));
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task ApplicationScopedCall_WithUser_DoesNotSeeOtherApplicationsTasks()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddMemberAsync(AppB, UserU);
        await AddTaskAsync(AppA, UserU);
        await AddTaskAsync(AppB, UserU);

        var visible = await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), AppA, UserU,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand("SELECT application_id FROM workflows.human_tasks", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                var rows = new List<Guid>();
                while (await reader.ReadAsync()) rows.Add(reader.GetGuid(0));
                return rows;
            });
        Assert.Equal([AppA], visible);
    }

    [Fact]
    public async Task InboxScope_CannotWrite()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, UserU);
        await AddTaskAsync(AppA, UserU);

        // The task_inbox policy is FOR SELECT: the same scope cannot change a row it sees.
        var updated = await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), null, UserU,
            conn => ExecuteAsync(conn, "UPDATE workflows.human_tasks SET assignee_id = $1", UserV));
        Assert.Equal(0, updated);
    }

    [Fact]
    public async Task TaskInbox_IsItsOwnSelectOnlyPolicy()
    {
        var policies = await db.AdminQueryAsync(
            """
            SELECT polname, polcmd::text FROM pg_policy
            WHERE polrelid = 'workflows.human_tasks'::regclass ORDER BY polname
            """,
            reader => (Name: reader.GetString(0), Cmd: reader.GetString(1)));

        Assert.Equal(["isolation", "resume_worker", "task_inbox"], policies.Select(p => p.Name));
        Assert.Equal("*", policies.Single(p => p.Name == "isolation").Cmd);
        Assert.Equal("r", policies.Single(p => p.Name == "resume_worker").Cmd);
        Assert.Equal("r", policies.Single(p => p.Name == "task_inbox").Cmd);
    }

    private async Task<IReadOnlyList<Guid>> InboxAsync(Guid userId,
        IReadOnlyCollection<string>? groups = null) =>
        await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), null, userId,
            async conn =>
            {
                var rows = new List<Guid>();
                await using var cmd = new NpgsqlCommand(
                    "SELECT application_id FROM workflows.human_tasks", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) rows.Add(reader.GetGuid(0));
                return (IReadOnlyList<Guid>)rows;
            }, groups);

    // Issue #174: a group Membership admits its members to the inbox; the group name reaches
    // the policy as app.groups, exactly as the "groups" claim does at runtime.
    [Fact]
    public async Task Group_membership_in_inbox()
    {
        await db.ResetDataAsync();
        await AddGroupMembershipAsync(AppA, "egx-examiners");
        await AddTaskAsync(AppA, UserU);

        Assert.Equal([AppA], await InboxAsync(UserU, ["egx-examiners"]));
        Assert.Empty(await InboxAsync(UserU, ["egx-auditors"]));
        Assert.Empty(await InboxAsync(UserU));
    }

    private async Task AddGroupMembershipAsync(Guid applicationId, string group) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.group_memberships (application_id, group_name) VALUES ($1, $2)",
                applicationId, group));

    private async Task AddMemberAsync(Guid applicationId, Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, userId));

    private async Task AddTaskAsync(Guid applicationId, Guid assigneeId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId, null,
            conn => ExecuteAsync(conn,
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, assignee_id, workflow_instance_id, activity_id)
                VALUES (gen_random_uuid(), $1, $2, gen_random_uuid()::text, 'activity-1')
                """,
                applicationId, assigneeId));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
