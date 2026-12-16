using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

[Collection("Postgres")]
public sealed class AssignableUsersTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Role_holders_return_name_and_department_and_role_query_switches_the_list()
    {
        using var host = await CreateDirectoryHostAsync();
        using var browser = await LoginAsync(host, "sara.adel", "sara-dev-only");
        var application = await HrAsync();
        var amira = await fixture.Realm.GetUserIdAsync("amira.hassan");
        var ahmed = await fixture.Realm.GetUserIdAsync("ahmed.mahmoud");
        var sara = await fixture.Realm.GetUserIdAsync("sara.adel");
        var approver = $"approver-{Guid.NewGuid():N}";
        var requester = $"requester-{Guid.NewGuid():N}";
        await GrantHolderAsync(application.Id, approver, amira);
        await GrantHolderAsync(application.Id, approver, ahmed);
        await GrantHolderAsync(application.Id, requester, sara);
        var taskId = await TaskInboxEndpointsTests.AddQueuedAsync(application.Id, approver);

        using var response = await browser.GetAsync(Url(taskId, application.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(approver, body.GetProperty("taskRole").GetString());
        Assert.Equal(approver, body.GetProperty("role").GetString());
        var roles = body.GetProperty("roles").EnumerateArray().Select(role => role.GetString()).ToArray();
        Assert.Contains(approver, roles);
        Assert.Contains(requester, roles);

        var users = body.GetProperty("users").EnumerateArray().ToArray();
        Assert.Equal(2, users.Length);
        Assert.Equal(ahmed, users[0].GetProperty("id").GetGuid());
        Assert.Equal("Ahmed Mahmoud", users[0].GetProperty("displayName").GetString());
        Assert.Equal("ahmed.mahmoud", users[0].GetProperty("username").GetString());
        Assert.Equal(JsonValueKind.Null, users[0].GetProperty("department").ValueKind);
        Assert.Equal(amira, users[1].GetProperty("id").GetGuid());
        Assert.Equal("Amira Hassan", users[1].GetProperty("displayName").GetString());
        Assert.Equal("amira.hassan", users[1].GetProperty("username").GetString());
        Assert.Equal("Disclosure Operations", users[1].GetProperty("department").GetString());

        using var switched = await browser.GetAsync(Url(taskId, application.Id, requester));
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        var switchedBody = JsonDocument.Parse(await switched.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(approver, switchedBody.GetProperty("taskRole").GetString());
        Assert.Equal(requester, switchedBody.GetProperty("role").GetString());
        var switchedUser = Assert.Single(switchedBody.GetProperty("users").EnumerateArray());
        Assert.Equal(sara, switchedUser.GetProperty("id").GetGuid());
        Assert.Equal("Sara Adel", switchedUser.GetProperty("displayName").GetString());
        Assert.Equal("Platform Operations", switchedUser.GetProperty("department").GetString());

        using var unknown = await browser.GetAsync(Url(taskId, application.Id, "missing-role"));
        var fallback = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(approver, fallback.GetProperty("role").GetString());
        Assert.Equal(2, fallback.GetProperty("users").GetArrayLength());
    }

    [Fact]
    public async Task Current_assignee_excluded_actors_and_null_role_are_handled()
    {
        using var host = await CreateDirectoryHostAsync();
        using var browser = await LoginAsync(host, "sara.adel", "sara-dev-only");
        var application = await HrAsync();
        var amira = await fixture.Realm.GetUserIdAsync("amira.hassan");
        var ahmed = await fixture.Realm.GetUserIdAsync("ahmed.mahmoud");
        var sara = await fixture.Realm.GetUserIdAsync("sara.adel");
        var role = $"excluded-picker-{Guid.NewGuid():N}";
        foreach (var userId in new[] { amira, ahmed, sara })
            await GrantHolderAsync(application.Id, role, userId);
        var taskId = await TaskInboxEndpointsTests.AddQueuedAsync(application.Id, role, [ahmed]);
        await WorkflowsAsync(application.Id,
            "UPDATE workflows.human_tasks SET state = 'Claimed', assignee_id = $3, claimed_by = $3 WHERE id = $1 AND application_id = $2",
            taskId, application.Id, amira);

        using var response = await browser.GetAsync(Url(taskId, application.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var remaining = Assert.Single(body.GetProperty("users").EnumerateArray());
        Assert.Equal(sara, remaining.GetProperty("id").GetGuid());

        var directId = Guid.NewGuid();
        await WorkflowsAsync(application.Id,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, assignment_rule, workflow_instance_id, activity_id)
            VALUES ($1, $2, $3, 'Direct review', 'user', $4, 'activity-1')
            """, directId, application.Id, amira, $"elsa-{directId:N}");
        using var direct = await browser.GetAsync(Url(directId, application.Id));
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        var directBody = JsonDocument.Parse(await direct.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, directBody.GetProperty("taskRole").ValueKind);
        Assert.Equal(JsonValueKind.Null, directBody.GetProperty("role").ValueKind);
        Assert.Empty(directBody.GetProperty("users").EnumerateArray());
    }

    [Fact]
    public async Task Permission_and_application_scope_are_enforced()
    {
        var application = await HrAsync();
        var procurement = (await fixture.Factory.Services.GetRequiredService<IApplications>()
            .FindBySlugAsync("procurement"))!;
        var role = $"picker-auth-{Guid.NewGuid():N}";
        var taskId = await TaskInboxEndpointsTests.AddQueuedAsync(application.Id, role);

        // A plain member without 'reassign' on HumanTask is refused.
        using var member = await LoginAsync(fixture.Factory, "ahmed.mahmoud", "ahmed-dev-only");
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, await fixture.Realm.GetUserIdAsync("ahmed.mahmoud"), false, false);
        using var denied = await member.GetAsync(Url(taskId, application.Id));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var admin = await LoginAsync(fixture.Factory, "sara.adel", "sara-dev-only");
        using var otherApp = await admin.GetAsync(Url(taskId, procurement.Id));
        Assert.Equal(HttpStatusCode.NotFound, otherApp.StatusCode);
        Assert.Equal("unknown_task", JsonDocument.Parse(await otherApp.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        using var missingApp = await admin.GetAsync(new Uri(PlatformOrigin, $"/api/tasks/{taskId}/assignable"));
        Assert.Equal(HttpStatusCode.BadRequest, missingApp.StatusCode);

        // A non-admin holder of the Application's 'reassign' permission may read the list.
        var amira = await fixture.Realm.GetUserIdAsync("amira.hassan");
        await GrantHolderAsync(application.Id, role, amira);
        await TaskInboxEndpointsTests.ExecuteAccess(application.Id,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, $2, 'reassign', 'HumanTask', '') ON CONFLICT DO NOTHING
            """, role);
        using var reassigner = await LoginAsync(fixture.Factory, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var allowed = await reassigner.GetAsync(Url(taskId, application.Id));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Directory_failure_falls_back_to_the_user_id()
    {
        using var host = fixture.CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDirectory>();
                services.AddSingleton<IDirectory>(new FailingDirectory());
            }));
        using var browser = await LoginAsync(host, "sara.adel", "sara-dev-only");
        var application = await HrAsync();
        var amira = await fixture.Realm.GetUserIdAsync("amira.hassan");
        var role = $"outage-{Guid.NewGuid():N}";
        await GrantHolderAsync(application.Id, role, amira);
        var taskId = await TaskInboxEndpointsTests.AddQueuedAsync(application.Id, role);

        using var response = await browser.GetAsync(Url(taskId, application.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = Assert.Single(JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("users").EnumerateArray());
        Assert.Equal(amira, user.GetProperty("id").GetGuid());
        Assert.Equal(amira.ToString(), user.GetProperty("displayName").GetString());
    }

    private static Uri Url(Guid taskId, Guid applicationId, string? role = null) =>
        new(PlatformOrigin, $"/api/tasks/{taskId}/assignable?applicationId={applicationId}"
            + (role is null ? "" : $"&role={Uri.EscapeDataString(role)}"));

    private async Task<WebApplicationFactory<Program>> CreateDirectoryHostAsync()
    {
        await fixture.Realm.EnsureDirectoryClientAsync();
        return fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        });
    }

    private async Task<ApplicationInfo> HrAsync() =>
        (await fixture.Factory.Services.GetRequiredService<IApplications>().FindBySlugAsync("hr"))!;

    private async Task GrantHolderAsync(Guid applicationId, string role, Guid userId)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.DefineRoleAsync(applicationId, role);
        await access.GrantMembershipAsync(applicationId, userId, false, false);
        await access.GrantRoleToUserAsync(applicationId, role, userId);
    }

    private async Task<HttpClient> LoginAsync(WebApplicationFactory<Program> host, string username, string password)
    {
        var browser = fixture.CreateBrowser(host);
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(PlatformOrigin, "/bff/login"), username, password);
        Assert.True(login.LoggedIn, $"Login as {username} did not complete.");
        return browser;
    }

    private static Task WorkflowsAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("workflows"), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
                return await cmd.ExecuteNonQueryAsync();
            });

    private sealed class FailingDirectory : IDirectory
    {
        public Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<string?> FindManagerDistinguishedNameAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<DirectoryUser?> FindUserByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");

        public Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Directory unavailable");
    }
}
