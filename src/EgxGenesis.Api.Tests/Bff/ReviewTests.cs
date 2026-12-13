using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #216 (ADR-0006, ADR-0026): a Reviewer reads every Definition's Draft beside the
/// active Release, returns one with a note, and Publish names the Definition it rejected; a
/// Creator submits a Draft for review and sees the note until the next save. Authorization is
/// per-Membership and enforced server-side; review rows are RLS-isolated shared tables.
/// In the Postgres collection because drafts, memberships and review rows are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class ReviewTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string FormV1 = """{"display":"form","components":[]}""";
    private const string FormV2 = """{"display":"form","components":[{"type":"textfield","key":"status"}]}""";

    [Fact]
    public async Task Return_note_visible()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var adminId = await SubOfAsync(AdminUsername);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await SeedDraftAsync(applicationId, FormV1);

        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantMembershipAsync(admin, slug, await SubOfAsync(KeycloakRealm.Username), creator: true, reviewer: false);

        using (var returned = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "review/return"),
                   new { kind = "Form", key = "case", note = "Use a select for status." }))
            Assert.Equal(HttpStatusCode.NoContent, returned.StatusCode);

        var review = await ReviewAsync(creator, slug);
        Assert.Equal("creator", review.GetProperty("role").GetString());
        var note = Assert.Single(review.GetProperty("returns").EnumerateArray());
        Assert.Equal("Form", note.GetProperty("kind").GetString());
        Assert.Equal("case", note.GetProperty("key").GetString());
        Assert.Equal("Use a select for status.", note.GetProperty("note").GetString());
        Assert.Equal(adminId, note.GetProperty("returnedBy").GetGuid());

        // The Draft is beside the active side: no Release exists yet, so active is null.
        var definition = Assert.Single(review.GetProperty("definitions").EnumerateArray());
        Assert.Equal("Form", definition.GetProperty("kind").GetString());
        Assert.Equal("case", definition.GetProperty("key").GetString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(FormV1), JsonNode.Parse(definition.GetProperty("draft").GetString()!)));
        Assert.Equal(JsonValueKind.Null, definition.GetProperty("active").ValueKind);

        // Another Application's review screen never carries this note (RLS).
        var otherSlug = await CreateApplicationAsync(admin);
        var other = await ReviewAsync(admin, otherSlug);
        Assert.Empty(other.GetProperty("returns").EnumerateArray());

        // Saving the Draft answers the note: it disappears from the Creator's screen.
        using (var saved = await SendAsync(creator, HttpMethod.Put,
                   DesignUrl(slug, "definitions/Form/case"), new { content = FormV2, expectedRevision = 1 }))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Empty((await ReviewAsync(creator, slug)).GetProperty("returns").EnumerateArray());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.review_notes WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Creator_cannot_publish()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await SeedDraftAsync(applicationId, FormV1);

        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorId = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorId, creator: true, reviewer: false);

        Assert.Equal("creator", (await ReviewAsync(creator, slug)).GetProperty("role").GetString());

        using (var denied = await SendAsync(creator, HttpMethod.Post, DesignUrl(slug, "publish")))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var deniedReturn = await SendAsync(creator, HttpMethod.Post, DesignUrl(slug, "review/return"),
                   new { kind = "Form", key = "case", note = "No." }))
            Assert.Equal(HttpStatusCode.Forbidden, deniedReturn.StatusCode);

        // Nothing was released and no note was written (the backend, not the hidden button, refuses).
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.review_notes WHERE application_id = $1", applicationId));

        // A non-member is refused the same way, and a blank note is a 400 for a Reviewer.
        var otherSlug = await CreateApplicationAsync(admin);
        using (var nonMember = await SendAsync(creator, HttpMethod.Post, DesignUrl(otherSlug, "review/return"),
                   new { kind = "Form", key = "case", note = "No." }))
            Assert.Equal(HttpStatusCode.Forbidden, nonMember.StatusCode);
        using (var blank = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "review/return"),
                   new { kind = "Form", key = "case", note = "  " }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
            Assert.Equal("empty_note", JsonDocument.Parse(await blank.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }
        using (var unknown = await SendAsync(admin, HttpMethod.Get, DesignUrl("no-such-application", "review")))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("unknown_application", JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.GetAsync(DesignUrl(slug, "review"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact]
    public async Task Submit_lists_for_reviewer()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await SeedDraftAsync(applicationId, FormV1);

        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorId = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorId, creator: true, reviewer: false);

        using (var submitted = await SendAsync(creator, HttpMethod.Post, DesignUrl(slug, "review/submit"), new { }))
            Assert.Equal(HttpStatusCode.NoContent, submitted.StatusCode);

        // The Reviewer sees the Draft waiting, with the Creator who submitted it.
        var waiting = await ReviewAsync(admin, slug);
        Assert.Equal("reviewer", waiting.GetProperty("role").GetString());
        Assert.Equal(creatorId, waiting.GetProperty("submittedBy").GetGuid());
        Assert.Equal(JsonValueKind.String, waiting.GetProperty("submittedAt").ValueKind);
        Assert.Contains(waiting.GetProperty("definitions").EnumerateArray(),
            definition => definition.GetProperty("kind").GetString() == "Form"
                          && definition.GetProperty("key").GetString() == "case");

        // Return takes it out of review; a later Submit puts it back, and Publish clears it.
        using (var returned = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "review/return"),
                   new { kind = "Form", key = "case", note = "Needs a field." }))
            Assert.Equal(HttpStatusCode.NoContent, returned.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await ReviewAsync(admin, slug))
            .GetProperty("submittedAt").ValueKind);

        using (var resubmitted = await SendAsync(creator, HttpMethod.Post, DesignUrl(slug, "review/submit"), new { }))
            Assert.Equal(HttpStatusCode.NoContent, resubmitted.StatusCode);
        using (var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish")))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        var afterPublish = await ReviewAsync(admin, slug);
        Assert.Equal(JsonValueKind.Null, afterPublish.GetProperty("submittedAt").ValueKind);
    }

    [Fact]
    public async Task Business_user_cannot_submit()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var member = fixture.CreateBrowser();
        await LoginAsync(member, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantMembershipAsync(admin, slug, await SubOfAsync(KeycloakRealm.Username),
            creator: false, reviewer: false);

        using (var submit = await SendAsync(member, HttpMethod.Post, DesignUrl(slug, "review/submit"), new { }))
            Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
        using (var review = await SendAsync(member, HttpMethod.Get, DesignUrl(slug, "review")))
            Assert.Equal(HttpStatusCode.Forbidden, review.StatusCode);
        using (var returned = await SendAsync(member, HttpMethod.Post, DesignUrl(slug, "review/return"),
                   new { kind = "Form", key = "case", note = "No." }))
            Assert.Equal(HttpStatusCode.Forbidden, returned.StatusCode);

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.review_submissions WHERE application_id = $1", applicationId));
    }

    private Task SeedDraftAsync(Guid applicationId, string content) =>
        fixture.Factory.Services.GetRequiredService<IApplications>()
            .SaveDraftAsync(applicationId, Guid.NewGuid(), DefinitionKind.Form, "case", content, 0);

    private static async Task<JsonElement> ReviewAsync(HttpClient browser, string slug)
    {
        using var response = await SendAsync(browser, HttpMethod.Get, DesignUrl(slug, "review"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static Uri DesignUrl(string slug, string operation) =>
        new(PlatformOrigin, $"/api/design/applications/{slug}/{operation}");

    private static string NewSlug() => "r" + Guid.NewGuid().ToString("N")[..12];

    private async Task<string> CreateApplicationAsync(HttpClient admin)
    {
        var slug = NewSlug();
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Review Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return slug;
    }

    private static async Task GrantMembershipAsync(HttpClient admin, string slug, Guid userId,
        bool creator, bool reviewer)
    {
        using var granted = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"),
            new { creator, reviewer });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    // Cookie-authenticated writes carry the antiforgery pair, like every SPA call.
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, Uri url,
        object? body = null)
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

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """, username));

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args)
            command.Parameters.AddWithValue(arg);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
