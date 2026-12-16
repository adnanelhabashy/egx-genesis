using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

// Out-of-office delegation (ADR-0048, issue #84): a person hands their named Human Tasks
// to a colleague for a date range, only while the colleague holds the same Application
// Role; completion is audited "done by X on behalf of Y" and the Distinct-Actor Rule
// (ADR-0049) counts both people.
[Collection("Postgres")]
public sealed class DelegationTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("84848484-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("84848484-0000-0000-0000-00000000000b");
    private static readonly Guid UserU = Guid.Parse("84848484-0000-0000-0000-0000000000a0");
    private static readonly Guid UserV = Guid.Parse("84848484-0000-0000-0000-0000000000a1");
    private static readonly Guid PartnerA = Guid.Parse("84848484-0000-0000-0000-0000000000b0");
    private static readonly Guid PartnerB = Guid.Parse("84848484-0000-0000-0000-0000000000b1");
    private static readonly Guid RecordId = Guid.Parse("84848484-0000-0000-0000-0000000000c0");

    // Every test runs as 2026-01-07 UTC so the fixed delegation dates mean the same thing.
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 7, 12, 0, 0, TimeSpan.Zero));

    private readonly IAccess access = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IAccess>();

    [Fact]
    public async Task Create_stores_the_row()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();

        var result = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(201, result.StatusCode);
        Assert.Null(result.Error);
        Assert.NotNull(result.Id);
        Assert.Equal($"{UserV}:examiner:2026-01-05:2026-01-09:",
            await db.AdminQuerySingleAsync<string>(
                $"""
                 SELECT delegate_id || ':' || role_name || ':' || from_date || ':' || to_date || ':' ||
                        coalesce(revoked_at::text, '')
                 FROM access.delegations WHERE id = '{result.Id}'
                 """));
        Assert.Equal("none", await db.AdminQuerySingleAsync<string>(
            $"SELECT coalesce(partner_owner_id::text, 'none') FROM access.delegations WHERE id = '{result.Id}'"));
        // ADR-0048: the delegation itself is audited, not only the delegated completion.
        Assert.Equal($"{UserU}:{UserV}:examiner", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT actor || ':' || (details->>'delegate') || ':' || (details->>'role')
             FROM audit.audit_records
             WHERE event_type = 'delegation.created' AND details->>'delegation' = '{result.Id}'
             """));
    }

    [Fact]
    public async Task Delegate_without_the_role_is_rejected()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(UserU);
        await AddMemberAsync(UserV);
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU); // only the delegator holds it

        var result = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("delegate_without_role", result.Error);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM access.delegations"));
    }

    [Fact]
    public async Task Cross_partner_rejected()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);

        var rejected = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(400, rejected.StatusCode);
        Assert.Equal("cross_partner", rejected.Error);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM access.delegations"));

        // The same Partner is allowed, and the delegator's Partner is stored for scoping.
        await db.AdminExecuteAsync(
            $"UPDATE access.partner_users SET partner_id = '{PartnerA}' WHERE user_id = '{UserV}'");
        var allowed = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        Assert.Equal(201, allowed.StatusCode);
        Assert.Equal(PartnerA, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT partner_owner_id FROM access.delegations WHERE id = '{allowed.Id}'"));
    }

    [Fact]
    public async Task Another_application_cannot_reach_it_and_only_the_delegator_revokes()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        var created = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var id = created.Id!.Value;

        Assert.Empty(await Delegations().ListAsync(AppB, UserU));
        Assert.False(await Delegations().RevokeAsync(AppB, UserU, id));

        // Both are Members of Application A only, so Application B refuses the delegation.
        var other = await Delegations().CreateAsync(AppB, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        Assert.Equal(403, other.StatusCode);
        Assert.Equal("not_a_member", other.Error);

        // Someone else's delegation is a 404-shaped refusal, even for a Member holding the role.
        Assert.False(await Delegations().RevokeAsync(AppA, UserV, id));
        Assert.Null(Assert.Single(await Delegations().ListAsync(AppA, UserU)).RevokedAt);

        Assert.True(await Delegations().RevokeAsync(AppA, UserU, id));
        Assert.NotNull(Assert.Single(await Delegations().ListAsync(AppA, UserU)).RevokedAt);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM audit.audit_records WHERE event_type = 'delegation.revoked' " +
            $"AND details->>'delegation' = '{id}'"));
        Assert.False(await Delegations().RevokeAsync(AppA, UserU, id)); // already revoked
    }

    [Fact]
    public async Task Delegated_task_goes_to_delegate()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        var id = await OpenTask(AppA, UserU, "instance-delegated", "activity-1");

        Assert.Equal($"{UserV}:delegation:Pending:{UserU}", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT assignee_id || ':' || assignment_rule || ':' || state || ':' || on_behalf_of
             FROM workflows.human_tasks WHERE id = '{id}'
             """));
        Assert.Equal($"{UserU}>{UserV}:user>delegation", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT from_assignee_id || '>' || to_assignee_id || ':' || from_rule || '>' || to_rule
             FROM workflows.human_task_events WHERE human_task_id = '{id}' AND event = 'delegated'
             """));
        Assert.Contains(await Workflows().Inbox(UserV, []), task => task.Id == id && task.OnBehalfOf == UserU);
        Assert.DoesNotContain(await Workflows().Inbox(UserU, []), task => task.Id == id);
    }

    [Fact]
    public async Task Existing_tasks_stay()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        var before = await OpenTask(AppA, UserU, "instance-before", "activity-1");

        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var during = await OpenTask(AppA, UserU, "instance-during", "activity-1");
        Assert.Equal($"{UserV}:delegation", await AssignmentAsync(during));

        await Delegations().RevokeAsync(AppA, UserU, (await Delegations().ListAsync(AppA, UserU))[0].Id);

        // Neither an open task from before the delegation nor the already-delegated one moves.
        Assert.Equal($"{UserU}:user", await AssignmentAsync(before));
        Assert.Equal($"{UserV}:delegation", await AssignmentAsync(during));
        Assert.Equal("none", await db.AdminQuerySingleAsync<string>(
            $"SELECT coalesce(on_behalf_of::text, 'none') FROM workflows.human_tasks WHERE id = '{before}'"));
    }

    [Fact]
    public async Task Expiry_stops_new()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();

        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 6)); // ended yesterday
        var expired = await OpenTask(AppA, UserU, "instance-expired", "activity-1");
        Assert.Equal($"{UserU}:user", await AssignmentAsync(expired));

        var active = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        Assert.Equal($"{UserV}:delegation",
            await AssignmentAsync(await OpenTask(AppA, UserU, "instance-active", "activity-1")));

        await Delegations().RevokeAsync(AppA, UserU, active.Id!.Value);
        var revoked = await OpenTask(AppA, UserU, "instance-revoked", "activity-1");
        Assert.Equal($"{UserU}:user", await AssignmentAsync(revoked));
    }

    [Fact]
    public async Task Completion_names_both()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var id = await OpenTask(AppA, UserU, "instance-completed", "activity-1");

        var completion = await Workflows().CompleteTask(AppA, id, UserV, [], 1, HumanTaskOutcomes.Accept);

        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);
        Assert.Equal(UserV, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT completed_by FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal($"{UserV}:{UserU}", await db.AdminQuerySingleAsync<string>(
            $"""
             SELECT actor_id || ':' || to_assignee_id FROM workflows.human_task_events
             WHERE human_task_id = '{id}' AND event = 'completed_on_behalf'
             """));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM audit.audit_records
             WHERE event_type = 'task.completed' AND actor = 'human_task:{id}'
               AND details->>'actor' = '{UserV}' AND details->>'onBehalfOf' = '{UserU}'
             """));
    }

    [Fact]
    public async Task Distinct_actor_uses_delegate()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var first = await OpenTask(AppA, UserU, "instance-da", "step-1");
        Assert.Equal(TaskCompletionStatus.Completed,
            (await Workflows().CompleteTask(AppA, first, UserV, [], 1, HumanTaskOutcomes.Accept)).Status);

        var next = await OpenTask(AppA, UserV, "instance-da", "step-2", ["step-1"], "compliance");

        // Both the delegate who acted and the delegator count as actors of the earlier step.
        Assert.Equal("Escalated", await StateAsync(next));
        Assert.True(await db.AdminQuerySingleAsync<bool>(
            $"SELECT excluded_actor_ids @> ARRAY['{UserU}','{UserV}']::uuid[] " +
            $"AND excluded_actor_ids <@ ARRAY['{UserU}','{UserV}']::uuid[] " +
            $"FROM workflows.human_tasks WHERE id = '{next}'"));
        Assert.Equal(TaskCompletionStatus.Excluded,
            (await Workflows().CompleteTask(AppA, next, UserV, [], 1, HumanTaskOutcomes.Accept)).Status);
    }

    [Fact]
    public async Task Delegator_cannot_do_next_step_after_delegate_acted()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var first = await OpenTask(AppA, UserU, "instance-da2", "step-1");
        Assert.Equal(TaskCompletionStatus.Completed,
            (await Workflows().CompleteTask(AppA, first, UserV, [], 1, HumanTaskOutcomes.Accept)).Status);

        // The delegation ends before the later step, so this one is named to the delegator.
        await Delegations().RevokeAsync(AppA, UserU, (await Delegations().ListAsync(AppA, UserU))[0].Id);
        var next = await OpenTask(AppA, UserU, "instance-da2", "step-2", ["step-1"], "compliance");

        Assert.Equal($"{UserU}:user", await AssignmentAsync(next));
        Assert.Equal("Escalated", await StateAsync(next));
        Assert.Equal(TaskCompletionStatus.Excluded,
            (await Workflows().CompleteTask(AppA, next, UserU, [], 1, HumanTaskOutcomes.Accept)).Status);
        // Nor can either person be handed the excluded step.
        Assert.Equal(TaskActionStatus.Invalid,
            (await Workflows().ReassignTask(AppA, next, UserU, UserV, null, "user", 1)).Status);
        Assert.Equal(TaskActionStatus.Invalid,
            (await Workflows().ReassignTask(AppA, next, UserV, UserU, null, "user", 1)).Status);
    }

    private Task<string> StateAsync(Guid taskId) =>
        db.AdminQuerySingleAsync<string>($"SELECT state FROM workflows.human_tasks WHERE id = '{taskId}'");

    private Task<Guid> OpenTask(Guid applicationId, Guid assigneeId, string workflowInstanceId,
        string activityId, IReadOnlyCollection<string>? distinctFrom = null, string? escalationRole = null) =>
        Workflows().OpenTask(applicationId, assigneeId, null, "user", "Review disclosure",
            workflowInstanceId, activityId, $"execution-{activityId}", "review", 1, RecordId,
            HumanTaskOutcomes.All, distinctFromActivityIds: distinctFrom,
            escalationRole: escalationRole);

    private Task<string> AssignmentAsync(Guid taskId) =>
        db.AdminQuerySingleAsync<string>(
            $"SELECT assignee_id || ':' || assignment_rule FROM workflows.human_tasks WHERE id = '{taskId}'");

    [Fact]
    public async Task Choices_offer_only_held_roles_and_member_colleagues()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await access.DefineRoleAsync(AppA, "approver");
        await access.GrantRoleToUserAsync(AppA, "approver", UserV); // U does not hold it

        var forU = await Delegations().ListChoicesAsync(AppA, UserU);

        var choice = Assert.Single(forU);
        Assert.Equal("examiner", choice.RoleName);
        Assert.Equal([UserV], choice.Colleagues);
    }

    [Fact]
    public async Task Choices_are_empty_for_a_non_member()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();

        Assert.Empty(await Delegations().ListChoicesAsync(AppB, UserU));
    }

    private IDelegations Delegations() => new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IDelegations>();

    private IWorkflows Workflows()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        services.AddSingleton<TimeProvider>(clock);
        return services.BuildServiceProvider().GetRequiredService<IWorkflows>();
    }

    // Both people are Members and both hold 'examiner' directly: the positive baseline.
    private async Task SeedExaminersAsync()
    {
        await AddMemberAsync(UserU);
        await AddMemberAsync(UserV);
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);
        await access.GrantRoleToUserAsync(AppA, "examiner", UserV);
    }

    private Task AddMemberAsync(Guid userId) =>
        access.GrantMembershipAsync(AppA, userId, creator: false, reviewer: false);

    private async Task SeedPartnerAsync(Guid partnerId, Guid userId)
    {
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, userId,
            PartnerScope.ForPartner(partnerId), async conn =>
            {
                await using var partner = new NpgsqlCommand(
                    "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3) ON CONFLICT (id) DO NOTHING",
                    conn);
                partner.Parameters.AddWithValue(partnerId);
                partner.Parameters.AddWithValue($"partner-{partnerId:N}");
                partner.Parameters.AddWithValue("Partner");
                await partner.ExecuteNonQueryAsync();
                await using var member = new NpgsqlCommand(
                    "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2) ON CONFLICT (user_id) DO NOTHING",
                    conn);
                member.Parameters.AddWithValue(userId);
                member.Parameters.AddWithValue(partnerId);
                await member.ExecuteNonQueryAsync();
                return 0;
            });
    }
}
