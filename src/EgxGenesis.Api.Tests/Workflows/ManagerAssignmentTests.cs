using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    private static readonly Guid ManagerRecordId = Guid.Parse("16616616-0000-0000-0000-0000000000b0");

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
            var logs = new CapturedLogs();
            await StartManagerTaskAsync(realm, requesterId, ManagerDn, escalationRole: Escalation,
                directoryUrl: "http://127.0.0.1:1", logs: logs);

            await AssertUnresolvedAsync();
            var warning = Assert.Single(logs.Messages, message =>
                message.StartsWith("Warning:", StringComparison.Ordinal)
                && message.Contains("requester's manager", StringComparison.Ordinal));
            Assert.Contains("will escalate", warning);
            Assert.DoesNotContain("Manager One", warning);
            Assert.DoesNotContain("OU=EGX", warning);
            Assert.DoesNotContain(realm.DirectoryClientSecret!, warning);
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
            // search= is a substring match: a prefix must not stand for the whole name.
            Assert.Null(await directory.FindByDistinguishedNameAsync("CN=Manager,OU=EGX"));
            Assert.Null(await directory.FindByDistinguishedNameAsync("CN=Nobody In The Directory,OU=EGX"));
            Assert.Equal(managerId, await directory.FindByIdAsync(managerId));
            Assert.Null(await directory.FindByIdAsync(Guid.NewGuid()));
            // #82: the relay resolves the recipient's address at send time.
            Assert.Equal("manager.one@egx.test", await directory.FindEmailByIdAsync(managerId));
            Assert.Null(await directory.FindEmailByIdAsync(Guid.NewGuid()));
            var found = await directory.SearchAsync("Manager One", 10);
            Assert.Contains(found, user => user.Id == managerId && user.Name == "Manager One");
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Prefix_of_a_name_is_not_the_manager()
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

            // "Manager" is a prefix of the manager's name, not her manager; search= finds her,
            // so the exact-name check must either find nobody or the wrong person gets the task.
            await StartManagerTaskAsync(realm, requesterId, "CN=Manager,OU=EGX", escalationRole: Escalation);

            await AssertUnresolvedAsync();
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
        string? escalationRole = null, string? directoryUrl = null, CapturedLogs? logs = null)
    {
        await RunManagerTaskAsync(realm, requesterId, managerDn, escalationRole, directoryUrl, logs);
        return await db.AdminQuerySingleAsync<Guid>(
            $"SELECT id FROM workflows.human_tasks WHERE application_id = '{App}'");
    }

    private static async Task<RunWorkflowResult> RunManagerTaskAsync(KeycloakRealm realm, Guid requesterId,
        string? managerDn, string? escalationRole = null, string? directoryUrl = null,
        CapturedLogs? logs = null)
    {
        await using var provider = Provider(realm,
            realm.DirectoryClientSecret ?? throw new InvalidOperationException("Call EnsureDirectoryClientAsync first."),
            directoryUrl ?? KeycloakRealm.BaseUrl, logs);
        await SeedReleaseAsync();
        var activity = new HumanTaskActivity
        {
            TaskName = new Input<string>("Approve the request"),
            AssignmentRule = new Input<string>(Rule),
            EscalationRole = escalationRole is null ? null : new Input<string>(escalationRole),
            FormKey = new Input<string>("manager-review"),
            AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return]),
            RecordId = new Input<Guid>(ManagerRecordId),
        };
        var workflow = new Workflow(activity);
        // The start path (#178) puts these on the instance; the Activity reads them as variables.
        workflow.Variables.Add(new Variable("ApplicationId", App));
        workflow.Variables.Add(new Variable("ReleaseNo", 1));
        workflow.Variables.Add(new Variable("RecordId", ManagerRecordId));
        workflow.Variables.Add(new Variable("RequesterId", requesterId));
        if (managerDn is not null)
            workflow.Variables.Add(new Variable("RequesterManagerDn", managerDn));
        return await provider.GetRequiredService<IWorkflowRunner>().RunAsync(workflow);
    }

    private static ServiceProvider Provider(KeycloakRealm realm, string directorySecret, string directoryUrl,
        CapturedLogs? logs = null)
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
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        services.AddDirectory(configuration);
        services.AddLogging(builder =>
        {
            if (logs is not null)
                builder.AddProvider(logs);
        });
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    // #176: the step's Form Version is pinned by Release 1 of this Application.
    private static async Task SeedReleaseAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO applications.applications (id, slug, name, active_release)
            VALUES (@app, 'manager-assignment', 'Manager Assignment', 1)
            ON CONFLICT (id) DO UPDATE SET active_release = 1;
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES (@app, 'Form', 'manager-review', 1, 0,
                    '{"name":"Manager review","entity":"Request","components":[{"type":"textfield","key":"note","label":"Note"}]}'::jsonb,
                    @actor)
            ON CONFLICT DO NOTHING;
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES (@app, 1,
                    '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"manager-review","version":1}],"workflows":[]}'::jsonb,
                    @actor)
            ON CONFLICT DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("app", App);
        command.Parameters.AddWithValue("actor", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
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

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly List<string> messages = [];
        public IReadOnlyList<string> Messages => messages;
        public ILogger CreateLogger(string categoryName) => new Logger(messages);
        public void Dispose() { }

        private sealed class Logger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                messages.Add($"{logLevel}: {formatter(state, exception)} {exception?.Message}");
        }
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
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), App, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)", conn);
            cmd.Parameters.AddWithValue(App);
            cmd.Parameters.AddWithValue(userId);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
}
