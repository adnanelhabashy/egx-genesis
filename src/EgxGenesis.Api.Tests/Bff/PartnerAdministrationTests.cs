using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #242 (ADR-0041): a Partner Administrator invites, grants, revokes, removes and
/// confirms only their own Partner's users; design-time roles and other Partners are refused.
/// The 90-day review suspends unconfirmed accounts and the Admin can re-enable any Partner
/// account. Every change is audited. In the Postgres collection: the shared Partner tables.
/// </summary>
[Collection("Postgres")]
public sealed class PartnerAdministrationTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    // The Partner Administrator is amira.hassan; sara.adel holds the platform-wide Admin group.
    private static readonly string PartnerUsername = KeycloakRealm.Username;
    private static readonly string PartnerPassword = KeycloakRealm.UserPassword;

    [Fact]
    public async Task Remove_foreign_partner_user_is_404_and_keycloak_unchanged()
    {
        using var browser = fixture.CreateBrowser();
        var foreign = await fixture.Realm.GetUserIdAsync("sara.adel");
        var partnerA = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerA, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        await SeedPartnerUserAsync(await SeedPartnerAsync(), foreign);
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);

        using var response = await SendAsync(browser, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/partners/{partnerA}/users/{foreign}"), new { });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(await fixture.Realm.UserEnabledAsync("sara.adel"));
        await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", foreign);
    }

    [Theory]
    [InlineData("creator")]
    [InlineData("reviewer")]
    [InlineData("Admin")]
    public async Task Administrator_cannot_grant_a_design_time_role(string role)
    {
        using var browser = fixture.CreateBrowser();
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        var target = await fixture.Realm.InviteUserAsync(NewEmail());
        await SeedPartnerUserAsync(partnerId, target);
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);

        using var response = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users/{target}/roles"),
            new { grant = new[] { role }, revoke = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("design_time_role", await response.Content.ReadAsStringAsync());
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.role_grants WHERE grantee_type = 'user' AND grantee = $1",
            target.ToString()));
    }

    [Fact]
    public async Task Partner_admin_cannot_grant_internal_role()
    {
        using var browser = fixture.CreateBrowser();
        var actor = await fixture.Realm.GetUserIdAsync(PartnerUsername);
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, actor);
        var target = await fixture.Realm.InviteUserAsync(NewEmail());
        await SeedPartnerUserAsync(partnerId, target);
        var applicationId = await ScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'hr'");
        await ExecuteAsync(
            """
            INSERT INTO access.application_roles (application_id, role_name, partner_role)
            VALUES ($1, 'Examiner', false), ($1, 'Preparer', true)
            ON CONFLICT (application_id, role_name) DO UPDATE SET partner_role = EXCLUDED.partner_role
            """, applicationId);
        await ExecuteAsync(
            """
            INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
            VALUES ($1, $2, false, false) ON CONFLICT DO NOTHING
            """, applicationId, target);
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);
        var roles = new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users/{target}/roles");

        using (var granted = await SendAsync(browser, HttpMethod.Put, roles,
                   new { grant = new[] { "Examiner" }, revoke = Array.Empty<string>() }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, granted.StatusCode);
            Assert.Contains("not_partner_role", await granted.Content.ReadAsStringAsync());
        }
        using (var revoked = await SendAsync(browser, HttpMethod.Put, roles,
                   new { grant = Array.Empty<string>(), revoke = new[] { "Examiner" } }))
            Assert.Equal(HttpStatusCode.BadRequest, revoked.StatusCode);
        using (var unknown = await SendAsync(browser, HttpMethod.Put, roles,
                   new { grant = new[] { "NotARole" }, revoke = Array.Empty<string>() }))
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM access.role_grants
            WHERE application_id = $1 AND grantee_type = 'user' AND grantee = $2
            """, applicationId, target.ToString()));

        using var partnerRole = await SendAsync(browser, HttpMethod.Put, roles,
            new { grant = new[] { "Preparer" }, revoke = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.NoContent, partnerRole.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM access.role_grants
            WHERE application_id = $1 AND role_name = 'Preparer'
              AND grantee_type = 'user' AND grantee = $2
            """, applicationId, target.ToString()));
    }

    [Fact]
    public async Task Remove_platform_admin_is_refused()
    {
        using var browser = fixture.CreateBrowser();
        var platformAdmin = await fixture.Realm.GetUserIdAsync(AdminUsername);
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        await SeedPartnerUserAsync(partnerId, platformAdmin);
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);

        using var response = await SendAsync(browser, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users/{platformAdmin}"), new { });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("platform_admin", await response.Content.ReadAsStringAsync());
        Assert.True(await fixture.Realm.UserEnabledAsync(AdminUsername));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.partner_users WHERE partner_id = $1 AND user_id = $2",
            partnerId, platformAdmin));
        await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", platformAdmin);
    }

    [Fact]
    public async Task Review_confirm_foreign_partner_is_404()
    {
        using var browser = fixture.CreateBrowser();
        var partnerA = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerA, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        var partnerB = await SeedPartnerAsync();
        var period = new DateOnly(2026, 10, 1);
        await ExecuteAsync(
            "INSERT INTO access.access_reviews (partner_id, period_start, due_at) VALUES ($1, $2, $3)",
            partnerB, period, new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc));
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);

        using var response = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/partners/{partnerA}/access-reviews/{period:yyyy-MM-dd}/confirm"),
            new { });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.access_reviews WHERE partner_id = $1 AND confirmed_at IS NOT NULL",
            partnerB));
    }

    [Fact]
    public async Task New_partner_confirms_first_access_review_at_once()
    {
        using var adminBrowser = fixture.CreateBrowser();
        await LoginAsync(adminBrowser, PlatformOrigin, AdminUsername, AdminPassword);
        using var created = await SendAsync(adminBrowser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/partners"),
            new { name = $"Clearing Co {Guid.NewGuid():N}"[..24], administratorEmail = NewEmail() });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var partnerId = body.GetProperty("id").GetGuid();
        var administrator = body.GetProperty("administrator").GetProperty("id").GetGuid();
        await SeedPartnerAdministratorAsync(partnerId, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);

        using var opened = await SendAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/access-reviews/{today:yyyy-MM-dd}"), null);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        using var review = JsonDocument.Parse(await opened.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, review.RootElement.GetProperty("confirmedAt").ValueKind);
        Assert.Equal(today.AddDays(90).ToString("yyyy-MM-dd"),
            DateOnly.FromDateTime(review.RootElement.GetProperty("dueAt").GetDateTime()).ToString("yyyy-MM-dd"));

        using var confirmed = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/access-reviews/{today:yyyy-MM-dd}/confirm"), new { });
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);

        using var users = await SendAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users"), null);
        Assert.Equal(HttpStatusCode.OK, users.StatusCode);
        var items = JsonDocument.Parse(await users.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items");
        Assert.Contains(items.EnumerateArray(), item => item.GetProperty("id").GetGuid() == administrator
            && item.GetProperty("lastConfirmedAt").ValueKind == JsonValueKind.String);

        // Running the hourly job and confirming again never opens or confirms a second review.
        var job = new AccessReviewJob(
            fixture.Factory.Services.GetRequiredService<IPartnerAdministration>(),
            new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<AccessReviewJob>.Instance);
        await job.RunAsync(default);
        using var again = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/access-reviews/{today:yyyy-MM-dd}/confirm"), new { });
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.access_reviews WHERE partner_id = $1 AND confirmed_at IS NOT NULL",
            partnerId));

        // A period that was never opened is still refused.
        var unopened = today.AddDays(1);
        using var missing = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/access-reviews/{unopened:yyyy-MM-dd}/confirm"), new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.access_reviews WHERE partner_id = $1 AND period_start = $2",
            partnerId, unopened));
    }

    [Fact]
    public async Task Invitee_sets_password_and_factor()
    {
        using var browser = fixture.CreateBrowser();
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);
        var email = NewEmail();

        using var response = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users"), new { email });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(email, body.GetProperty("email").GetString());
        Assert.Empty(body.GetProperty("roles").EnumerateArray());

        // The email asks for a password and a second factor: Keycloak gates the new account on
        // both required actions, so no credential exists until the invitee completes them.
        // (Realm SMTP is #222; the actions are the security-relevant state the email carries.)
        var invited = await fixture.Realm.FindUserAsync(email);
        Assert.NotNull(invited);
        Assert.True(invited.Enabled);
        Assert.Contains("UPDATE_PASSWORD", invited.RequiredActions);
        Assert.Contains("CONFIGURE_TOTP", invited.RequiredActions);
        Assert.Equal(body.GetProperty("id").GetGuid(), invited.Id);
        Assert.Equal([partnerId.ToString()], invited.Attributes["partner_id"]);

        using var list = await SendAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users"), null);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains(email,
            await list.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invite_duplicate_email_is_409()
    {
        using var browser = fixture.CreateBrowser();
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, await fixture.Realm.GetUserIdAsync(PartnerUsername));
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);
        var email = NewEmail();
        var endpoint = new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users");

        using (var first = await SendAsync(browser, HttpMethod.Post, endpoint, new { email }))
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var second = await SendAsync(browser, HttpMethod.Post, endpoint, new { email });

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("email_exists", await second.Content.ReadAsStringAsync());
        Assert.NotNull(await fixture.Realm.FindUserAsync(email));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'partner.user_invited' AND details->>'email' = $1",
            email));
    }

    [Fact]
    public async Task Unconfirmed_suspended()
    {
        var partnerId = await SeedPartnerAsync();
        var email = NewEmail();
        var target = await fixture.Realm.InviteUserAsync(email);
        await SeedPartnerUserAsync(partnerId, target);
        var period = new DateOnly(2026, 1, 1);
        var dueAt = DateTime.UtcNow.AddDays(-1);
        await ExecuteAsync(
            "INSERT INTO access.access_reviews (partner_id, period_start, due_at) VALUES ($1, $2, $3)",
            partnerId, period, dueAt);

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var job = new AccessReviewJob(
            fixture.Factory.Services.GetRequiredService<IPartnerAdministration>(), clock,
            NullLogger<AccessReviewJob>.Instance);
        await job.RunAsync(default);

        Assert.False(await fixture.Realm.UserEnabledAsync(email));
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'partner.user_suspended' AND details->>'user' = $1
            """, target.ToString()));
    }

    [Fact]
    public async Task Admin_reactivates_suspended_user()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var partnerId = await SeedPartnerAsync();
        var email = NewEmail();
        var target = await fixture.Realm.InviteUserAsync(email);
        await SeedPartnerUserAsync(partnerId, target);
        await fixture.Realm.SetEnabledAsync(email, false);
        var disable = new Uri(PlatformOrigin, $"/api/admin/partners/{partnerId}/users/{target}/disable");
        var enable = new Uri(PlatformOrigin, $"/api/admin/partners/{partnerId}/users/{target}/enable");

        using (var disabled = await SendAsync(browser, HttpMethod.Post, disable,
                   new { reason = "Left the exchange" }))
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.False(await fixture.Realm.UserEnabledAsync(email));

        using var enabled = await SendAsync(browser, HttpMethod.Post, enable,
            new { reason = "Returned to the exchange" });
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.True(await fixture.Realm.UserEnabledAsync(email));

        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'partner.user_enabled' AND details->>'user' = $1
              AND details->>'reason' = 'Returned to the exchange'
            """, target.ToString()));
        using var unknown = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/admin/partners/{partnerId}/users/{Guid.NewGuid()}/enable"),
            new { reason = "Unknown" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Review_reminder_sent_before_due()
    {
        var partnerId = await SeedPartnerAsync();
        var administrator = await fixture.Realm.GetUserIdAsync(PartnerUsername);
        await SeedPartnerAdministratorAsync(partnerId, administrator);
        var period = new DateOnly(2026, 1, 1);
        await ExecuteAsync(
            "INSERT INTO access.access_reviews (partner_id, period_start, due_at) VALUES ($1, $2, $3)",
            partnerId, period, DateTime.UtcNow.AddDays(10));

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var job = new AccessReviewJob(
            fixture.Factory.Services.GetRequiredService<IPartnerAdministration>(), clock,
            NullLogger<AccessReviewJob>.Instance);
        await job.RunAsync(default);
        await job.RunAsync(default);

        var reviewId = await ScalarAsync<Guid>(
            "SELECT id FROM access.access_reviews WHERE partner_id = $1 AND period_start = $2",
            partnerId, period);
        var link = $"/admin/partners/{partnerId}";
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.outbox_messages
            WHERE kind = 'access_review.reminder' AND dedup_key = $1
            """, $"access-review:{reviewId}:14"));
        Assert.Equal(0L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.outbox_messages
            WHERE kind = 'access_review.reminder' AND payload->>'link' = $1 AND dedup_key LIKE '%:3'
            """, link));
        var payload = await ScalarAsync<string>(
            "SELECT payload::text FROM audit.outbox_messages WHERE payload->>'link' = $1", link);
        Assert.Contains(administrator.ToString(), payload, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(EgxGenesis.Modules.Audit.NotificationTemplates.Render(
            "access_review.reminder", "ar", new Dictionary<string, string>())));
    }

    [Fact]
    public async Task Partner_create_is_audited()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var marker = await AuditSeqMarkerAsync();
        var email = NewEmail();
        var name = $"Clearing Co {Guid.NewGuid():N}"[..24];

        using var created = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/partners"), new { name, administratorEmail = email });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var partnerId = body.GetProperty("id").GetGuid();
        var administrator = body.GetProperty("administrator").GetProperty("id").GetGuid();
        Assert.Equal(email, body.GetProperty("administrator").GetProperty("email").GetString());
        Assert.Equal(name, body.GetProperty("name").GetString());

        Assert.NotNull(await fixture.Realm.FindUserAsync(email));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM access.partner_administrators WHERE partner_id = $1 AND user_id = $2",
            partnerId, administrator));

        var rows = await AuditAfterAsync(marker, "partner.created");
        var row = Assert.Single(rows);
        Assert.Equal((await fixture.Realm.GetUserIdAsync(AdminUsername)).ToString(), row.Actor);
        using var details = JsonDocument.Parse(row.Details);
        Assert.Equal(partnerId.ToString(), details.RootElement.GetProperty("partner").GetString());
        Assert.Equal(email, details.RootElement.GetProperty("email").GetString());

        using var list = await SendAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, "/api/admin/partners"), null);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var items = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement
            .GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("id").GetGuid() == partnerId
            && item.GetProperty("administratorEmail").GetString() == email);

        using var duplicate = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/partners"), new { name = "Duplicate", administratorEmail = email });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Fact]
    public async Task Audit_rows_tell_who()
    {
        using var browser = fixture.CreateBrowser();
        var actor = await fixture.Realm.GetUserIdAsync(PartnerUsername);
        var partnerId = await SeedPartnerAsync();
        await SeedPartnerAdministratorAsync(partnerId, actor);
        var email = NewEmail();
        var target = await fixture.Realm.InviteUserAsync(email);
        await SeedPartnerUserAsync(partnerId, target);
        var applicationId = await ScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'hr'");
        await ExecuteAsync(
            """
            INSERT INTO access.application_roles (application_id, role_name, partner_role)
            VALUES ($1, 'PartnerClerk', true)
            ON CONFLICT (application_id, role_name) DO UPDATE SET partner_role = true
            """, applicationId);
        await ExecuteAsync(
            """
            INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
            VALUES ($1, $2, false, false) ON CONFLICT DO NOTHING
            """, applicationId, target);
        await LoginAsync(browser, PlatformOrigin, PartnerUsername, PartnerPassword);
        var roles = new Uri(PlatformOrigin, $"/api/partners/{partnerId}/users/{target}/roles");
        var marker = await AuditSeqMarkerAsync();

        using (var granted = await SendAsync(browser, HttpMethod.Put, roles,
                   new { grant = new[] { "PartnerClerk" }, revoke = Array.Empty<string>() }))
            Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM access.role_grants
            WHERE application_id = $1 AND role_name = 'PartnerClerk'
              AND grantee_type = 'user' AND grantee = $2
            """, applicationId, target.ToString()));
        var row = Assert.Single(await AuditAfterAsync(marker, "role.granted"));
        Assert.Equal(actor.ToString(), row.Actor);
        using (var details = JsonDocument.Parse(row.Details))
        {
            Assert.Equal(partnerId.ToString(), details.RootElement.GetProperty("partner").GetString());
            Assert.Equal(target.ToString(), details.RootElement.GetProperty("user").GetString());
            Assert.Equal("PartnerClerk", details.RootElement.GetProperty("role").GetString());
        }

        using var revoked = await SendAsync(browser, HttpMethod.Put, roles,
            new { grant = Array.Empty<string>(), revoke = new[] { "PartnerClerk" } });
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM access.role_grants
            WHERE application_id = $1 AND role_name = 'PartnerClerk'
              AND grantee_type = 'user' AND grantee = $2
            """, applicationId, target.ToString()));
        Assert.Single(await AuditAfterAsync(marker, "role.revoked"));
    }

    [Fact]
    public async Task Mfa_reconcile_backfills_old_users_and_is_idempotent()
    {
        var partnerId = await SeedPartnerAsync();
        var username = $"old.{Guid.NewGuid():N}"[..20];
        var email = $"{username}@egx.test";
        var userId = await fixture.Realm.CreateUserAsync(username, "Old Partner", $"pw-{Guid.NewGuid():N}",
            new Dictionary<string, string> { ["department"] = "Old Department" },
            requiredActions: ["CONFIGURE_TOTP"]);
        await fixture.Realm.SetUserEnabledAsync(userId, false);
        await SeedPartnerUserAsync(partnerId, userId);

        var before = await fixture.Realm.FindUserAsync(email);
        Assert.NotNull(before);
        Assert.False(before!.Attributes.ContainsKey("partner_id"));
        Assert.Equal(["Old Department"], before.Attributes["department"]);
        Assert.False(before.Enabled);
        Assert.Contains("CONFIGURE_TOTP", before.RequiredActions);

        var updatesBefore = await fixture.Realm.UserUpdateEventsAsync(userId);
        var job = new AccessReviewJob(
            fixture.Factory.Services.GetRequiredService<IPartnerAdministration>(),
            new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<AccessReviewJob>.Instance);
        await job.RunAsync(default);

        var after = await fixture.Realm.FindUserAsync(email);
        Assert.NotNull(after);
        Assert.Equal([partnerId.ToString()], after!.Attributes["partner_id"]);
        Assert.Equal(["Old Department"], after.Attributes["department"]);
        Assert.False(after.Enabled);
        Assert.Contains("CONFIGURE_TOTP", after.RequiredActions);
        Assert.Equal(username, after.Username);
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'partner.mfa_enforced' AND actor = 'system'
              AND details->>'partner' = $1 AND details->>'user' = $2
            """, partnerId.ToString(), userId.ToString()));
        var updatesAfterFirst = await fixture.Realm.UserUpdateEventsAsync(userId);
        Assert.True(updatesAfterFirst > updatesBefore,
            $"Expected an admin UPDATE event for {userId} (before {updatesBefore}, after {updatesAfterFirst}).");

        await job.RunAsync(default);

        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'partner.mfa_enforced' AND actor = 'system'
              AND details->>'partner' = $1 AND details->>'user' = $2
            """, partnerId.ToString(), userId.ToString()));
        Assert.Equal(updatesAfterFirst, await fixture.Realm.UserUpdateEventsAsync(userId));
    }

    [Fact]
    public async Task Mfa_reconcile_continues_past_a_failing_user()
    {
        var partnerId = await SeedPartnerAsync();
        var failing = await CreateOldUserAsync();
        var healthy = await CreateOldUserAsync();
        await SeedPartnerUserAsync(partnerId, failing.Id);
        await SeedPartnerUserAsync(partnerId, healthy.Id);

        var inner = fixture.Factory.Services.GetRequiredService<IKeycloakUsers>();
        var logs = new CapturedLogs();
        using var host = fixture.CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                services.RemoveAll<IKeycloakUsers>();
                services.AddSingleton<IKeycloakUsers>(new FailingKeycloakUsers(inner, failing.Id));
            }));

        await host.Services.GetRequiredService<IPartnerAdministration>().ReconcilePartnerMfaAsync();

        var healthyUser = await fixture.Realm.FindUserAsync(healthy.Email);
        Assert.NotNull(healthyUser);
        Assert.Equal([partnerId.ToString()], healthyUser!.Attributes["partner_id"]);
        var failingUser = await fixture.Realm.FindUserAsync(failing.Email);
        Assert.NotNull(failingUser);
        Assert.False(failingUser!.Attributes.ContainsKey("partner_id"));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'partner.mfa_enforced' AND details->>'user' = $1",
            healthy.Id.ToString()));
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'partner.mfa_enforced' AND details->>'user' = $1",
            failing.Id.ToString()));
        Assert.Contains(logs.Snapshot(), entry => entry.Level == LogLevel.Error
            && entry.Message.Contains(failing.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mfa_reconcile_failure_does_not_stop_overdue_suspension()
    {
        var partnerId = await SeedPartnerAsync();
        var email = NewEmail();
        var target = await fixture.Realm.InviteUserAsync(email);
        await SeedPartnerUserAsync(partnerId, target);
        var period = new DateOnly(2026, 1, 1);
        await ExecuteAsync(
            "INSERT INTO access.access_reviews (partner_id, period_start, due_at) VALUES ($1, $2, $3)",
            partnerId, period, DateTime.UtcNow.AddDays(-1));

        var decorator = new ThrowingReconcileAdministration(
            fixture.Factory.Services.GetRequiredService<IPartnerAdministration>());
        var job = new AccessReviewJob(decorator, new FakeTimeProvider(DateTimeOffset.UtcNow),
            NullLogger<AccessReviewJob>.Instance);
        await job.RunAsync(default);

        Assert.True(decorator.ReconcileCalled);
        Assert.False(await fixture.Realm.UserEnabledAsync(email));
        Assert.Equal(1L, await ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'partner.user_suspended' AND details->>'user' = $1
            """, target.ToString()));
    }

    private async Task<(Guid Id, string Email)> CreateOldUserAsync()
    {
        var username = $"old.{Guid.NewGuid():N}"[..20];
        var id = await fixture.Realm.CreateUserAsync(username, "Old User");
        return (id, $"{username}@egx.test");
    }

    private static string NewEmail() => $"invitee-{Guid.NewGuid():N}@egx.test";

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    // Cookie-authenticated writes carry the antiforgery pair, like every API call (#185).
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;

        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<Guid> SeedPartnerAsync()
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)",
            id, $"partner-{id:N}", "Partner");
        return id;
    }

    private static Task SeedPartnerAdministratorAsync(Guid partnerId, Guid userId) =>
        ExecuteAsync(
            """
            INSERT INTO access.partner_administrators (partner_id, user_id) VALUES ($1, $2)
            ON CONFLICT DO NOTHING
            """, partnerId, userId);

    private static Task SeedPartnerUserAsync(Guid partnerId, Guid userId) =>
        ExecuteAsync(
            """
            INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)
            ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id
            """, userId, partnerId);

    private static async Task<long> AuditSeqMarkerAsync() =>
        await ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    private sealed record AuditRow(string EventType, string Actor, string Details);

    private static async Task<List<AuditRow>> AuditAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details::text FROM audit.audit_records
            WHERE seq > $1 AND event_type = $2 ORDER BY seq
            """, conn);
        cmd.Parameters.AddWithValue(marker);
        cmd.Parameters.AddWithValue(eventType);
        var rows = new List<AuditRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new AuditRow(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rows;
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed class FailingKeycloakUsers(IKeycloakUsers inner, Guid failingUserId) : IKeycloakUsers
    {
        public Task<KeycloakIdentity?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) =>
            inner.FindByEmailAsync(email, cancellationToken);

        public Task<KeycloakIdentity> InviteAsync(string email, Guid partnerId,
            CancellationToken cancellationToken = default) => inner.InviteAsync(email, partnerId, cancellationToken);

        public Task<bool> IsEnabledAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.IsEnabledAsync(userId, cancellationToken);

        public Task SetEnabledAsync(Guid userId, bool enabled, CancellationToken cancellationToken = default) =>
            inner.SetEnabledAsync(userId, enabled, cancellationToken);

        public Task EndSessionsAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.EndSessionsAsync(userId, cancellationToken);

        public Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.IsPlatformAdminAsync(userId, cancellationToken);

        public Task<string?> EmailAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.EmailAsync(userId, cancellationToken);

        public Task<PartnerMfaResult> EnsurePartnerIdAsync(Guid userId, Guid partnerId,
            CancellationToken cancellationToken = default) =>
            userId == failingUserId
                ? throw new KeycloakAdminException("simulated Keycloak failure")
                : inner.EnsurePartnerIdAsync(userId, partnerId, cancellationToken);
    }

    private sealed class ThrowingReconcileAdministration(IPartnerAdministration inner) : IPartnerAdministration
    {
        public bool ReconcileCalled { get; private set; }

        public Task<PartnerCreation> CreatePartnerAsync(string name, string administratorEmail, Guid actorId,
            CancellationToken cancellationToken = default) =>
            inner.CreatePartnerAsync(name, administratorEmail, actorId, cancellationToken);

        public Task<PartnerUser?> InviteAsync(Guid partnerId, Guid actorId, string email,
            CancellationToken cancellationToken = default) =>
            inner.InviteAsync(partnerId, actorId, email, cancellationToken);

        public Task<bool> GrantRolesAsync(Guid partnerId, Guid actorId, Guid userId,
            IReadOnlyCollection<string> grant, IReadOnlyCollection<string> revoke,
            CancellationToken cancellationToken = default) =>
            inner.GrantRolesAsync(partnerId, actorId, userId, grant, revoke, cancellationToken);

        public Task<bool> RemoveAsync(Guid partnerId, Guid actorId, Guid userId,
            CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(partnerId, actorId, userId, cancellationToken);

        public Task<bool> SetEnabledAsync(Guid partnerId, Guid actorId, Guid userId, bool enabled, string reason,
            CancellationToken cancellationToken = default) =>
            inner.SetEnabledAsync(partnerId, actorId, userId, enabled, reason, cancellationToken);

        public Task<AccessReview?> GetReviewAsync(Guid partnerId, DateOnly periodStart,
            CancellationToken cancellationToken = default) =>
            inner.GetReviewAsync(partnerId, periodStart, cancellationToken);

        public Task<bool> ConfirmReviewAsync(Guid partnerId, Guid actorId, DateOnly periodStart,
            CancellationToken cancellationToken = default) =>
            inner.ConfirmReviewAsync(partnerId, actorId, periodStart, cancellationToken);

        public Task<int> RunDueReviewsAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
            inner.RunDueReviewsAsync(nowUtc, cancellationToken);

        public Task ReconcilePartnerMfaAsync(CancellationToken cancellationToken = default)
        {
            ReconcileCalled = true;
            throw new InvalidOperationException("simulated reconcile failure");
        }

        public Task<IReadOnlyList<PartnerSummary>> ListPartnersAsync(CancellationToken cancellationToken = default) =>
            inner.ListPartnersAsync(cancellationToken);

        public Task<IReadOnlyList<PartnerUserInfo>> ListUsersAsync(Guid partnerId, Guid actorId,
            CancellationToken cancellationToken = default) =>
            inner.ListUsersAsync(partnerId, actorId, cancellationToken);

        public Task<bool> IsAdministratorAsync(Guid partnerId, Guid actorId,
            CancellationToken cancellationToken = default) =>
            inner.IsAdministratorAsync(partnerId, actorId, cancellationToken);

        public Task<bool> IsPartnerUserAsync(Guid partnerId, Guid userId,
            CancellationToken cancellationToken = default) =>
            inner.IsPartnerUserAsync(partnerId, userId, cancellationToken);

        public Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken cancellationToken = default) =>
            inner.IsPlatformAdminAsync(userId, cancellationToken);
    }

    private sealed record CapturedLog(string Category, LogLevel Level, string Message);

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> entries = new();

        public IReadOnlyList<CapturedLog> Snapshot() => entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, entries);

        public void Dispose() { }

        private sealed class Capture(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception)));
        }
    }
}
