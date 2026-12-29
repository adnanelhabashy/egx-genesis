using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #222: per-environment Keycloak realm template rendering, import, AD/LDAP federation,
/// Partner MFA flow binding on the external BFF client only, and Admin group login on the
/// platform host.
/// </summary>
[Collection("Postgres")]
public sealed class KeycloakProvisioningTests(KeycloakProvisioningFixture fixture)
    : IClassFixture<KeycloakProvisioningFixture>
{
    private static readonly HttpClient KeycloakHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    [Fact(Timeout = 120_000)]
    public async Task Rendered_realm_logs_in_a_creator_and_a_partner()
    {
        var creatorUsername = $"creator.{Guid.NewGuid():N}"[..20];
        var creatorPassword = $"pw-{Guid.NewGuid():N}";
        var creatorId = await fixture.Realm.CreateUserAsync(
            creatorUsername,
            "Nadia Creator",
            creatorPassword,
            new Dictionary<string, string>
            {
                ["department"] = "Operations",
                ["manager"] = "CN=Ahmed Mahmoud,OU=Operations,DC=egx,DC=local",
            });

        using (var creatorBrowser = fixture.CreateInternalBrowser())
        {
            var login = await KeycloakBrowser.TryLoginAsync(
                creatorBrowser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), creatorUsername, creatorPassword);
            login.Callback?.Dispose();
            Assert.True(login.LoggedIn && login.UsedCredentials, "Creator login did not complete.");

            using var userResponse = await creatorBrowser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
            Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
            var user = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(creatorUsername, user.GetProperty("username").GetString());
            Assert.Equal("Operations", user.GetProperty("department").GetString());
            Assert.Equal("Ahmed Mahmoud", user.GetProperty("manager").GetString());

            // Creator Membership works on the platform host design surface without egx-admins.
            var platformLogin = await KeycloakBrowser.TryLoginAsync(
                creatorBrowser, new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), creatorUsername, creatorPassword);
            platformLogin.Callback?.Dispose();
            Assert.True(platformLogin.LoggedIn);
            // Seed immediately before the design call so another fixture's cleanup cannot race it.
            await SeedCreatorMembershipAsync("hr", creatorId);
            using var design = await creatorBrowser.GetAsync(
                new Uri(BffLoginFixture.PlatformOrigin, "/api/design/applications/hr/definitions"));
            Assert.Equal(HttpStatusCode.OK, design.StatusCode);
        }

        var partnerUsername = $"partner.{Guid.NewGuid():N}"[..20];
        var partnerPassword = $"pw-{Guid.NewGuid():N}";
        var partnerId = await SeedPartnerAsync($"Partner {Guid.NewGuid():N}");
        var partnerUserId = await fixture.Realm.CreateUserAsync(
            partnerUsername,
            "Tarek Partner",
            partnerPassword,
            new Dictionary<string, string>
            {
                ["partner_id"] = partnerId.ToString(),
            },
            requiredActions: ["CONFIGURE_TOTP"]);
        await SeedPartnerUserAsync(partnerId, partnerUserId);

        using var partnerBrowser = fixture.CreateExternalBrowser();
        var partnerLogin = await KeycloakBrowser.EnrolThenLoginWithOtpAsync(
            fixture.CreateExternalBrowser, partnerBrowser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"),
            partnerUsername, partnerPassword);
        partnerLogin.Callback?.Dispose();
        Assert.True(partnerLogin.LoggedIn && partnerLogin.UsedCredentials, "Partner MFA login did not complete.");

        using var partnerUser = await partnerBrowser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, partnerUser.StatusCode);
        Assert.Equal(partnerUsername,
            JsonDocument.Parse(await partnerUser.Content.ReadAsStringAsync()).RootElement.GetProperty("username").GetString());

        // #476: the rendered realm itself reports the OTP login, so the token's MFA gate opens.
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, "/api/account/tokens"))
        {
            Content = JsonContent.Create(new { name = "ci", lifetimeDays = 1, scopes = new[] { "records:read" } }),
        };
        tokenRequest.Headers.Add("X-CSRF-Token", await BffLoginFixture.CsrfTokenAsync(partnerBrowser));
        using var tokenResponse = await partnerBrowser.SendAsync(tokenRequest);
        Assert.True(tokenResponse.StatusCode == HttpStatusCode.Created,
            $"{(int)tokenResponse.StatusCode} {await tokenResponse.Content.ReadAsStringAsync()}");
    }

    [Fact(Timeout = 120_000)]
    public async Task Federation_claims()
    {
        var admin = await KeycloakRealm.AdminTokenAsync(KeycloakHttp);

        var components = await GetJsonAsync(KeycloakHttp, admin,
            $"{KeycloakRealm.BaseUrl}/admin/realms/{fixture.Realm.RealmName}/components");
        var ldap = components.EnumerateArray().Single(c =>
            c.TryGetProperty("name", out var n) && n.GetString() == "egx-ad"
            && c.TryGetProperty("providerId", out var pid) && pid.GetString() == "ldap"
            && c.TryGetProperty("providerType", out var pt) && pt.GetString() == "org.keycloak.storage.UserStorageProvider");
        var ldapId = ldap.GetProperty("id").GetString()!;
        var ldapConfig = ldap.GetProperty("config");
        Assert.Equal("ad", ldapConfig.GetProperty("vendor")[0].GetString());
        Assert.Equal("READ_ONLY", ldapConfig.GetProperty("editMode")[0].GetString());
        Assert.Equal($"ldaps://{KeycloakProvisioningFixture.LdapHost}:636", ldapConfig.GetProperty("connectionUrl")[0].GetString());
        Assert.Equal("86400", ldapConfig.GetProperty("fullSyncPeriod")[0].GetString());
        Assert.Equal("3600", ldapConfig.GetProperty("changedSyncPeriod")[0].GetString());
        Assert.Equal("1000", ldapConfig.GetProperty("batchSizeForSync")[0].GetString());

        foreach (var attr in new[] { "department", "manager" })
        {
            var mapper = components.EnumerateArray().Single(c =>
                c.TryGetProperty("parentId", out var pid) && pid.GetString() == ldapId
                && c.TryGetProperty("name", out var n) && n.GetString() == attr
                && c.TryGetProperty("providerId", out var mp) && mp.GetString() == "user-attribute-ldap-mapper");
            var cfg = mapper.GetProperty("config");
            Assert.Equal("true", cfg.GetProperty("read.only")[0].GetString());
            Assert.Equal(attr, cfg.GetProperty("user.model.attribute")[0].GetString());
            Assert.Equal(attr, cfg.GetProperty("ldap.attribute")[0].GetString());
        }

        var groupMapper = components.EnumerateArray().Single(c =>
            c.TryGetProperty("parentId", out var pid) && pid.GetString() == ldapId
            && c.TryGetProperty("providerId", out var mp) && mp.GetString() == "group-ldap-mapper");
        var groupCfg = groupMapper.GetProperty("config");
        Assert.Equal("READ_ONLY", groupCfg.GetProperty("mode")[0].GetString());
        Assert.Equal("member", groupCfg.GetProperty("membership.ldap.attribute")[0].GetString());
        Assert.Equal(KeycloakProvisioningFixture.LdapGroupsDn, groupCfg.GetProperty("groups.dn")[0].GetString());

        // BFF clients expose department, manager and groups; Elsa Studio keeps groups.
        var clients = await GetJsonAsync(KeycloakHttp, admin,
            $"{KeycloakRealm.BaseUrl}/admin/realms/{fixture.Realm.RealmName}/clients");
        foreach (var bffId in new[] { KeycloakRealm.ClientId, KeycloakRealm.ExternalClientId })
        {
            var client = clients.EnumerateArray().Single(c => c.GetProperty("clientId").GetString() == bffId);
            var mappers = client.GetProperty("protocolMappers").EnumerateArray().ToArray();
            Assert.Contains(mappers, m => m.GetProperty("name").GetString() == "department");
            Assert.Contains(mappers, m => m.GetProperty("name").GetString() == "manager");
            var groupsMapper = Assert.Single(mappers, m => m.GetProperty("name").GetString() == "groups");
            Assert.Equal("true", groupsMapper.GetProperty("config").GetProperty("id.token.claim").GetString());
            Assert.Equal("true", groupsMapper.GetProperty("config").GetProperty("access.token.claim").GetString());
        }
        var elsa = clients.EnumerateArray().Single(c => c.GetProperty("clientId").GetString() == "elsa-studio");
        var elsaGroups = Assert.Single(elsa.GetProperty("protocolMappers").EnumerateArray(),
            m => m.GetProperty("name").GetString() == "groups");
        Assert.Equal("true", elsaGroups.GetProperty("config").GetProperty("id.token.claim").GetString());
        Assert.Equal("true", elsaGroups.GetProperty("config").GetProperty("access.token.claim").GetString());

        // Login reflects directory attributes and group membership in /bff/user.
        var username = $"fed.{Guid.NewGuid():N}"[..20];
        var password = $"pw-{Guid.NewGuid():N}";
        var userId = await fixture.Realm.CreateUserAsync(
            username,
            "Layla Directory",
            password,
            new Dictionary<string, string>
            {
                ["department"] = "Listing",
                ["manager"] = "CN=Karim Nasser,OU=Listing,DC=egx,DC=local",
            });
        await fixture.Realm.AddUserToGroupAsync(userId, "egx-admins");

        using var browser = fixture.CreateInternalBrowser();
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn);

        using var me = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var profile = JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Listing", profile.GetProperty("department").GetString());
        Assert.Equal("Karim Nasser", profile.GetProperty("manager").GetString());
        Assert.Contains("egx-admins", profile.GetProperty("groups").EnumerateArray().Select(g => g.GetString()));
    }

    [Fact(Timeout = 120_000)]
    public async Task Partner_user_requires_mfa()
    {
        var representation = await fixture.Realm.RealmAsync();
        // #222 review finding: realm browserFlow stays "browser" so internal Admins are not blocked.
        Assert.Equal("browser", representation.GetProperty("browserFlow").GetString());

        var admin = await KeycloakRealm.AdminTokenAsync(KeycloakHttp);
        var flows = await GetJsonAsync(KeycloakHttp, admin,
            $"{KeycloakRealm.BaseUrl}/admin/realms/{fixture.Realm.RealmName}/authentication/flows");
        Assert.Contains(flows.EnumerateArray(), f => f.GetProperty("alias").GetString() == "browser-partner-mfa");

        var executions = await fixture.Realm.FlowExecutionsAsync("browser-partner-mfa");
        var otp = Assert.Single(executions, e => e.ProviderId == "auth-otp-form");
        Assert.Equal("REQUIRED", otp.Requirement);
        var otpGate = Assert.Single(executions, e => e.DisplayName == "browser-partner-mfa otp");
        Assert.Equal("CONDITIONAL", otpGate.Requirement);

        Assert.DoesNotContain("browser-partner-mfa",
            await FlowNamesAsync(fixture.Realm, KeycloakRealm.ClientId, "elsa-studio"));
        Assert.Contains("browser-partner-mfa",
            await FlowNamesAsync(fixture.Realm, KeycloakRealm.ExternalClientId));

        // Negative test: a Partner User cannot complete external login without TOTP.
        var partnerUsername = $"mfa.{Guid.NewGuid():N}"[..20];
        var partnerPassword = $"pw-{Guid.NewGuid():N}";
        await fixture.Realm.CreateUserAsync(
            partnerUsername,
            "Omar Partner",
            partnerPassword,
            new Dictionary<string, string> { ["partner_id"] = "partner-test" },
            requiredActions: ["CONFIGURE_TOTP"]);

        using var browser = fixture.CreateExternalBrowser();
        var withoutOtp = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), partnerUsername, partnerPassword);
        withoutOtp.Callback?.Dispose();
        // Keycloak stops at the CONFIGURE_TOTP form instead of redirecting with an authorization code.
        using var unauthenticated = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact(Timeout = 120_000)]
    public async Task Admin_in_egx_admins_can_log_in_on_platform_host()
    {
        var adminUsername = $"admin.{Guid.NewGuid():N}"[..20];
        var adminPassword = $"pw-{Guid.NewGuid():N}";
        var adminId = await fixture.Realm.CreateUserAsync(adminUsername, "Sara Admin", adminPassword);
        await fixture.Realm.AddUserToGroupAsync(adminId, "egx-admins");

        using (var internalBrowser = fixture.CreateInternalBrowser())
        {
            var login = await KeycloakBrowser.TryLoginAsync(
                internalBrowser, new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), adminUsername, adminPassword);
            login.Callback?.Dispose();
            Assert.True(login.LoggedIn, "egx-admins user was refused on internal platform host.");

            using var apps = await internalBrowser.GetAsync(
                new Uri(BffLoginFixture.PlatformOrigin, "/api/admin/applications"));
            Assert.Equal(HttpStatusCode.OK, apps.StatusCode);
        }

        // Negative test: the same egx-admins user is refused on the internet gateway client (ADR-0027).
        using var externalBrowser = fixture.CreateExternalBrowser();
        var externalLogin = await KeycloakBrowser.TryLoginAsync(
            externalBrowser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), adminUsername, adminPassword);
        externalLogin.Callback?.Dispose();
        Assert.False(externalLogin.LoggedIn, "egx-admins user must be refused on external client.");
        using var unauthenticated = await externalBrowser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact(Timeout = 120_000)]
    public async Task Non_admin_group_is_not_admin()
    {
        await fixture.Realm.EnsureGroupAsync("finance");
        var username = $"finance.{Guid.NewGuid():N}"[..20];
        var password = $"pw-{Guid.NewGuid():N}";
        var userId = await fixture.Realm.CreateUserAsync(username, "Heba Finance", password);
        await fixture.Realm.AddUserToGroupAsync(userId, "finance");

        using var browser = fixture.CreateInternalBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), username, password);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn);

        using var me = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var groups = JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement
            .GetProperty("groups").EnumerateArray().Select(g => g.GetString()).ToArray();
        Assert.Contains("finance", groups);
        Assert.DoesNotContain("egx-admins", groups);

        using var denied = await browser.GetAsync(
            new Uri(BffLoginFixture.PlatformOrigin, "/api/admin/applications"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact(Timeout = 120_000)]
    public async Task Render_rejects_missing_placeholder()
    {
        var incomplete = new Dictionary<string, string>(KeycloakProvisioningFixture.TemplateValues);
        incomplete.Remove("BFF_CLIENT_SECRET");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KeycloakRealm.RenderAsync("realm.template.json", incomplete));
    }

    [Fact(Timeout = 180_000)]
    public async Task Verify_script_requires_admin_only_partner_id_declaration()
    {
        var rendered = await KeycloakRealm.RenderAsync("realm.template.json", TemplateValuesForVerify());
        var directory = Directory.CreateTempSubdirectory("egx-verify-");
        try
        {
            var good = Path.Combine(directory.FullName, "realm.json");
            await File.WriteAllTextAsync(good, rendered);
            var pass = await RunVerifyAsync(good);
            Assert.True(pass.ExitCode == 0, $"verify.sh failed on the rendered template:\n{pass.Output}");

            foreach (var (name, mutate) in new (string Name, Action<JsonObject> Mutate)[]
                     {
                         ("missing", realm => MutatePartnerId(realm, profile => RemovePartnerId(profile))),
                         ("user_view", realm => MutatePartnerId(realm, profile =>
                             SetPartnerIdPermissions(profile, ["admin", "user"], ["admin"]))),
                         ("user_edit", realm => MutatePartnerId(realm, profile =>
                             SetPartnerIdPermissions(profile, ["admin"], ["admin", "user"]))),
                         ("unmanaged", realm => SetProfileField(realm, profile =>
                             profile["unmanagedAttributePolicy"] = "ENABLED")),
                     })
            {
                var mutant = JsonNode.Parse(rendered)!.AsObject();
                mutate(mutant);
                var bad = Path.Combine(directory.FullName, $"{name}.json");
                await File.WriteAllTextAsync(bad, mutant.ToJsonString());
                var fail = await RunVerifyAsync(bad);
                Assert.True(fail.ExitCode != 0, $"verify.sh accepted realm variant '{name}':\n{fail.Output}");
                Assert.Contains("partner_id", fail.Output, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static IReadOnlyDictionary<string, string> TemplateValuesForVerify()
    {
        var values = new Dictionary<string, string>(KeycloakProvisioningFixture.TemplateValues)
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["LDAP_HOST"] = KeycloakProvisioningFixture.LdapHost,
        };
        return values;
    }

    private static void MutatePartnerId(JsonObject realm, Action<JsonObject> mutate) =>
        SetProfileField(realm, mutate);

    private static void SetProfileField(JsonObject realm, Action<JsonObject> mutate)
    {
        var config = realm["components"]?["org.keycloak.userprofile.UserProfileProvider"]?[0]?["config"]
            ?? throw new InvalidOperationException("Realm template has no user-profile component.");
        var profile = JsonNode.Parse(config["kc.user.profile.config"]![0]!.GetValue<string>())!.AsObject();
        mutate(profile);
        config["kc.user.profile.config"] = new JsonArray(profile.ToJsonString());
    }

    private static void RemovePartnerId(JsonObject profile)
    {
        var attributes = profile["attributes"]!.AsArray();
        var partner = attributes.FirstOrDefault(attribute => attribute?["name"]?.GetValue<string>() == "partner_id");
        Assert.NotNull(partner);
        attributes.Remove(partner);
    }

    private static void SetPartnerIdPermissions(JsonObject profile, string[] view, string[] edit)
    {
        var partner = profile["attributes"]!.AsArray()
            .Single(attribute => attribute?["name"]?.GetValue<string>() == "partner_id")!.AsObject();
        partner["permissions"] = new JsonObject
        {
            ["view"] = new JsonArray([.. view.Select(value => JsonValue.Create(value))]),
            ["edit"] = new JsonArray([.. edit.Select(value => JsonValue.Create(value))]),
        };
    }

    private static async Task<(int ExitCode, string Output)> RunVerifyAsync(string realmFile)
    {
        var root = FindRepoRoot();
        var start = new ProcessStartInfo("bash",
            [Path.Combine(root, "deploy", "keycloak", "verify.sh"), "--realm-file", realmFile])
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["KEYCLOAK_URL"] = KeycloakRealm.BaseUrl;
        start.Environment["KEYCLOAK_ADMIN_USER"] = "admin";
        start.Environment["KEYCLOAK_ADMIN_PASSWORD"] = "admin-dev-only";
        start.Environment["PLATFORM_DOMAIN"] = BffLoginFixture.PlatformDomain;
        start.Environment["LDAP_HOST"] = KeycloakProvisioningFixture.LdapHost;
        start.Environment["SMTP_HOST"] = "127.0.0.1";
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start verify.sh.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdout, stderr);
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "build.sh")))
            directory = directory.Parent;
        return directory?.FullName
            ?? throw new InvalidOperationException("Could not find the repository root.");
    }

    private static async Task<IReadOnlyList<string>> FlowNamesAsync(KeycloakRealm realm, params string[] clientIds)
    {
        var admin = await KeycloakRealm.AdminTokenAsync(KeycloakHttp);
        var flows = (await GetJsonAsync(KeycloakHttp, admin,
                $"{KeycloakRealm.BaseUrl}/admin/realms/{realm.RealmName}/authentication/flows"))
            .EnumerateArray()
            .ToDictionary(f => f.GetProperty("id").GetString()!, f => f.GetProperty("alias").GetString()!);
        var clients = await GetJsonAsync(KeycloakHttp, admin,
            $"{KeycloakRealm.BaseUrl}/admin/realms/{realm.RealmName}/clients");

        var bound = new List<string>();
        foreach (var clientId in clientIds)
        {
            var client = clients.EnumerateArray().Single(c => c.GetProperty("clientId").GetString() == clientId);
            if (client.TryGetProperty("authenticationFlowBindingOverrides", out var overrides)
                && overrides.TryGetProperty("browser", out var browserFlowId)
                && browserFlowId.GetString() is { Length: > 0 } id)
            {
                bound.Add(flows.TryGetValue(id, out var alias) ? alias : id);
            }
        }
        return bound;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string token, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Headers = { Authorization = new("Bearer", token) },
        };
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task SeedCreatorMembershipAsync(string slug, Guid userId)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
            SELECT id, $2, true, false FROM applications.applications WHERE slug = $1
            ON CONFLICT (application_id, user_id) DO UPDATE SET creator = true
            """, conn);
        cmd.Parameters.AddWithValue(slug);
        cmd.Parameters.AddWithValue(userId);
        var affected = await cmd.ExecuteNonQueryAsync();
        Assert.Equal(1, affected);
    }

    private static async Task<Guid> SeedPartnerAsync(string name)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)", conn);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue(name);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task SeedPartnerUserAsync(Guid partnerId, Guid userId)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO access.partner_users (partner_id, user_id) VALUES ($1, $2) ON CONFLICT DO NOTHING", conn);
        cmd.Parameters.AddWithValue(partnerId);
        cmd.Parameters.AddWithValue(userId);
        await cmd.ExecuteNonQueryAsync();
    }
}

public sealed class KeycloakProvisioningFixture : IAsyncLifetime
{
    public const string LdapHost = "127.0.0.1";
    public const string LdapGroupsDn = "OU=Groups,DC=egx,DC=local";
    private static readonly string BffSecret = $"s-{Guid.NewGuid():N}";
    private static readonly string BffExternalSecret = $"s-{Guid.NewGuid():N}";

    public static readonly IReadOnlyDictionary<string, string> TemplateValues = new Dictionary<string, string>
    {
        ["PLATFORM_DOMAIN"] = BffLoginFixture.PlatformDomain,
        ["BFF_CLIENT_SECRET"] = BffSecret,
        ["BFF_EXTERNAL_CLIENT_SECRET"] = BffExternalSecret,
        ["ELSA_STUDIO_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["EGX_DIRECTORY_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["EGX_MANAGE_USERS_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["EGX_KEYCLOAK_ADMIN_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["EGX_USER_STATUS_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["PLATFORM_INTERNAL_CLIENT_SECRET"] = $"s-{Guid.NewGuid():N}",
        ["LDAP_HOST"] = LdapHost,
        ["LDAP_BIND_DN"] = "CN=egx-kc-bind,OU=ServiceAccounts,DC=egx,DC=local",
        ["LDAP_BIND_CREDENTIAL"] = $"s-{Guid.NewGuid():N}",
        ["LDAP_USERS_DN"] = "OU=Users,DC=egx,DC=local",
        ["LDAP_GROUPS_DN"] = LdapGroupsDn,
        ["SMTP_HOST"] = "127.0.0.1",
        ["SMTP_USER"] = "no-reply",
        ["SMTP_PASSWORD"] = $"s-{Guid.NewGuid():N}",
    };

    public KeycloakRealm Realm { get; private set; } = null!;
    public WebApplicationFactory<Program> InternalFactory { get; private set; } = null!;
    public WebApplicationFactory<Program> ExternalFactory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (Exception ex)
        {
            var logs = await TryReadKeycloakLogsAsync();
            await DisposeAsync();
            throw new InvalidOperationException(
                $"KeycloakProvisioningFixture failed/timed out ({ex.GetType().Name}: {ex.Message}).\n{logs}", ex);
        }
    }

    private async Task InitializeCoreAsync()
    {
        await BffLoginFixture.SeedDatabaseAsync();
        var rendered = await KeycloakRealm.RenderAsync("realm.template.json", TemplateValues);
        Realm = await KeycloakRealm.ImportAsync(rendered);

        InternalFactory = BffLoginFixture.CreateApiFactory(Realm.Authority, new Dictionary<string, string?>
        {
            ["Auth:ClientId"] = KeycloakRealm.ClientId,
            ["Auth:ClientSecret"] = BffSecret,
            ["Auth:AdminClientSecret"] = TemplateValues["EGX_KEYCLOAK_ADMIN_CLIENT_SECRET"],
            ["Auth:ManageUsersClientSecret"] = TemplateValues["EGX_MANAGE_USERS_CLIENT_SECRET"],
            ["Keycloak:AdminClientSecret"] = TemplateValues["EGX_USER_STATUS_CLIENT_SECRET"],
            ["Platform:InternalClient:ClientSecret"] = TemplateValues["PLATFORM_INTERNAL_CLIENT_SECRET"],
        });

        ExternalFactory = BffLoginFixture.CreateApiFactory(Realm.Authority, new Dictionary<string, string?>
        {
            ["Auth:ClientId"] = KeycloakRealm.ExternalClientId,
            ["Auth:ClientSecret"] = BffExternalSecret,
            ["Auth:AdminClientSecret"] = TemplateValues["EGX_KEYCLOAK_ADMIN_CLIENT_SECRET"],
            ["Auth:ManageUsersClientSecret"] = TemplateValues["EGX_MANAGE_USERS_CLIENT_SECRET"],
            ["Keycloak:AdminClientSecret"] = TemplateValues["EGX_USER_STATUS_CLIENT_SECRET"],
            ["Platform:InternalClient:ClientSecret"] = TemplateValues["PLATFORM_INTERNAL_CLIENT_SECRET"],
        });
    }

    public HttpClient CreateInternalBrowser() => BffLoginFixture.CreateBrowser(InternalFactory, Realm.Authority);
    public HttpClient CreateExternalBrowser() => BffLoginFixture.CreateBrowser(ExternalFactory, Realm.Authority);

    public async Task DisposeAsync()
    {
        try
        {
            await DisposeCoreAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            // Keep teardown bounded so a hung container cannot stall the test runner.
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (ExternalFactory is not null)
            await ExternalFactory.DisposeAsync();
        if (InternalFactory is not null)
            await InternalFactory.DisposeAsync();
        if (Realm is not null)
            await Realm.DeleteAsync();
        NpgsqlConnection.ClearAllPools();
    }

    private static async Task<string> TryReadKeycloakLogsAsync()
    {
        try
        {
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new("docker", "compose logs --no-color --tail=40 keycloak")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
            };
            if (!process.Start())
                return "";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stdout = await process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = await process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            return $"--- keycloak logs ---\n{stdout}\n{stderr}\n--- end keycloak logs ---";
        }
        catch
        {
            return "";
        }
    }
}
