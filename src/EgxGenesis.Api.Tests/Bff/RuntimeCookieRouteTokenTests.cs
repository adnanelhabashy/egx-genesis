using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #483: the browser Runtime routes under /api/runtime are cookie-only. A Personal API
/// Token alone is refused, and a bearer token never replaces the cookie principal on those
/// routes.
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

    [Theory]
    [InlineData("records:write")]
    [InlineData("records:read", "records:write")]
    public Task Cookie_person_stays_the_caller_when_a_token_is_added(params string[] scopes) =>
        WithCookieAndTokenAsync(scopes, async session =>
        {
            using var response = await session.SendAsync(new Route(HttpMethod.Get, "/api/runtime/context"),
                withToken: true);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {body}");
            Assert.Equal(session.CookieUserId, JsonDocument.Parse(body).RootElement.GetProperty("userId").GetGuid());
        });

    [Theory]
    [InlineData("records:write")]
    [InlineData("records:read", "records:write")]
    public Task Reads_only_the_token_person_may_do_stay_refused(params string[] scopes) =>
        WithCookieAndTokenAsync(scopes, async session =>
        {
            await AssertSameAnswerAsync(session, new Route(HttpMethod.Get, "/api/runtime/pages/home"),
                HttpStatusCode.NotFound, "page_not_found");
            await AssertSameAnswerAsync(session, new Route(HttpMethod.Get, "/api/runtime/reports/amounts"),
                HttpStatusCode.NotFound, "report_not_found");
        });

    [Theory]
    [InlineData("records:write")]
    [InlineData("records:read", "records:write")]
    public Task Cookie_writes_answer_the_same_with_and_without_a_token(params string[] scopes) =>
        WithCookieAndTokenAsync(scopes, async session =>
        {
            // Both people may start; the reserved row shows whose start it was.
            await AssertSameAnswerAsync(session, new Route(HttpMethod.Post,
                    "/api/runtime/entry-points/start-disclosure/start",
                    new { startId = Guid.NewGuid(), data = new { amount = 1 } }),
                HttpStatusCode.Accepted, null);
            Assert.Equal([session.CookieUserId.ToString()], await AdminScalarAsync<string[]>(
                "SELECT array_agg(DISTINCT requester_id::text) FROM workflows.workflow_starts WHERE application_id = $1",
                session.ApplicationId));

            // The token person started this run, so only they could withdraw it.
            var recordId = Guid.NewGuid();
            var instanceId = Guid.NewGuid().ToString("N");
            await AdminExecuteAsync(
                """
                INSERT INTO workflows.workflow_instances
                    (application_id, instance_id, definition_key, release_no, started_by, state, record_id, current_step)
                VALUES ($1, $2, 'flow', 1, $3, 'Running', $4, 'review')
                """, session.ApplicationId, instanceId, session.TokenUserId.ToString(), recordId);
            await AssertSameAnswerAsync(session, new Route(HttpMethod.Post,
                    $"/api/runtime/records/disclosures/{recordId}/withdraw", new { reason = "not mine" }),
                HttpStatusCode.NotFound, "record_not_found");
            Assert.Equal("Running", await AdminScalarAsync<string>(
                "SELECT state FROM workflows.workflow_instances WHERE instance_id = $1", instanceId));

            // The token person would pass the role check and get 400 report_parameter_invalid.
            await AssertSameAnswerAsync(session, new Route(HttpMethod.Post, "/api/runtime/reports/amounts/run",
                    new { format = "viewer" }),
                HttpStatusCode.NotFound, "report_not_found");
        });

    private static async Task AssertSameAnswerAsync(Session session, Route route, HttpStatusCode status, string? code)
    {
        foreach (var withToken in new[] { false, true })
        {
            using var response = await session.SendAsync(route, withToken);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status && ErrorCode(body) == code,
                $"{route.Method} {route.Path} {(withToken ? "cookie+token" : "cookie alone")}: "
                + $"expected {(int)status} {code}, got {(int)response.StatusCode} {body}");
        }
    }

    private sealed record Session(HttpClient Browser, Uri Origin, string Csrf, string Token,
        Guid ApplicationId, Guid CookieUserId, Guid TokenUserId)
    {
        public async Task<HttpResponseMessage> SendAsync(Route route, bool withToken)
        {
            using var request = new HttpRequestMessage(route.Method, new Uri(Origin, route.Path));
            if (route.Body is not null) request.Content = JsonContent.Create(route.Body);
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", Csrf);
            if (withToken) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            return await Browser.SendAsync(request);
        }
    }

    // Person A (cookie) may only start the Workflow; person B (token) may also read the page and the report.
    private async Task WithCookieAndTokenAsync(string[] scopes, Func<Session, Task> test)
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        var cookieUserId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        var tokenUserId = Guid.NewGuid();
        var slug = "cr" + Guid.NewGuid().ToString("N")[..10];
        var app = await applications.CreateAsync(slug, "Cookie Route Token Test")
            ?? throw new InvalidOperationException("Could not create the Cookie Route test Application.");
        foreach (var (kind, key, content) in new[]
                 {
                     (DefinitionKind.DataModel, "disclosures", """{"fields":[{"name":"amount","type":"number"}]}"""),
                     (DefinitionKind.Form, "disclosure-step",
                         """{"title":"Step","name":"Step","entity":"disclosures","components":[{"type":"number","key":"amount","label":"Amount"}]}"""),
                     (DefinitionKind.EntryPoint, "start-disclosure",
                         """{"formKey":"disclosure-step","workflowKey":"disclosure-review","recordEntity":"disclosures"}"""),
                     (DefinitionKind.RolePermissions, "starter",
                         """{"permissions":[{"action":"start","entity":"Workflow","field":"disclosure-review"},{"action":"create","entity":"disclosures"},{"action":"write","entity":"disclosures","field":"amount"}]}"""),
                     (DefinitionKind.RolePermissions, "viewer",
                         """{"permissions":[{"action":"read","entity":"disclosures","field":"amount"}]}"""),
                     (DefinitionKind.Page, "home",
                         """{"root":{"component":"page","props":{"title":"Home"}},"components":{},"roles":["viewer"]}"""),
                     (DefinitionKind.ReportingView, "amounts_view",
                         """{"entity":"disclosures","role":"viewer","fields":["amount"]}"""),
                     (DefinitionKind.Report, "amounts",
                         """{"title":"Amounts","view":"amounts_view","parameters":[{"name":"from","type":"date","required":true}],"layout":"<Report />"}"""),
                 })
            await applications.SaveDraftAsync(app.Id, adminId, kind, key, content, 0);
        var releaseNo = await applications.PublishAsync(app.Id, adminId, "cookie-route-test",
            await applications.GetChangedDraftsAsync(app.Id), []);
        // The worker creates the SQL view; the role check reads only this row.
        await AdminExecuteAsync(
            """
            INSERT INTO records.reporting_views
                (application_id, release_no, definition_key, entity, role_name, view_name, columns)
            VALUES ($1, $2, 'amounts_view', 'disclosures', 'viewer', 'not_created', '{amount}')
            """, app.Id, releaseNo!.Value);
        foreach (var userId in new[] { cookieUserId, tokenUserId })
        {
            await access.GrantMembershipAsync(app.Id, userId, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(app.Id, "starter", userId);
        }
        await access.GrantRoleToUserAsync(app.Id, "viewer", tokenUserId);

        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        try
        {
            using var browser = fixture.CreateBrowser();
            var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
                KeycloakRealm.Username, KeycloakRealm.UserPassword);
            Assert.True(login.LoggedIn, "login as the cookie user failed");
            await test(new Session(browser, origin, await BffLoginFixture.CsrfTokenAsync(browser, origin),
                await CreateTokenAsync(app.Id, tokenUserId, scopes), app.Id, cookieUserId, tokenUserId));
        }
        finally
        {
            await fixture.Realm.RemoveRedirectUrisAsync(new Uri(origin, "/signin-oidc").ToString());
        }
    }

    private static string? ErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        foreach (var name in new[] { "code", "error" })
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        return null;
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
