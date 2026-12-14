using System.Net;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #76 (ADR-0027): the realm's browser flow gives a Partner User a second factor and
/// refuses EGX staff on the internet path; brute-force detection locks an account after five
/// failures. Each test imports its own disposable realm, so the shared fixture's realm keeps
/// an uninterrupted sign-in for every other suite.
/// </summary>
[Collection("Postgres")]
public sealed class ExternalMfaTests
{
    private const string BrowserFlow = "browser-partner-mfa";

    [Fact]
    public async Task Partner_needs_second_factor()
    {
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();

            var representation = await realm.RealmAsync();
            Assert.Equal(BrowserFlow, representation.GetProperty("browserFlow").GetString());

            var executions = await realm.FlowExecutionsAsync(BrowserFlow);
            var otp = Assert.Single(executions, execution => execution.ProviderId == "auth-otp-form");
            Assert.Equal("REQUIRED", otp.Requirement);
            Assert.Equal(2, otp.Level);

            // The OTP form runs only inside the conditional subflow, on a Partner User's attribute.
            var gate = Assert.Single(executions,
                execution => execution.DisplayName == "browser-partner-mfa otp");
            Assert.Equal("CONDITIONAL", gate.Requirement);
            var condition = Assert.Single(executions,
                execution => execution.ProviderId == "conditional-user-attribute");
            Assert.Equal("REQUIRED", condition.Requirement);
            Assert.Equal(2, condition.Level);
            Assert.NotNull(condition.ConfigurationId);
            var config = await realm.ExecutionConfigAsync(condition.ConfigurationId!);
            Assert.Equal("partner_id", config["attribute_name"]);
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Staff_refused_on_gateway()
    {
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();

            var executions = await realm.FlowExecutionsAsync(BrowserFlow);
            var deny = Assert.Single(executions, execution => execution.ProviderId == "deny-access-authenticator");
            Assert.Equal("REQUIRED", deny.Requirement);
            Assert.Equal(2, deny.Level);
            var gate = Assert.Single(executions, execution => execution.DisplayName == "browser-partner-mfa staff");
            Assert.Equal("CONDITIONAL", gate.Requirement);

            // Keycloak 26 has no group condition, so the condition matches the realm role the
            // directory sync maps the /egx-admins group to (#222); the role exists in the realm.
            var condition = Assert.Single(executions, execution => execution.ProviderId == "conditional-user-role");
            var config = await realm.ExecutionConfigAsync(condition.ConfigurationId!);
            Assert.Equal("egx-admins", config["condUserRole"]);
            Assert.False(bool.Parse(config["negate"]));

            // The group the directory sync fills maps onto that role, so the condition matches the
            // staff it must refuse. The dev realm itself assigns it to nobody: the same realm
            // serves internal sign-in, which staff keep (#85, #222).
            await realm.GrantGroupRealmRoleAsync("egx-admins", "egx-admins");
            Assert.Contains("egx-admins", await realm.GroupRealmRolesAsync("egx-admins"));
            Assert.Contains("egx-admins", await realm.UserGroupNamesAsync("sara.adel"));
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }

    [Fact]
    public async Task Lockout_after_failures()
    {
        var realm = new KeycloakRealm();
        try
        {
            await realm.InitializeAsync();
            var representation = await realm.RealmAsync();
            Assert.True(representation.GetProperty("bruteForceProtected").GetBoolean());
            Assert.True(representation.GetProperty("permanentLockout").GetBoolean());
            Assert.Equal(5, representation.GetProperty("failureFactor").GetInt32());

            // Direct grants are a test-only way to attempt a password login repeatedly.
            await realm.ConfigureStudioClientAsync([new Uri("https://127.0.0.1")]);
            Assert.True(await realm.UserEnabledAsync(KeycloakRealm.Username));
            await realm.FailLoginsAsync(KeycloakRealm.Username, 5);

            // The lockout is real: the correct password is refused, and Keycloak holds the
            // account permanently locked (permanentLockout) without disabling the directory user.
            var counter = await realm.BruteForceStatusAsync(KeycloakRealm.Username);
            Assert.True(counter.GetProperty("disabled").GetBoolean(), "Keycloak did not lock the account");
            Assert.NotEqual(HttpStatusCode.OK,
                await realm.PasswordLoginStatusAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword));
        }
        finally
        {
            await realm.DeleteAsync();
        }
    }
}
