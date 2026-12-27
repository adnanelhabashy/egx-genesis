using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #480 (ADR-0027): Partner Users are asked for a code at every login. The realm here
/// is imported from the rendered template WITHOUT relaxing unmanagedAttributePolicy, so the
/// shipped partner_id declaration is what makes the invite store the attribute and the second
/// login ask for TOTP.
/// </summary>
[Collection("Postgres")]
public sealed class PartnerMfaTests(PartnerMfaFixture fixture)
    : IClassFixture<PartnerMfaFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact(Timeout = 180_000)]
    public async Task Invited_partner_user_enrols_then_is_asked_for_a_code()
    {
        var realm = new KeycloakRealm();
        await realm.InitializeAsync(unmanagedAttributes: false);
        try
        {
            var sara = await realm.FindUserAsync("sara.adel@egx.example");
            Assert.NotNull(sara);
            Assert.Equal(["Platform Operations"], sara!.Attributes["department"]);
            Assert.Equal(["CN=Omar Fahmy,OU=Platform,DC=egx,DC=local"], sara.Attributes["manager"]);
            var amira = await realm.FindUserAsync("amira.hassan@egx.example");
            Assert.NotNull(amira);
            Assert.Equal(["Disclosure Operations"], amira!.Attributes["department"]);
            Assert.Equal(["CN=Ahmed Mahmoud,OU=Disclosure,DC=egx,DC=local"], amira.Attributes["manager"]);

            using var host = BffLoginFixture.CreateApiFactory(realm.Authority);
            using var adminBrowser = BffLoginFixture.CreateBrowser(host, realm.Authority);
            await LoginAsync(adminBrowser, PlatformOrigin, "sara.adel", "sara-dev-only");

            var email = $"partner.admin.{Guid.NewGuid():N}@egx.test";
            var name = $"Partner {Guid.NewGuid():N}"[..24];
            using var created = await SendAsync(adminBrowser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/partners"), new { name, administratorEmail = email });
            Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
            var partnerId = body.GetProperty("id").GetGuid();
            var partnerAdminId = body.GetProperty("administrator").GetProperty("id").GetGuid();

            var invited = await realm.FindUserAsync(email);
            Assert.NotNull(invited);
            Assert.True(invited!.Enabled);
            Assert.Contains("UPDATE_PASSWORD", invited.RequiredActions);
            Assert.Contains("CONFIGURE_TOTP", invited.RequiredActions);
            Assert.Equal([partnerId.ToString()], invited.Attributes["partner_id"]);

            var password = $"pw-{Guid.NewGuid():N}";
            await realm.ActivateInvitedUserAsync(partnerAdminId, password);

            using var enrolment = BffLoginFixture.CreateBrowser(host, realm.Authority);
            var first = await KeycloakBrowser.TryLoginWithTotpAsync(enrolment,
                new Uri(BffLoginFixture.HrOrigin, "/bff/login"), email, password, "");
            first.Callback?.Dispose();
            Assert.True(first.LoggedIn && first.TotpKey is not null, "Enrolment login did not complete.");
            Assert.False(first.OtpPrompted, "Enrolment proves only the password.");

            using var second = BffLoginFixture.CreateBrowser(host, realm.Authority);
            var relogin = await KeycloakBrowser.TryLoginWithTotpAsync(second,
                new Uri(BffLoginFixture.HrOrigin, "/bff/login"), email, password, "", first.TotpKey);
            relogin.Callback?.Dispose();
            Assert.True(relogin.LoggedIn, "Second login did not complete.");
            Assert.True(relogin.OtpPrompted, "An enrolled Partner User must be asked for a code at every login.");

            using var me = await second.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            Assert.Contains(email, await me.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Partner_user_cannot_change_or_remove_own_partner_id_via_account_api()
    {
        var username = $"acct.{Guid.NewGuid():N}"[..20];
        var password = $"pw-{Guid.NewGuid():N}";
        var partnerId = Guid.NewGuid();
        await fixture.Realm.CreateUserAsync(username, "Partner Account", password,
            new Dictionary<string, string> { ["partner_id"] = partnerId.ToString() });
        var accountClient = await fixture.Realm.CreatePasswordGrantClientAsync();
        var token = await fixture.Realm.UserTokenAsync(username, password,
            accountClient.ClientId, accountClient.ClientSecret);

        using var http = new HttpClient();
        async Task<HttpResponseMessage> UpdateAccountAsync(object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{fixture.Realm.Authority}/account/")
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new("Bearer", token);
            return await http.SendAsync(request);
        }

        var email = $"{username}@egx.test";
        using (var change = await UpdateAccountAsync(new
        {
            username,
            email,
            firstName = "Partner",
            lastName = "Account",
            attributes = new Dictionary<string, string[]> { ["partner_id"] = [Guid.NewGuid().ToString()] },
        }))
        {
            var changeBody = await change.Content.ReadAsStringAsync();
            Assert.True(change.StatusCode == HttpStatusCode.BadRequest,
                $"{(int)change.StatusCode} {change.StatusCode}: {changeBody}");
        }
        var afterChange = await fixture.Realm.FindUserAsync(email);
        Assert.Equal([partnerId.ToString()], afterChange!.Attributes["partner_id"]);

        using (var remove = await UpdateAccountAsync(new
        {
            username,
            email,
            firstName = "Partner",
            lastName = "Account",
            attributes = new Dictionary<string, string[]>(),
        }))
        {
            Assert.True(remove.IsSuccessStatusCode,
                $"{(int)remove.StatusCode} {await remove.Content.ReadAsStringAsync()}");
        }
        var afterRemove = await fixture.Realm.FindUserAsync(email);
        Assert.Equal([partnerId.ToString()], afterRemove!.Attributes["partner_id"]);
    }

    [Fact(Timeout = 180_000)]
    public async Task Invite_on_a_realm_without_declaration_fails_cleanly_and_retries_after_declaring()
    {
        var oldRealm = new KeycloakRealm();
        await oldRealm.InitializeAsync(unmanagedAttributes: false, mutate: realm =>
        {
            if (realm["components"] is System.Text.Json.Nodes.JsonObject components)
                components.Remove("org.keycloak.userprofile.UserProfileProvider");
        });
        try
        {
            using var host = BffLoginFixture.CreateApiFactory(oldRealm.Authority);
            using var adminBrowser = BffLoginFixture.CreateBrowser(host, oldRealm.Authority);
            await LoginAsync(adminBrowser, PlatformOrigin, "sara.adel", "sara-dev-only");

            var partnerName = $"Old Realm Partner {Guid.NewGuid():N}"[..30];
            var administratorEmail = $"old.realm.admin.{Guid.NewGuid():N}@egx.test";
            var createdUri = new Uri(PlatformOrigin, "/api/admin/partners");
            using (var failed = await SendAsync(adminBrowser, HttpMethod.Post, createdUri,
                       new { name = partnerName, administratorEmail }))
            {
                Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
                Assert.Contains("keycloak_unavailable", await failed.Content.ReadAsStringAsync());
            }
            Assert.Null(await oldRealm.FindUserAsync(administratorEmail));
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM access.partners WHERE name = $1", partnerName));
            Assert.Equal(0L, await ScalarAsync<long>(
                """
                SELECT count(*) FROM audit.audit_records
                WHERE event_type = 'partner.created' AND details->>'email' = $1
                """, administratorEmail));
            var directEmail = $"old.realm.direct.{Guid.NewGuid():N}@egx.test";
            var administration = host.Services.GetRequiredService<IPartnerAdministration>();
            var saraId = await oldRealm.GetUserIdAsync("sara.adel");
            var error = await Assert.ThrowsAsync<KeycloakAdminException>(() =>
                administration.CreatePartnerAsync($"Old Realm Direct {Guid.NewGuid():N}"[..30], directEmail, saraId));
            Assert.Contains("partner_id", error.Message, StringComparison.Ordinal);
            Assert.Contains("declaration", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("verify.sh", error.Message, StringComparison.Ordinal);
            Assert.Null(await oldRealm.FindUserAsync(directEmail));

            var partnerId = Guid.NewGuid();
            await ExecuteAsync("INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)",
                partnerId, $"partner-{partnerId:N}", "Old Realm Invite Partner");
            var amiraId = await oldRealm.GetUserIdAsync("amira.hassan");
            await ExecuteAsync(
                "INSERT INTO access.partner_administrators (partner_id, user_id) VALUES ($1, $2)",
                partnerId, amiraId);

            using var partnerAdminBrowser = BffLoginFixture.CreateBrowser(host, oldRealm.Authority);
            await LoginAsync(partnerAdminBrowser, PlatformOrigin, "amira.hassan", "amira-dev-only");
            var inviteEmail = $"old.realm.invitee.{Guid.NewGuid():N}@egx.test";
            var inviteUri = new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users");
            using (var failed = await SendAsync(partnerAdminBrowser, HttpMethod.Post, inviteUri,
                       new { email = inviteEmail }))
            {
                Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
                Assert.Contains("keycloak_unavailable", await failed.Content.ReadAsStringAsync());
            }
            Assert.Null(await oldRealm.FindUserAsync(inviteEmail));
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM access.partner_users WHERE partner_id = $1", partnerId));
            Assert.Equal(0L, await ScalarAsync<long>(
                """
                SELECT count(*) FROM audit.audit_records
                WHERE event_type = 'partner.user_invited' AND details->>'email' = $1
                """, inviteEmail));

            await oldRealm.DeclarePartnerIdAsync();

            using var retriedCreate = await SendAsync(adminBrowser, HttpMethod.Post, createdUri,
                new { name = partnerName, administratorEmail });
            Assert.True(retriedCreate.StatusCode == HttpStatusCode.Created,
                $"{(int)retriedCreate.StatusCode} {await retriedCreate.Content.ReadAsStringAsync()}");
            var createdBody = JsonDocument.Parse(await retriedCreate.Content.ReadAsStringAsync()).RootElement;
            var storedPartnerId = createdBody.GetProperty("id").GetGuid();
            var storedAdministrator = await oldRealm.FindUserAsync(administratorEmail);
            Assert.NotNull(storedAdministrator);
            Assert.Equal([storedPartnerId.ToString()], storedAdministrator!.Attributes["partner_id"]);

            using var retriedInvite = await SendAsync(partnerAdminBrowser, HttpMethod.Post, inviteUri,
                new { email = inviteEmail });
            Assert.True(retriedInvite.StatusCode == HttpStatusCode.Created,
                $"{(int)retriedInvite.StatusCode} {await retriedInvite.Content.ReadAsStringAsync()}");
            var storedInvitee = await oldRealm.FindUserAsync(inviteEmail);
            Assert.NotNull(storedInvitee);
            Assert.Equal([partnerId.ToString()], storedInvitee!.Attributes["partner_id"]);
            Assert.Equal(1L, await ScalarAsync<long>(
                "SELECT count(*) FROM access.partner_users WHERE partner_id = $1", partnerId));
        }
        finally
        {
            await oldRealm.DeleteAsync();
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task Gateway_refuses_partner_session_without_mfa_and_leaves_other_sessions()
    {
        var origin = await SeedExternalApplicationAsync();
        using var host = fixture.CreateGatewayHost(external: false);
        var partner = await CreatePartnerUserAsync(origin, partnerAttribute: true, enrolled: false);

        using var partnerBrowser = BffLoginFixture.CreateBrowser(host, fixture.Realm.Authority);
        var partnerLogin = await KeycloakBrowser.TryLoginAsync(partnerBrowser,
            new Uri(origin, "/bff/login"), partner.Username, partner.Password);
        partnerLogin.Callback?.Dispose();
        Assert.True(partnerLogin.LoggedIn && partnerLogin.UsedCredentials);

        using (var offGateway = await partnerBrowser.GetAsync(new Uri(origin, "/bff/user")))
            Assert.Equal(HttpStatusCode.OK, offGateway.StatusCode);
        using (var onGateway = await GetOnGatewayAsync(partnerBrowser, new Uri(origin, "/bff/user")))
            Assert.Equal(HttpStatusCode.Unauthorized, onGateway.StatusCode);

        var plain = await CreateNonPartnerUserAsync();
        using var plainBrowser = BffLoginFixture.CreateBrowser(host, fixture.Realm.Authority);
        var plainLogin = await KeycloakBrowser.TryLoginAsync(plainBrowser,
            new Uri(origin, "/bff/login"), plain.Username, plain.Password);
        plainLogin.Callback?.Dispose();
        Assert.True(plainLogin.LoggedIn);
        using var plainOnGateway = await GetOnGatewayAsync(plainBrowser, new Uri(origin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, plainOnGateway.StatusCode);
    }

    [Fact(Timeout = 180_000)]
    public async Task Gateway_accepts_partner_session_with_mfa()
    {
        var origin = await SeedExternalApplicationAsync();
        var partner = await CreatePartnerUserAsync(origin, partnerAttribute: true, enrolled: true);
        using var host = fixture.CreateGatewayHost(external: true);
        using var browser = BffLoginFixture.CreateBrowser(host, fixture.Realm.Authority);
        var login = await KeycloakBrowser.TryLoginWithTotpAsync(browser,
            new Uri(origin, "/bff/login"), partner.Username, partner.Password, "", partner.TotpKey);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn && login.OtpPrompted);

        using var onGateway = await GetOnGatewayAsync(browser, new Uri(origin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, onGateway.StatusCode);
    }

    [Fact(Timeout = 180_000)]
    public async Task Sso_bypass_without_otp_ends_in_code_prompt_and_keeps_return_url()
    {
        var origin = await SeedExternalApplicationAsync();
        var partner = await CreatePartnerUserAsync(origin, partnerAttribute: true, enrolled: false);
        using var internalHost = fixture.CreateGatewayHost(external: false);
        using var externalHost = fixture.CreateGatewayHost(external: true);
        using var switchable = new SwitchableHandler(
            new ForwardingHandler(internalHost.Server.CreateHandler()),
            new EdgeHeaderHandler(externalHost.Server.CreateHandler()));
        using var browser = BffLoginFixture.CreateBrowser(switchable, fixture.Realm.Authority);

        // Password-only sign-in to another Keycloak client (no TOTP exists yet), then the user
        // enrols in a separate browser: this browser keeps a password-only Keycloak SSO session
        // and an older session cookie on the application host.
        var internalLogin = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(origin, "/bff/login"), partner.Username, partner.Password);
        internalLogin.Callback?.Dispose();
        Assert.True(internalLogin.LoggedIn && internalLogin.UsedCredentials);
        Assert.False(internalLogin.OtpPrompted);
        var totpKey = await EnrolTotpAsync(partner, origin);

        switchable.UseExternal = true;
        var gatewayLogin = await KeycloakBrowser.FollowLoginAsync(browser,
            new Uri(origin, "/bff/login?returnUrl=%2Fbff%2Fuser"), partner.Username, partner.Password, "",
            totpKey);
        Assert.NotNull(gatewayLogin.Callback);
        using var callback = gatewayLogin.Callback!;
        Assert.True(gatewayLogin.LoggedIn,
            $"Gateway login did not complete: {(int)callback.StatusCode} {await callback.Content.ReadAsStringAsync()}");
        Assert.True(gatewayLogin.OtpPrompted, "The SSO bypass must end in a real code prompt.");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/bff/user",
            new Uri(origin, callback.Headers.Location!.ToString()).PathAndQuery);
        Assert.True(gatewayLogin.Hops < 20, $"Login took {gatewayLogin.Hops} hops.");

        using var onGateway = await browser.GetAsync(new Uri(origin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, onGateway.StatusCode);
    }

    [Fact(Timeout = 180_000)]
    public async Task Gateway_prompt_login_rejects_open_redirect()
    {
        var origin = await SeedExternalApplicationAsync();
        var partner = await CreatePartnerUserAsync(origin, partnerAttribute: true, enrolled: false);
        using var internalHost = fixture.CreateGatewayHost(external: false);
        using var externalHost = fixture.CreateGatewayHost(external: true);
        using var switchable = new SwitchableHandler(
            new ForwardingHandler(internalHost.Server.CreateHandler()),
            new EdgeHeaderHandler(externalHost.Server.CreateHandler()));
        using var browser = BffLoginFixture.CreateBrowser(switchable, fixture.Realm.Authority);

        var internalLogin = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(origin, "/bff/login"), partner.Username, partner.Password);
        internalLogin.Callback?.Dispose();
        Assert.True(internalLogin.LoggedIn);
        var totpKey = await EnrolTotpAsync(partner, origin);

        switchable.UseExternal = true;
        var gatewayLogin = await KeycloakBrowser.FollowLoginAsync(browser,
            new Uri(origin, "/bff/login?returnUrl=%2F%2Fevil.example"), partner.Username, partner.Password, "",
            totpKey);
        Assert.NotNull(gatewayLogin.Callback);
        using var callback = gatewayLogin.Callback!;
        Assert.True(gatewayLogin.LoggedIn, $"Gateway login did not complete: {(int)callback.StatusCode}");
        Assert.True(gatewayLogin.OtpPrompted);
        var redirect = new Uri(origin, callback.Headers.Location!.ToString());
        Assert.Equal("/", redirect.PathAndQuery);
        Assert.NotEqual("evil.example", redirect.Host);
    }

    [Fact(Timeout = 180_000)]
    public async Task Gateway_login_without_stored_partner_id_stops_with_403_mfa_required()
    {
        var origin = await SeedExternalApplicationAsync();
        // A DB Partner User whose Keycloak user lost the partner_id attribute cannot complete
        // OTP; the prompt=login retry must stop once instead of looping.
        var partner = await CreatePartnerUserAsync(origin, partnerAttribute: false, enrolled: false);
        using var host = fixture.CreateGatewayHost(external: true);
        using var browser = BffLoginFixture.CreateBrowser(
            new EdgeHeaderHandler(host.Server.CreateHandler()), fixture.Realm.Authority);
        var attempt = await KeycloakBrowser.FollowLoginAsync(browser,
            new Uri(origin, "/bff/login?returnUrl=%2Fbff%2Fuser"), partner.Username, partner.Password, "");
        Assert.NotNull(attempt.Callback);
        using var callback = attempt.Callback!;
        Assert.False(attempt.LoggedIn);
        Assert.Equal(HttpStatusCode.Forbidden, callback.StatusCode);
        Assert.Contains("mfa_required", await callback.Content.ReadAsStringAsync());
        Assert.True(attempt.Hops < 20, $"Login retried endlessly ({attempt.Hops} hops).");
    }

    private async Task<Uri> SeedExternalApplicationAsync()
    {
        var slug = "mfa" + Guid.NewGuid().ToString("N")[..10];
        await ExecuteAsync("INSERT INTO applications.applications (slug, name) VALUES ($1, 'MFA Gateway')", slug);
        await ExecuteAsync("UPDATE applications.applications SET external = true WHERE slug = $1", slug);
        return new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
    }

    private async Task<PartnerSeed> CreatePartnerUserAsync(Uri origin, bool partnerAttribute, bool enrolled)
    {
        await fixture.Realm.AllowOriginAsync(origin, KeycloakRealm.ClientId);
        await fixture.Realm.AllowOriginAsync(origin, KeycloakRealm.ExternalClientId);
        var partnerId = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)",
            partnerId, $"partner-{partnerId:N}", "MFA Partner");
        var username = $"partner.{Guid.NewGuid():N}"[..20];
        var password = $"pw-{Guid.NewGuid():N}";
        var attributes = partnerAttribute
            ? new Dictionary<string, string> { ["partner_id"] = partnerId.ToString() }
            : null;
        var userId = await fixture.Realm.CreateUserAsync(username, "Partner User", password, attributes,
            requiredActions: enrolled ? ["CONFIGURE_TOTP"] : null);
        await ExecuteAsync("INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)",
            userId, partnerId);

        byte[]? totpKey = null;
        if (enrolled)
        {
            using var browser = fixture.CreateExternalBrowser();
            var enrolment = await KeycloakBrowser.TryLoginWithTotpAsync(browser,
                new Uri(origin, "/bff/login"), username, password, "");
            enrolment.Callback?.Dispose();
            Assert.True(enrolment.LoggedIn && enrolment.TotpKey is not null,
                "Partner enrolment did not complete.");
            totpKey = enrolment.TotpKey;
        }
        return new PartnerSeed(partnerId, userId, username, password, totpKey);
    }

    private async Task<byte[]> EnrolTotpAsync(PartnerSeed partner, Uri origin)
    {
        await fixture.Realm.SetRequiredActionsAsync(partner.UserId, "CONFIGURE_TOTP");
        using var browser = fixture.CreateExternalBrowser();
        var enrolment = await KeycloakBrowser.TryLoginWithTotpAsync(browser,
            new Uri(origin, "/bff/login"), partner.Username, partner.Password, "");
        enrolment.Callback?.Dispose();
        Assert.True(enrolment.LoggedIn && enrolment.TotpKey is not null,
            "Partner enrolment did not complete.");
        return enrolment.TotpKey!;
    }

    private async Task<(string Username, string Password)> CreateNonPartnerUserAsync()
    {
        var username = $"plain.{Guid.NewGuid():N}"[..20];
        var password = $"pw-{Guid.NewGuid():N}";
        await fixture.Realm.CreateUserAsync(username, "Plain User", password);
        return (username, password);
    }

    private static async Task<HttpResponseMessage> GetOnGatewayAsync(HttpClient browser, Uri url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Egx-Edge", "gateway");
        return await browser.SendAsync(request);
    }

    private sealed record PartnerSeed(Guid PartnerId, Guid UserId, string Username, string Password,
        byte[]? TotpKey);

    private class ForwardingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected virtual void Prepare(HttpRequestMessage request) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Prepare(request);
            return base.SendAsync(request, cancellationToken);
        }

        public Task<HttpResponseMessage> ForwardAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Prepare(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class EdgeHeaderHandler(HttpMessageHandler inner) : ForwardingHandler(inner)
    {
        protected override void Prepare(HttpRequestMessage request)
        {
            if (!request.Headers.Contains("X-Egx-Edge"))
                request.Headers.TryAddWithoutValidation("X-Egx-Edge", "gateway");
        }
    }

    private sealed class SwitchableHandler(ForwardingHandler internalHandler, ForwardingHandler externalHandler)
        : HttpMessageHandler
    {
        public bool UseExternal { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            (UseExternal ? externalHandler : internalHandler).ForwardAsync(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                internalHandler.Dispose();
                externalHandler.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}

public sealed class PartnerMfaFixture : IAsyncLifetime
{
    public KeycloakRealm Realm { get; private set; } = null!;
    public WebApplicationFactory<Program> ExternalFactory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await BffLoginFixture.SeedDatabaseAsync();
        var rendered = await KeycloakRealm.RenderAsync("realm.template.json",
            KeycloakProvisioningFixture.TemplateValues);
        Realm = await KeycloakRealm.ImportAsync(rendered, unmanagedAttributes: false);
        ExternalFactory = CreateFactory(KeycloakRealm.ExternalClientId,
            KeycloakProvisioningFixture.TemplateValues["BFF_EXTERNAL_CLIENT_SECRET"]);
    }

    public WebApplicationFactory<Program> CreateGatewayHost(bool external) =>
        CreateFactory(external ? KeycloakRealm.ExternalClientId : KeycloakRealm.ClientId,
                KeycloakProvisioningFixture.TemplateValues[external ? "BFF_EXTERNAL_CLIENT_SECRET" : "BFF_CLIENT_SECRET"],
                edgeGateway: true)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddTransient<IStartupFilter>(_ =>
                    new RemoteAddressStartupFilter(IPAddress.Parse("127.0.0.1")))));

    private WebApplicationFactory<Program> CreateFactory(string clientId, string clientSecret,
        bool edgeGateway = false)
    {
        var overrides = new Dictionary<string, string?>
        {
            ["Auth:ClientId"] = clientId,
            ["Auth:ClientSecret"] = clientSecret,
            ["Auth:AdminClientSecret"] = KeycloakProvisioningFixture.TemplateValues["EGX_KEYCLOAK_ADMIN_CLIENT_SECRET"],
            ["Auth:ManageUsersClientSecret"] = KeycloakProvisioningFixture.TemplateValues["EGX_MANAGE_USERS_CLIENT_SECRET"],
            ["Keycloak:AdminClientSecret"] = KeycloakProvisioningFixture.TemplateValues["EGX_USER_STATUS_CLIENT_SECRET"],
            ["Platform:InternalClient:ClientSecret"] = KeycloakProvisioningFixture.TemplateValues["PLATFORM_INTERNAL_CLIENT_SECRET"],
        };
        if (edgeGateway)
            overrides["Edge:GatewaySources"] = "127.0.0.1/32";
        return BffLoginFixture.CreateApiFactory(Realm.Authority, overrides);
    }

    public HttpClient CreateExternalBrowser() => BffLoginFixture.CreateBrowser(ExternalFactory, Realm.Authority);

    public async Task DisposeAsync()
    {
        if (ExternalFactory is not null) await ExternalFactory.DisposeAsync();
        if (Realm is not null) await Realm.DeleteAsync();
        NpgsqlConnection.ClearAllPools();
    }

    private sealed class RemoteAddressStartupFilter(IPAddress remote) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = remote;
                await nextMiddleware();
            });
            next(app);
        };
    }
}
