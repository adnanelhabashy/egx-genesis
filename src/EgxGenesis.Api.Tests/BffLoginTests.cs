using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #57: a user logs in through Keycloak via the .NET BFF and lands on an Application's
/// {slug} subdomain, seeing their name, department and manager from the directory (ADR-0014,
/// ADR-0016, ADR-0020, ADR-0025). The tests drive the real OIDC flow against the real Keycloak.
/// In the Postgres collection because logins and logouts write to the shared audit trail
/// (issue #58), which the audit suite truncates between tests.
/// </summary>
[Collection("Postgres")]
public sealed class BffLoginTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri HrLogin = new(BffLoginFixture.HrOrigin, "/bff/login");

    [Fact]
    public async Task Login_shows_directory_facts_with_only_a_host_only_session_cookie()
    {
        using var browser = fixture.CreateBrowser();
        // The credential leg: Keycloak serves its login form and we submit it, as a browser would.
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(attempt.LoggedIn, "The login flow did not reach the BFF callback.");
        Assert.True(attempt.UsedCredentials, "Keycloak served no credential form.");

        // The callback response establishes the session and redirects to the return URL.
        using var callback = attempt.Callback!;
        Assert.True(callback.StatusCode is HttpStatusCode.Redirect,
            $"Callback did not redirect to the return URL: {(int)callback.StatusCode}");

        // The session cookie the callback sets: host-only, HTTP-only, Secure, __Host- prefixed
        // (RFC 10017; ADR-0020 forbids a cookie on the parent domain), and small — it is an
        // opaque key, because the tokens live in the server-side session store, not the browser.
        var setCookie = Assert.Single(
            callback.Headers.GetValues("Set-Cookie"),
            cookie => cookie.StartsWith("__Host-", StringComparison.Ordinal));
        Assert.StartsWith("__Host-egxg.session=", setCookie, StringComparison.Ordinal);
        AssertSessionCookieAttributes(setCookie);
        var cookieValue = setCookie["__Host-egxg.session=".Length..].Split(';')[0];
        Assert.True(cookieValue.Length < 1024, $"Session cookie carries data ({cookieValue.Length} chars); a ticket with tokens would be kilobytes.");

        var landingUrl = new Uri(HrLogin, callback.Headers.Location!);
        Assert.Equal(BffLoginFixture.HrOrigin, landingUrl);
        using var landing = await browser.GetAsync(landingUrl);
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.True(landing.Headers.CacheControl?.NoStore);
        var html = await landing.Content.ReadAsStringAsync();
        Assert.Contains("Amira Hassan", html);
        Assert.Contains("Disclosure Operations", html);
        Assert.Contains("Ahmed Mahmoud", html);

        // The user is in, on their Application's subdomain, and sees the directory facts (ADR-0016).
        var user = await GetJsonAsync(browser, new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal("Amira Hassan", user.GetProperty("name").GetString());
        Assert.Equal("amira.hassan", user.GetProperty("username").GetString());
        Assert.Equal("Disclosure Operations", user.GetProperty("department").GetString());
        Assert.Equal("Ahmed Mahmoud", user.GetProperty("manager").GetString());
        Assert.Equal("hr", user.GetProperty("applicationSlug").GetString());
    }

    [Fact]
    public async Task Runtime_shell_client_routes_serve_runtime_html()
    {
        // #177 follow-up: the Runtime routes on location.pathname, so a direct read or refresh
        // of a client route must return the shell. The shell is public like runtime.html; its
        // APIs answer 401. Anything outside the shell's own routes keeps its normal answer.
        using var browser = fixture.Factory.CreateClient();

        using var shell = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/runtime.html"));
        Assert.True(shell.IsSuccessStatusCode,
            "runtime.html was not served; build the web bundle (npm run build --prefix web).");
        Assert.Equal("text/html", shell.Content.Headers.ContentType?.MediaType);
        var expected = await shell.Content.ReadAsStringAsync();

        foreach (var path in new[]
                 {
                     "/tasks", "/tasks/5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f",
                     // #358: the Partner Administrator's own screen stays on the Application host.
                     "/admin/partners/7d1e2f3a-4b5c-6d7e-8f90-a1b2c3d4e5f6",
                     "/delegations", "/pages/examiners",
                     "/records/Disclosure/9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c",
                 })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.True(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}.");
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }

        // #503: the switch screen, opened from the Application's page on the platform domain.
        using (var storageSwitch = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin,
                   "/admin/applications/7d1e2f3a-4b5c-6d7e-8f90-a1b2c3d4e5f6/entities/Disclosure/storage-switch")))
        {
            Assert.Equal(HttpStatusCode.OK, storageSwitch.StatusCode);
            Assert.Equal(expected, await storageSwitch.Content.ReadAsStringAsync());
        }

        // Not a catch-all: the API surface and paths the shell does not route keep their 404.
        foreach (var path in new[] { "/api/unknown", "/tasks/1/2", "/admin/something" })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Studio_shell_client_routes_serve_studio_html()
    {
        // #216 follow-up: the Studio routes on location.pathname, so a direct read or reload of
        // a client route must return its shell, exactly like the Runtime's (#177).
        using var browser = fixture.Factory.CreateClient();

        // #358: the Studio shell answers on the platform domain only; an Application host redirects.
        using var shell = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, "/studio.html"));
        Assert.True(shell.IsSuccessStatusCode,
            "studio.html was not served; build the web bundle (npm run build --prefix web).");
        Assert.Equal("text/html", shell.Content.Headers.ContentType?.MediaType);
        var expected = await shell.Content.ReadAsStringAsync();

        foreach (var path in new[]
                 {
                     "/studio", "/studio/", "/studio/hr", "/studio/hr/Form", "/studio/hr/Form/disclosure",
                     "/studio/hr/Workflow/disclosure", "/review", "/review.html",
                 })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, path));
            Assert.True(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}.");
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }

        // Not a catch-all: paths outside the shell's own routes keep their normal answer.
        foreach (var path in new[] { "/api/unknown", "/studioExtra", "/review/other" })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, path));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Platform_pages_redirect_from_application_host()
    {
        // #358 / ADR-0020: an Application's origin carries only that Application's Runtime, so
        // Studio, Review and the platform Admin pages move to the platform domain with 308.
        using var browser = fixture.Factory.CreateClient(new() { AllowAutoRedirect = false });

        foreach (var path in new[]
                 {
                     "/studio", "/studio/", "/studio.html", "/studio/hr", "/studio/hr/Form/disclosure",
                     "/studio/hr/form/x?a=1", "/review?application=hr", "/review.html",
                     "/admin", "/admin/offboard", "/admin/audit", "/admin/partners",
                     "/admin/applications/hr/releases",
                 })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.Equal(HttpStatusCode.PermanentRedirect, response.StatusCode);
            // Same scheme and port, same path and query, platform domain.
            Assert.Equal(new Uri(BffLoginFixture.PlatformOrigin, path), response.Headers.Location);
        }
    }

    [Fact]
    public async Task Application_pages_stay_on_application_host()
    {
        using var browser = fixture.Factory.CreateClient(new() { AllowAutoRedirect = false });

        foreach (var path in new[]
                 {
                     "/runtime.html", "/tasks", "/privacy", "/delegations", "/pages/examiners",
                     "/records/Disclosure/9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c",
                     "/admin/partners/7d1e2f3a-4b5c-6d7e-8f90-a1b2c3d4e5f6",
                 })
        {
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.Null(response.Headers.Location);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Platform_api_is_404_on_application_host()
    {
        // #358: no session on an Application host can reach the Studio or platform Admin APIs.
        using var hr = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(hr,
            new Uri(BffLoginFixture.HrOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn && login.UsedCredentials);

        string[] paths = ["/api/design/applications/hr/definitions", "/api/admin/applications"];
        foreach (var path in paths)
        {
            using var response = await hr.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("platform_only",
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        // On the platform domain both answer as before.
        using var platform = fixture.CreateBrowser();
        var admin = await KeycloakBrowser.TryLoginAsync(platform,
            new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        admin.Callback?.Dispose();
        Assert.True(admin.LoggedIn && admin.UsedCredentials);
        foreach (var path in paths)
        {
            using var response = await platform.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, path));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Admin_tasks_api_stays_on_both_hosts()
    {
        // #177: /api/admin/tasks also serves an Application's own reassign holders, so the
        // platform-only rule must leave it alone (negative test for over-blocking).
        using var hr = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(hr,
            new Uri(BffLoginFixture.HrOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn);
        using var onApplication = await hr.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/admin/tasks"));
        Assert.Equal(HttpStatusCode.BadRequest, onApplication.StatusCode);
        Assert.Equal("invalid_query",
            (await onApplication.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        using var platform = fixture.CreateBrowser();
        var admin = await KeycloakBrowser.TryLoginAsync(platform,
            new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        admin.Callback?.Dispose();
        Assert.True(admin.LoggedIn);
        using var onPlatform = await platform.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, "/api/admin/tasks"));
        Assert.Equal(HttpStatusCode.BadRequest, onPlatform.StatusCode);
    }

    [Fact]
    public async Task Partner_admin_api_stays_on_application_host()
    {
        // #242 (ADR-0041): a Partner Administrator works inside their External Application, so
        // their API reaches its own authorization, not the platform-only 404.
        using var hr = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(hr,
            new Uri(BffLoginFixture.HrOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn);

        using var response = await hr.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/partners/{Guid.NewGuid()}/users"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("not_partner_administrator",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Workflow_links_redirect_to_the_Elsa_Studio_host_in_development()
    {
        // #214: the Studio shell's Workflow link opens Elsa Studio, which runs on its own port in dev.
        using var browser = fixture.Factory.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/workflows/definitions/disclosure/edit?x=1"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(new Uri("https://hr.egx.test:5237/workflows/definitions/disclosure/edit?x=1"),
            response.Headers.Location);
    }

    internal static void AssertSessionCookieAttributes(string setCookie)
    {
        var attributes = setCookie[setCookie.IndexOf(';')..].ToLowerInvariant();
        Assert.Contains("path=/", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=lax", attributes);
        Assert.DoesNotContain("domain=", attributes); // host-only (ADR-0020)
    }

    [Fact]
    public async Task Second_application_subdomain_logs_in_without_credentials()
    {
        using var browser = fixture.CreateBrowser();

        // First subdomain: the full credential login.
        var first = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(first.LoggedIn && first.UsedCredentials);

        using var before = await browser.GetAsync(new Uri(BffLoginFixture.ProcurementOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);

        // Second subdomain, same browser: its own host-only session cookie, but Keycloak's SSO
        // session (top-level redirects, first-party cookie on Keycloak's host) returns a code
        // without ever serving a credential form (ADR-0020).
        var second = await KeycloakBrowser.TryLoginAsync(
            browser,
            new($"{BffLoginFixture.ProcurementOrigin}bff/login?returnUrl=%2Fbff%2Fuser"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(second.LoggedIn, "The second subdomain's login flow did not complete.");
        Assert.False(second.UsedCredentials, "Keycloak asked for credentials again; SSO is broken.");

        var user = await GetJsonAsync(browser, new Uri(BffLoginFixture.ProcurementOrigin, "/bff/user"));
        Assert.Equal("amira.hassan", user.GetProperty("username").GetString());
        Assert.Equal("procurement", user.GetProperty("applicationSlug").GetString());
    }

    [Fact]
    public async Task Logout_requires_a_csrf_token_and_a_matching_origin()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);

        var logout = new Uri(BffLoginFixture.HrOrigin, "/bff/logout");

        // No token: rejected, even though the session cookie is valid.
        using (var none = await browser.PostAsync(logout, null))
            Assert.True((int)none.StatusCode == 400, $"no token: {(int)none.StatusCode}");

        // Wrong token: rejected.
        using (var wrong = await SendLogoutAsync(browser, logout, "not-the-token"))
            Assert.True((int)wrong.StatusCode == 400, $"wrong token: {(int)wrong.StatusCode}");

        var token = await CsrfTokenAsync(browser);
        foreach (var foreignOrigin in new[] { "https://procurement.egx.test", "http://hr.egx.test", "https://hr.egx.test:5001" })
        {
            using var foreign = await SendLogoutAsync(browser, logout, token, foreignOrigin);
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        }

        // The real browser's form POST serializes Origin as "null" (no-referrer). It is only
        // accepted with the antiforgery token; without one it is still refused.
        using (var nullOrigin = await SendLogoutAsync(browser, logout, token: "", origin: "null"))
            Assert.Equal(HttpStatusCode.BadRequest, nullOrigin.StatusCode);

        using (var ok = await SendLogoutAsync(browser, logout, token, "https://hr.egx.test"))
        {
            Assert.True((int)ok.StatusCode == 302, $"valid: {(int)ok.StatusCode}");
            var redirect = Assert.IsType<Uri>(ok.Headers.Location);
            Assert.StartsWith(fixture.Realm.Authority, redirect.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(redirect.Query);
            Assert.Equal(KeycloakRealm.ClientId, query["client_id"].ToString());
            Assert.False(query.ContainsKey("id_token_hint"));

            using var confirmation = await browser.GetAsync(redirect);
            Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        }
    }

    [Fact]
    public async Task Logout_form_post_navigates_to_keycloak()
    {
        // The Runtime's Sign out is a top-level form POST: fetch cannot follow Keycloak's
        // cross-origin end-session redirect in the address bar, so the SSO session would stay
        // alive. A browser form carries the antiforgery token in the standard form field
        // (no X-CSRF-Token header is possible on a navigation).
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);
        using var callback = login.Callback!;

        var token = await CsrfTokenAsync(browser);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BffLoginFixture.HrOrigin, "/bff/logout"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
            }),
        };
        // A browser sends Origin on a same-origin form POST; with Referrer-Policy: no-referrer
        // Chromium serializes it as "null" (verified in the real browser on try-it).
        request.Headers.TryAddWithoutValidation("Origin", "null");
        using var response = await browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var redirect = Assert.IsType<Uri>(response.Headers.Location);
        Assert.StartsWith(fixture.Realm.Authority, redirect.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

        // The browser follows that redirect to Keycloak; the BFF session is already gone.
        using var keycloak = await browser.GetAsync(redirect);
        Assert.Equal(HttpStatusCode.OK, keycloak.StatusCode);
        using var context = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/api/runtime/context"));
        Assert.Equal(HttpStatusCode.Unauthorized, context.StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session_server_side()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);
        using var callback = login.Callback!;
        var cookie = Assert.Single(callback.Headers.GetValues("Set-Cookie"),
            value => value.StartsWith("__Host-egxg.session=", StringComparison.Ordinal)).Split(';')[0];

        // Sanity: the session works.
        using (var before = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user")))
            Assert.True(before.IsSuccessStatusCode);

        var logout = new Uri(BffLoginFixture.HrOrigin, "/bff/logout");
        using var signedOut = await SendLogoutAsync(browser, logout, token: await CsrfTokenAsync(browser));

        // Try the previously valid cookie with a client that did not receive the deletion header.
        using var staleBrowser = fixture.Factory.CreateClient();
        using var staleRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        staleRequest.Headers.Add("Cookie", cookie);
        using var after = await staleBrowser.SendAsync(staleRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Login_and_logout_are_recorded_in_the_tamper_evident_audit()
    {
        // ADR-0023, issue #58: logins and logouts are the first audited events.
        var marker = await AuditSeqMarkerAsync();

        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            browser, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);

        using var signedOut = await SendLogoutAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/logout"), await CsrfTokenAsync(browser));
        Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);

        var events = await AuditEventsAfterAsync(marker);
        Assert.Equal(new[] { "login", "logout" }, events.Select(e => e.EventType).ToArray());
        Assert.All(events, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Actor)); // the Keycloak sub
            Assert.Equal(KeycloakRealm.Username, e.Username);
            Assert.Equal("hr", e.Application);
        });
    }

    private static async Task<long> AuditSeqMarkerAsync()
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            "SELECT coalesce(max(seq), 0) FROM audit.audit_records", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<List<(string EventType, string Actor, string? Username, string? Application)>>
        AuditEventsAfterAsync(long marker)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application'
            FROM audit.audit_records WHERE seq > $1 ORDER BY seq
            """,
            conn);
        cmd.Parameters.AddWithValue(marker);
        var events = new List<(string, string, string?, string?)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            events.Add((reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return events;
    }

    private static async Task<string> CsrfTokenAsync(HttpClient browser)
    {
        using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/csrf"));
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("No csrf token issued.");
    }

    private static async Task<HttpResponseMessage> SendLogoutAsync(
        HttpClient browser, Uri logout, string token, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, logout)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>()),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        if (origin is not null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        return await browser.SendAsync(request);
    }

    [Fact]
    public async Task Unknown_host_is_rejected()
    {
        using var browser = fixture.CreateBrowser();

        using var foreign = await browser.GetAsync(new Uri("https://evil.example/bff/user"));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);

        // Not a valid Application slug either (ADR-0020).
        using var badSlug = await browser.GetAsync(new Uri("https://HR_Tenant.egx.test/bff/user"));
        Assert.Equal(HttpStatusCode.BadRequest, badSlug.StatusCode);
    }

    [Fact]
    public async Task Directory_changes_show_up_at_the_next_login_but_not_in_a_live_session()
    {
        // ADR-0016: people facts come from the directory through Keycloak; here the Admin REST
        // update stands in for the AD sync. Freshness = the next login (token claims are minted
        // then); an established BFF session keeps the claims it was built with.
        using var established = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            established, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);

        await fixture.Realm.SetUserAttributesAsync(KeycloakRealm.Username, new Dictionary<string, string>
        {
            ["department"] = "Market Surveillance",
            ["manager"] = "CN=Sara Ibrahim,OU=Surveillance,DC=egx,DC=local",
        });

        try
        {
            // The established session still shows the facts it logged in with.
            var stale = await GetJsonAsync(established, new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
            Assert.Equal("Disclosure Operations", stale.GetProperty("department").GetString());

            // A fresh login sees the updated directory values.
            using var fresh = fixture.CreateBrowser();
            var relogin = await KeycloakBrowser.TryLoginAsync(
                fresh, HrLogin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
            Assert.True(relogin.LoggedIn && relogin.UsedCredentials);
            var updated = await GetJsonAsync(fresh, new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
            Assert.Equal("Market Surveillance", updated.GetProperty("department").GetString());
            Assert.Equal("Sara Ibrahim", updated.GetProperty("manager").GetString());
        }
        finally
        {
            // The realm is shared by this class's tests: put the directory back.
            await fixture.Realm.SetUserAttributesAsync(KeycloakRealm.Username, new Dictionary<string, string>
            {
                ["department"] = "Disclosure Operations",
                ["manager"] = "CN=Ahmed Mahmoud,OU=Disclosure,DC=egx,DC=local",
            });
        }
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient browser, Uri url)
    {
        using var response = await browser.GetAsync(url);
        Assert.True(response.IsSuccessStatusCode,
            $"GET {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }
}
