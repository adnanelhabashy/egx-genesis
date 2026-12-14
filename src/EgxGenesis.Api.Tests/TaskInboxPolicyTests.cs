using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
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
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), AppA, null, PartnerScope.Internal,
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
            SharedTablesFixture.ConnectionStringFor("workflows"), null, null, PartnerScope.Internal,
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
            SharedTablesFixture.ConnectionStringFor("workflows"), AppA, UserU, PartnerScope.Internal,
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
            SharedTablesFixture.ConnectionStringFor("workflows"), null, UserU, PartnerScope.Internal,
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

        Assert.Equal(["isolation", "partner_scope", "resume_worker", "task_inbox", "timer_worker"],
            policies.Select(p => p.Name));
        Assert.Equal("*", policies.Single(p => p.Name == "isolation").Cmd);
        Assert.Equal("*", policies.Single(p => p.Name == "partner_scope").Cmd);
        Assert.Equal("r", policies.Single(p => p.Name == "resume_worker").Cmd);
        Assert.Equal("r", policies.Single(p => p.Name == "task_inbox").Cmd);
        // #83: the overdue/escalation timer worker reads and escalates without a scope.
        Assert.Equal("*", policies.Single(p => p.Name == "timer_worker").Cmd);
    }

    private async Task<IReadOnlyList<Guid>> InboxAsync(Guid userId,
        IReadOnlyCollection<string>? groups = null) =>
        await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), null, userId, PartnerScope.Internal,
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
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.group_memberships (application_id, group_name) VALUES ($1, $2)",
                applicationId, group));

    private async Task AddMemberAsync(Guid applicationId, Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, userId));

    private async Task AddTaskAsync(Guid applicationId, Guid assigneeId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, assignee_id, workflow_instance_id, activity_id)
                VALUES (gen_random_uuid(), $1, $2, gen_random_uuid()::text, 'activity-1')
                """,
                applicationId, assigneeId));

    [Fact]
    public async Task Queue_task_of_another_partner_is_hidden_and_404()
    {
        await db.ResetDataAsync();
        var partnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var partnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        await SeedPartnerAsync(partnerA, UserU);
        await SeedPartnerAsync(partnerB, UserV);

        var services = new ServiceCollection();
        services.AddSingleton(access);
        services.AddSingleton(partnerScope);
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        var provider = services.BuildServiceProvider();
        var records = provider.GetRequiredService<IRecords>();
        var workflows = new ServiceCollection()
            .AddSingleton(records)
            .AddSingleton(partnerScope)
            .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
            .BuildServiceProvider()
            .GetRequiredService<IWorkflows>();

        var created = await records.CreateAsync(AppA, UserU, [], "Disclosure", 1,
            """{"amount": 10, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var taskId = await workflows.OpenTask(AppA, null, "approver", "role", "Approve disclosure",
            $"instance-{created.Id:N}", "activity-1", "execution-1", "review", 1, created.Id!.Value,
            [HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return]);

        // Company B's approver holds the same Application Role, yet the queue task is absent
        // from the inbox and both claim and complete answer as an unknown task (404).
        Assert.Empty(await workflows.Inbox(UserV, []));
        Assert.Equal(TaskActionStatus.NotFound,
            (await workflows.ClaimTask(AppA, taskId, UserV, [], 1)).Status);
        Assert.Equal(TaskCompletionStatus.NotFound,
            (await workflows.CompleteTask(AppA, taskId, UserV, [], 1, HumanTaskOutcomes.Accept)).Status);

        Assert.Single(await workflows.Inbox(UserU, []));
        Assert.Equal(TaskActionStatus.Applied,
            (await workflows.ClaimTask(AppA, taskId, UserU, [], 1)).Status);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await workflows.CompleteTask(AppA, taskId, UserU, [], 2, HumanTaskOutcomes.Accept)).Status);
    }

    private readonly IAccess access = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IAccess>();
    private readonly IPartnerScope partnerScope = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IPartnerScope>();

    private async Task SeedPartnerAsync(Guid partnerId, Guid userId)
    {
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, userId,
            PartnerScope.ForPartner(partnerId), async conn =>
            {
                await using var partner = new NpgsqlCommand(
                    "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner')", conn);
                partner.Parameters.AddWithValue(partnerId);
                partner.Parameters.AddWithValue($"partner-{partnerId:N}");
                await partner.ExecuteNonQueryAsync();
                await using var member = new NpgsqlCommand(
                    "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)", conn);
                member.Parameters.AddWithValue(userId);
                member.Parameters.AddWithValue(partnerId);
                await member.ExecuteNonQueryAsync();
                return 0;
            });

        await AddMemberAsync(AppA, userId);
        await access.DefineRoleAsync(AppA, "approver");
        await access.GrantPermissionAsync(AppA, "approver", "create", "Disclosure");
        await access.GrantPermissionAsync(AppA, "approver", "write", "Disclosure", "amount");
        await access.GrantPermissionAsync(AppA, "approver", "write", "Disclosure", "reason");
        await access.GrantRoleToUserAsync(AppA, "approver", userId);
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("records"), AppA, userId,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
                    VALUES ($1, 'Disclosure', 1,
                        '{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string"}]}'::jsonb, $2)
                    ON CONFLICT DO NOTHING
                    """, conn);
                cmd.Parameters.AddWithValue(AppA);
                cmd.Parameters.AddWithValue(userId);
                return await cmd.ExecuteNonQueryAsync();
            });
    }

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
