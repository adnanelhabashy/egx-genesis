using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #483: the browser Runtime routes under /api/runtime are cookie-only. A Personal API
/// Token alone is refused; a valid cookie plus a read-only token cannot write through them as
/// the token's person in a way the cookie alone could not.
/// </summary>
[Collection("Postgres")]
public sealed class RuntimeCookieRouteTokenTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private sealed record Route(HttpMethod Method, string Path, object? Body = null);

    [Fact]
    public async Task Bearer_token_alone_is_refused_on_every_cookie_runtime_route()
    {
        var hrId = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var tokenOwner = Guid.NewGuid();
        var token = await CreateTokenAsync(hrId, tokenOwner, "records:read");
        var recordId = Guid.NewGuid();

        var routes = new[]
        {
            new Route(HttpMethod.Get, "/api/runtime/entry-points"),
            new Route(HttpMethod.Post, "/api/runtime/entry-points/demo/start",
                new { startId = Guid.NewGuid() }),
            new Route(HttpMethod.Post, $"/api/runtime/records/Disclosure/{recordId}/withdraw",
                new { reason = "probe" }),
            new Route(HttpMethod.Get, "/api/runtime/reports/demo"),
            new Route(HttpMethod.Post, "/api/runtime/reports/demo/run", new { format = "viewer" }),
            new Route(HttpMethod.Get, "/api/runtime/forms/demo"),
            new Route(HttpMethod.Get, "/api/runtime/pages/demo"),
            new Route(HttpMethod.Get, "/api/runtime/pages"),
            new Route(HttpMethod.Get, "/api/runtime/pages/demo/components/kpi/data"),
            new Route(HttpMethod.Get, "/api/runtime/navigation"),
            new Route(HttpMethod.Get, "/api/runtime/context"),
            new Route(HttpMethod.Get, "/api/runtime/outage-notices"),
        };

        using var client = fixture.Factory.CreateClient();
        foreach (var route in routes)
        {
            using var request = new HttpRequestMessage(route.Method, new Uri(BffLoginFixture.HrOrigin, route.Path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (route.Body is not null) request.Content = JsonContent.Create(route.Body);
            using var response = await client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                $"{route.Method} {route.Path} accepted a bearer token without a cookie: "
                + $"{(int)response.StatusCode} {raw}");
            Assert.Equal("unauthorized", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Cookie_plus_read_only_token_cannot_write_through_cookie_runtime_routes_as_the_token_person()
    {
        var hrId = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var tokenOwner = Guid.NewGuid();
        var token = await CreateTokenAsync(hrId, tokenOwner, "records:read");
        var recordId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString("N");
        await AdminExecuteAsync(
            """
            INSERT INTO workflows.workflow_instances
                (application_id, instance_id, definition_key, release_no, started_by, state, record_id, current_step)
            VALUES ($1, $2, 'flow', 1, $3, 'Running', $4, 'review')
            """, hrId, instanceId, tokenOwner.ToString(), recordId);

        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn, "login as the cookie user failed");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser, BffLoginFixture.HrOrigin);

        var writes = new[]
        {
            new Route(HttpMethod.Post, "/api/runtime/entry-points/demo/start", new { startId = Guid.NewGuid() }),
            new Route(HttpMethod.Post, $"/api/runtime/records/Disclosure/{recordId}/withdraw",
                new { reason = "must not act as the token owner" }),
            new Route(HttpMethod.Post, "/api/runtime/reports/demo/run", new { format = "viewer" }),
        };

        foreach (var write in writes)
        {
            var beforeStarts = await AdminScalarAsync<long>(
                """
                SELECT count(*) FROM workflows.workflow_starts
                WHERE application_id = $1 AND requester_id = $2
                """, hrId, tokenOwner);
            using var request = new HttpRequestMessage(write.Method, new Uri(BffLoginFixture.HrOrigin, write.Path))
            {
                Content = JsonContent.Create(write.Body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
            using var response = await browser.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.False(response.IsSuccessStatusCode,
                $"{write.Method} {write.Path} wrote as the read-only token owner: {(int)response.StatusCode} {raw}");

            var afterStarts = await AdminScalarAsync<long>(
                """
                SELECT count(*) FROM workflows.workflow_starts
                WHERE application_id = $1 AND requester_id = $2
                """, hrId, tokenOwner);
            Assert.Equal(beforeStarts, afterStarts);
        }

        Assert.Equal("Running", await AdminScalarAsync<string>(
            "SELECT state FROM workflows.workflow_instances WHERE instance_id = $1", instanceId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'workflow.instance.withdrawn' AND details->>'recordId' = $1
            """, recordId.ToString()));
    }

    private async Task<string> CreateTokenAsync(Guid applicationId, Guid userId, params string[] scopes)
    {
        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();
        var created = await tokens.CreateAsync(applicationId, userId, "cookie-route-probe", scopes,
            TimeSpan.FromDays(1), "roles-hash");
        await fixture.Factory.Services.GetRequiredService<IUserStatusCache>()
            .SetAsync(userId, enabled: true, "roles-hash", DateTimeOffset.UtcNow);
        return created.Token;
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
