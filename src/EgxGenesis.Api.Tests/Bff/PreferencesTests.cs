using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

[Collection("Postgres")]
public sealed class PreferencesTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Language_survives_new_session()
    {
        using var first = fixture.CreateBrowser();
        await LoginAsync(first, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await ClearPreferenceAsync(await SubOfAsync(KeycloakRealm.Username));

        // Nothing saved yet: no language, so the browser's own language decides.
        using var initial = await first.GetAsync(new Uri(PlatformOrigin, "/bff/preferences"));
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Null(await LanguageOfAsync(initial));

        using var saved = await SendAsync(first, HttpMethod.Put,
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "ar" });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

        using var second = fixture.CreateBrowser();
        await LoginAsync(second, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var reloaded = await second.GetAsync(new Uri(PlatformOrigin, "/bff/preferences"));
        Assert.Equal(HttpStatusCode.OK, reloaded.StatusCode);
        Assert.Equal("ar", await LanguageOfAsync(reloaded));
    }

    [Fact]
    public async Task Invalid_language_is_rejected()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var seeded = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "en" });
        Assert.Equal(HttpStatusCode.NoContent, seeded.StatusCode);

        using var rejected = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "fr" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("invalid_language", await ErrorOfAsync(rejected));

        using var unchanged = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/preferences"));
        Assert.Equal("en", await LanguageOfAsync(unchanged));
    }

    [Fact]
    public async Task Anonymous_and_csrf_less_writes_are_rejected()
    {
        using var anonymous = fixture.CreateBrowser();
        using var get = await anonymous.GetAsync(new Uri(PlatformOrigin, "/bff/preferences"));
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);

        using var put = await anonymous.PutAsJsonAsync(
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "ar" });
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var noToken = await browser.PutAsJsonAsync(
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "ar" });
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal("csrf_required", await ErrorOfAsync(noToken));
    }

    [Fact]
    public async Task User_cannot_read_or_overwrite_another_users_row()
    {
        using var first = fixture.CreateBrowser();
        await LoginAsync(first, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var saved = await SendAsync(first, HttpMethod.Put,
            new Uri(PlatformOrigin, "/bff/preferences"), new { language = "ar" });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

        var amiraId = await SubOfAsync(KeycloakRealm.Username);
        var otherId = Guid.NewGuid();
        await using var source = NpgsqlDataSource.Create(ModuleSchemaFixture.ConnectionStringFor("access"));
        var store = new PostgresUserPreferencesStore(source);
        await store.SetLanguageAsync(otherId, "en");

        await using var conn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor("access"));
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true)", conn, tx))
        {
            set.Parameters.AddWithValue(otherId.ToString());
            await set.ExecuteNonQueryAsync();
        }
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM access.user_preferences WHERE user_id = $1", conn, tx))
        {
            read.Parameters.AddWithValue(amiraId);
            Assert.Equal(0L, await read.ExecuteScalarAsync());
        }
        await using (var overwrite = new NpgsqlCommand(
            "UPDATE access.user_preferences SET language = 'en' WHERE user_id = $1", conn, tx))
        {
            overwrite.Parameters.AddWithValue(amiraId);
            Assert.Equal(0, await overwrite.ExecuteNonQueryAsync());
        }
        await tx.RollbackAsync();

        Assert.Equal("ar", await store.GetLanguageAsync(amiraId));
    }

    private static async Task LoginAsync(HttpClient browser, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(PlatformOrigin, "/bff/login"), username, password);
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

    private static async Task<string?> LanguageOfAsync(HttpResponseMessage response)
    {
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("language").GetString();
    }

    private static async Task<string?> ErrorOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString();

    private static async Task ClearPreferenceAsync(Guid userId)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM access.user_preferences WHERE user_id = $1", conn);
        cmd.Parameters.AddWithValue(userId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> SubOfAsync(string username)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue(username);
        return Guid.Parse((string)(await cmd.ExecuteScalarAsync())!);
    }
}
