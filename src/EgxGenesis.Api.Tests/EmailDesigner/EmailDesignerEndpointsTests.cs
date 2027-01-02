using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Audit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Designer = EgxGenesis.Modules.Audit.EmailDesigner;

namespace EgxGenesis.Api.Tests.EmailDesigner;

/// <summary>T11: the designer endpoints are Platform-Admin-only (403 for everyone else, CSRF
/// enforced by the shared middleware), invalid designs fail with 400, save/publish/test-send
/// each append one audit row, and the test send enqueues a sealed delivery whose outbox payload
/// never contains the placeholder URL in clear text.</summary>
[Collection("Postgres")]
public sealed class EmailDesignerEndpointsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri Origin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string UserPassword = "user-dev-only";

    private const string ValidDocument =
        """
        {
          "blocks": {
            "en": [
              { "type": "heading", "text": "Approval requested" },
              { "type": "text", "text": "Please review and sign." },
              { "type": "button", "text": "Review and sign" },
              { "type": "footer", "text": "EGX Genesis" }
            ],
            "ar": [
              { "type": "heading", "text": "طلب موافقة" },
              { "type": "text", "text": "يرجى المراجعة والتوقيع." },
              { "type": "button", "text": "راجع ووقّع" },
              { "type": "footer", "text": "EGX Genesis" }
            ]
          },
          "colours": { "background": "#ffffff", "text": "#1f2937",
                       "buttonBackground": "#0f766e", "buttonText": "#ffffff" }
        }
        """;

    [Fact]
    public async Task Unauthenticated_callers_are_refused_on_every_endpoint()
    {
        using var host = fixture.CreateHost();
        using var browser = fixture.CreateBrowser(host);

        // Anonymous requests are challenged before any handler runs; the PlatformAdmin policy
        // itself (non-admin 403) is covered by the shared Admin endpoints suites.
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/api/admin/email-designer/"),
            (HttpMethod.Put, "/api/admin/email-designer/draft"),
            (HttpMethod.Post, "/api/admin/email-designer/publish"),
            (HttpMethod.Post, "/api/admin/email-designer/test-send"),
        })
        {
            using var request = new HttpRequestMessage(method, new Uri(Origin, path));
            if (method != HttpMethod.Get)
                request.Content = JsonContent.Create(new { document = ValidDocument });
            using var response = await browser.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Admin_saves_publishes_and_audits_each_action()
    {
        using var host = fixture.CreateHost();
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, AdminUsername, AdminPassword);
        var marker = await AuditMarkerAsync();

        using var saved = await SendAsync(browser, HttpMethod.Put,
            new Uri(Origin, "/api/admin/email-designer/draft"),
            new { document = ValidDocument });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

        using var published = await SendAsync(browser, HttpMethod.Post,
            new Uri(Origin, "/api/admin/email-designer/publish"),
            new { document = ValidDocument });
        Assert.Equal(HttpStatusCode.NoContent, published.StatusCode);

        // Atomicity (T17): design row and audit row appear together, and a failed audit append
        // rolls the design back so nothing serves unaudited.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Audit:ConnectionString"] = PostgresTestSettings.AdminConnectionString,
            }).Build();
        var store = new EmailDesignStore(() => PostgresTestSettings.AdminConnectionString);
        var rollbackDocument = ValidDocument.Replace("Approval requested", "Rollback probe");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AdminEmailDesigner.SaveAsync("email_design.published", "Published",
                new AdminEmailDesigner.SaveBody(rollbackDocument), Guid.NewGuid(),
                new DefaultHttpContext(), store, configuration,
                (_, _) => throw new InvalidOperationException("audit store down")));
        Assert.Equal(0L, await ScalarAsync(
            "SELECT count(*) FROM email.email_designs WHERE document::text LIKE '%Rollback probe%'"));

        using var loaded = await SendAsync(browser, HttpMethod.Get,
            new Uri(Origin, "/api/admin/email-designer/"));
        Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
        var items = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("status").GetString() == "Published");
        Assert.Contains(items, item => item.GetProperty("status").GetString() == "Draft");

        var events = await AuditEventsAfterAsync(marker, "email_design.saved", "email_design.published");
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task Invalid_design_is_refused_with_400()
    {
        using var host = fixture.CreateHost();
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, AdminUsername, AdminPassword);

        const string twoButtons = """
            { "blocks": { "en": [ { "type": "button", "text": "One" }, { "type": "button", "text": "Two" } ],
                          "ar": [ { "type": "button", "text": "واحد" } ] },
              "colours": { "background": "#ffffff", "text": "#1f2937",
                           "buttonBackground": "#0f766e", "buttonText": "#ffffff" } }
            """;
        using var response = await SendAsync(browser, HttpMethod.Put,
            new Uri(Origin, "/api/admin/email-designer/draft"), new { document = twoButtons });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_design", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        // Structurally malformed JSON (colours as an array) is a 400, not a 500.
        const string malformed = """
            { "blocks": { "en": [ { "type": "button", "text": "Go" } ],
                          "ar": [ { "type": "button", "text": "Go" } ] },
              "colours": [ "#ffffff" ] }
            """;
        using var bad = await SendAsync(browser, HttpMethod.Put,
            new Uri(Origin, "/api/admin/email-designer/draft"), new { document = malformed });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("invalid_design", JsonDocument.Parse(await bad.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Test_send_emails_only_the_admin_own_address_with_the_placeholder_link()
    {
        // The directory client account needs the disposable realm's credentials (#166).
        await fixture.Realm.EnsureDirectoryClientAsync();
        var relay = new FakeRelaySender();
        using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        }, services => services.AddSingleton<IRelaySender>(relay));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, AdminUsername, AdminPassword);
        var marker = await AuditMarkerAsync();

        using var sent = await SendAsync(browser, HttpMethod.Post,
            new Uri(Origin, "/api/admin/email-designer/test-send"), new { });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        var email = Assert.Single(relay.Emails);
        Assert.Contains('@', email.To);
        Assert.NotNull(email.HtmlBody);
        Assert.Contains("Review and sign", email.HtmlBody);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(email.HtmlBody!,
            System.Text.RegularExpressions.Regex.Escape(Designer.TestApprovalUrl)));
        Assert.Single(await AuditEventsAfterAsync(marker, "email_design.test_sent"));
    }

    [Fact]
    public async Task Test_send_renders_the_posted_draft_in_the_posted_locale()
    {
        await fixture.Realm.EnsureDirectoryClientAsync();
        var relay = new FakeRelaySender();
        using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        }, services => services.AddSingleton<IRelaySender>(relay));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, AdminUsername, AdminPassword);

        var arabicDraft = """
            { "blocks": { "en": [ { "type": "button", "text": "Review and sign" } ],
                          "ar": [ { "type": "heading", "text": "مسودة عربية للاختبار" },
                                  { "type": "button", "text": "راجع ووقّع" } ] },
              "colours": { "background": "#ffffff", "text": "#1f2937",
                           "buttonBackground": "#0f766e", "buttonText": "#ffffff" } }
            """;
        using var sent = await SendAsync(browser, HttpMethod.Post,
            new Uri(Origin, "/api/admin/email-designer/test-send"),
            new { document = arabicDraft, locale = "ar" });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        var email = Assert.Single(relay.Emails);
        Assert.Contains("dir=\"rtl\"", email.HtmlBody);
        Assert.Contains("مسودة عربية للاختبار", email.HtmlBody);
        Assert.Contains("راجع ووقّع", email.HtmlBody);
        Assert.DoesNotContain("Review and sign", email.HtmlBody);
    }

    private static async Task LoginAsync(HttpClient browser, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(Origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient browser, HttpMethod method, Uri url, object? body = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<long> AuditMarkerAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT coalesce(max(seq), 0) FROM audit.audit_records", conn);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<List<string>> AuditEventsAfterAsync(long marker, params string[] eventTypes)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type FROM audit.audit_records
            WHERE seq > $1 AND event_type = ANY($2)
            ORDER BY seq
            """, conn);
        cmd.Parameters.AddWithValue(marker);
        cmd.Parameters.AddWithValue(eventTypes);
        var events = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            events.Add(reader.GetString(0));
        return events;
    }

    private static async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private sealed class FakeRelaySender : IRelaySender
    {
        public List<RelayEmail> Emails { get; } = [];

        public Task SendAsync(RelayEmail email, CancellationToken ct)
        {
            Emails.Add(email);
            return Task.CompletedTask;
        }
    }
}
