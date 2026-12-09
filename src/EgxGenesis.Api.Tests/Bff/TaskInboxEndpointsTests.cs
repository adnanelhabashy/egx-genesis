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
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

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
        await ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("workflows"), application.Id, null,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.human_tasks (id, application_id, assignee_id, name, workflow_instance_id)
                    VALUES ($1, $2, $3, 'Review disclosure', 'elsa-instance-must-not-leak')
                    """, conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(application.Id);
                cmd.Parameters.AddWithValue(actor);
                await cmd.ExecuteNonQueryAsync();
                return 0;
            });

        using var listed = await browser.GetAsync(new Uri(PlatformOrigin, "/api/tasks"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var json = await listed.Content.ReadAsStringAsync();
        var task = Assert.Single(JsonDocument.Parse(json).RootElement.EnumerateArray());
        Assert.Equal(id, task.GetProperty("id").GetGuid());
        Assert.Equal(1, task.GetProperty("revision").GetInt32());
        Assert.DoesNotContain("elsa-instance-must-not-leak", json);
        Assert.DoesNotContain("bookmark", json, StringComparison.OrdinalIgnoreCase);

        using var completed = await SendAsync(browser, id, new
        {
            applicationId = application.Id,
            revision = 1,
            outcome = "Approve",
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
            outcome = "Approve",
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

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, Guid id, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/tasks/{id}/complete"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<Guid> ActorIdAsync() => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, KeycloakRealm.Username));

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
