using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#166: a Human Task can be assigned to "the requester's manager". The directory
/// resolves the manager's DN to a Keycloak user id when the task is created, and the task
/// stores the resolved id (ADR-0016), so a later directory change never moves it.</summary>
[Collection("Postgres")]
public sealed class ManagerAssignmentTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("16616616-0000-0000-0000-000000000001");
    private const string Rule = "requesters-manager";
    private const string Escalation = "compliance";
    private const string ManagerDn = "CN=Manager One,OU=EGX";

    [Fact]
    public async Task Task_goes_to_the_managers_user_id()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var managerId = await realm.CreateUserAsync("manager.one", "Manager One");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");
            await AddMemberAsync(managerId);
            await realm.SetUserAttributesAsync("requester.one",
                new Dictionary<string, string> { ["manager"] = ManagerDn });

            var taskId = await StartManagerTaskAsync(realm, requesterId, ManagerDn);

            Assert.Equal(managerId, await db.AdminQuerySingleAsync<Guid>(
                $"SELECT assignee_id FROM workflows.human_tasks WHERE id = '{taskId}'"));
            var task = await SnapshotAsync();
            Assert.Equal(Rule, task.Rule);
            Assert.Equal("Pending", task.State);
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Manager_change_does_not_move_tasks()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var managerOne = await realm.CreateUserAsync("manager.one", "Manager One");
            var managerTwo = await realm.CreateUserAsync("manager.two", "Manager Two");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");
            await AddMemberAsync(managerOne);
            await AddMemberAsync(managerTwo);
            await realm.SetUserAttributesAsync("requester.one",
                new Dictionary<string, string> { ["manager"] = ManagerDn });

            await StartManagerTaskAsync(realm, requesterId, ManagerDn);
            await realm.SetUserAttributesAsync("requester.one",
                new Dictionary<string, string> { ["manager"] = "CN=Manager Two,OU=EGX" });

            var task = await SnapshotAsync();
            Assert.Equal(managerOne, task.AssigneeId);
            Assert.Equal(Rule, task.Rule);
            Assert.Equal(["created"], await EventsAsync());
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Unresolved_missing()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var managerId = await realm.CreateUserAsync("manager.one", "Manager One");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");
            await AddMemberAsync(managerId);

            await StartManagerTaskAsync(realm, requesterId, managerDn: null, escalationRole: Escalation);

            await AssertUnresolvedAsync();
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Unresolved_unknown_dn()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var managerId = await realm.CreateUserAsync("manager.one", "Manager One");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");
            await AddMemberAsync(managerId);

            await StartManagerTaskAsync(realm, requesterId, "CN=Nobody In The Directory,OU=EGX",
                escalationRole: Escalation);

            await AssertUnresolvedAsync();
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Unresolved_no_membership()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            await realm.CreateUserAsync("manager.one", "Manager One");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");

            await StartManagerTaskAsync(realm, requesterId, ManagerDn, escalationRole: Escalation);

            await AssertUnresolvedAsync();
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Manager_is_requester_is_unresolved()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var requesterId = await realm.CreateUserAsync("manager.one", "Manager One");
            await AddMemberAsync(requesterId);

            await StartManagerTaskAsync(realm, requesterId, ManagerDn, escalationRole: Escalation);

            await AssertUnresolvedAsync();
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Directory_down_fails_closed()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var managerId = await realm.CreateUserAsync("manager.one", "Manager One");
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");
            await AddMemberAsync(managerId);

            // A stopped directory: the connection is refused, so nobody is resolved.
            await StartManagerTaskAsync(realm, requesterId, ManagerDn, escalationRole: Escalation,
                directoryUrl: "http://127.0.0.1:1");

            await AssertUnresolvedAsync();
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Unresolved_without_escalation_role_faults_the_activity()
    {
        await db.ResetDataAsync();
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();
            var requesterId = await realm.CreateUserAsync("requester.one", "Requester One");

            var result = await RunManagerTaskAsync(realm, requesterId, managerDn: null);

            Assert.Equal(WorkflowSubStatus.Faulted, result.WorkflowState.SubStatus);
            Assert.Contains(result.WorkflowState.Incidents,
                incident => incident.Message.Contains("manager", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(await db.AdminQueryAsync<Guid>(
                $"SELECT id FROM workflows.human_tasks WHERE application_id = '{App}'", row => row.GetGuid(0)));
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Directory_resolves_manager_dn()
    {
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            var secret = await realm.EnsureDirectoryClientAsync();
            var managerId = await realm.CreateUserAsync("manager.one", "Manager One");
            var directory = Directory(realm, secret);

            Assert.Equal(managerId, await directory.FindByDistinguishedNameAsync(ManagerDn));
            Assert.Null(await directory.FindByDistinguishedNameAsync("CN=Nobody In The Directory,OU=EGX"));
            Assert.Equal(managerId, await directory.FindByIdAsync(managerId));
            Assert.Null(await directory.FindByIdAsync(Guid.NewGuid()));
            var found = await directory.SearchAsync("Manager One", 10);
            Assert.Contains(found, user => user.Id == managerId && user.Name == "Manager One");
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Service_account_has_view_users_only()
    {
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            await realm.EnsureDirectoryClientAsync();

            Assert.Equal(["view-users"], (await realm.ServiceAccountRoleNamesAsync()).Order());
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    private async Task<Guid> StartManagerTaskAsync(KeycloakRealm realm, Guid requesterId, string? managerDn,
        string? escalationRole = null, string? directoryUrl = null)
    {
        await RunManagerTaskAsync(realm, requesterId, managerDn, escalationRole, directoryUrl);
        return await db.AdminQuerySingleAsync<Guid>(
            $"SELECT id FROM workflows.human_tasks WHERE application_id = '{App}'");
    }

    private static async Task<RunWorkflowResult> RunManagerTaskAsync(KeycloakRealm realm, Guid requesterId,
        string? managerDn, string? escalationRole = null, string? directoryUrl = null)
    {
        await using var provider = Provider(realm,
            realm.DirectoryClientSecret ?? throw new InvalidOperationException("Call EnsureDirectoryClientAsync first."),
            directoryUrl ?? KeycloakRealm.BaseUrl);
        var activity = new HumanTaskActivity
        {
            TaskName = new Input<string>("Approve the request"),
            AssignmentRule = new Input<string>(Rule),
            EscalationRole = escalationRole is null ? null : new Input<string>(escalationRole),
        };
        var workflow = new Workflow(activity);
        // The start path (#178) puts these on the instance; the Activity reads them as variables.
        workflow.Variables.Add(new Variable("ApplicationId", App));
        workflow.Variables.Add(new Variable("RequesterId", requesterId));
        if (managerDn is not null)
            workflow.Variables.Add(new Variable("RequesterManagerDn", managerDn));
        return await provider.GetRequiredService<IWorkflowRunner>().RunAsync(workflow);
    }

    private static ServiceProvider Provider(KeycloakRealm realm, string directorySecret, string directoryUrl)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Secrets:directory-client-secret"] = directorySecret,
                ["Directory:KeycloakAdminUrl"] = directoryUrl,
                ["Directory:Realm"] = realm.RealmName,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<ISecretStore>(new ConfigurationSecretStore(configuration));
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        services.AddDirectory(configuration);
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    private static DirectoryService Directory(KeycloakRealm realm, string secret) =>
        new(KeycloakRealm.BaseUrl, realm.RealmName,
            new ConfigurationSecretStore(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Secrets:directory-client-secret"] = secret,
                })
                .Build()));

    private async Task AssertUnresolvedAsync()
    {
        var task = await SnapshotAsync();
        Assert.Null(task.AssigneeId);
        Assert.Equal(Escalation, task.AssignmentRole);
        Assert.Equal(Rule, task.Rule);
        Assert.Equal("Escalated", task.State);
        Assert.Contains("assignment_unresolved", await EventsAsync());
    }

    private sealed record TaskSnapshot(Guid? AssigneeId, string? AssignmentRole, string Rule, string State);

    private async Task<TaskSnapshot> SnapshotAsync() =>
        (await db.AdminQueryAsync(
            $"""
            SELECT assignee_id, assignment_role, assignment_rule, state
            FROM workflows.human_tasks WHERE application_id = '{App}'
            """,
            row => new TaskSnapshot(row.IsDBNull(0) ? null : row.GetGuid(0),
                row.IsDBNull(1) ? null : row.GetString(1), row.GetString(2), row.GetString(3)))).Single();

    private async Task<string[]> EventsAsync() =>
        await db.AdminQuerySingleAsync<string[]>(
            $"""
            SELECT COALESCE(array_agg(event ORDER BY seq), ARRAY[]::text[])
            FROM workflows.human_task_events WHERE application_id = '{App}'
            """);

    // Membership is the Access module's own table; seed it the same way the other Workflows
    // suites do, under the Application's RLS scope.
    private static Task AddMemberAsync(Guid userId) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), App, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)", conn);
            cmd.Parameters.AddWithValue(App);
            cmd.Parameters.AddWithValue(userId);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
}
