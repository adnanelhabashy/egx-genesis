using System.Net;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#239: the Record page's step history. Completion events only, in order; the
/// record's read permission and Partner scope decide before any event is read.</summary>
[Collection("Postgres")]
public sealed class RecordHistoryTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri HrOrigin = BffLoginFixture.HrOrigin;
    private const string SecondUsername = "sara.adel";
    private const string SecondPassword = "sara-dev-only";

    [Fact]
    public async Task Record_history_lists_steps_in_order()
    {
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actor = await SubOfAsync(KeycloakRealm.Username);
        var seed = await SeedHistoryAsync(actor);

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/history"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var entries = JsonDocument.Parse(json).RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(new[] { "Preparer", "Examiner", "Preparer", "Registrar" },
            entries.Select(entry => entry.GetProperty("step").GetString()));
        Assert.Equal("Return", entries[1].GetProperty("outcome").GetString());
        Assert.Equal("Fix the amount", entries[1].GetProperty("comment").GetString());
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("comment").ValueKind);
        Assert.Equal(actor.ToString(), entries[0].GetProperty("actor").GetString());
        Assert.Equal(TimeSpan.Zero, DateTimeOffset.Parse(entries[0].GetProperty("at").GetString()!).Offset);
        // The record's values never leave the History route.
        Assert.DoesNotContain("\"data\"", json);
        Assert.DoesNotContain("hidden", json);
    }

    [Fact]
    public async Task History_requires_read_access()
    {
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actor = await SubOfAsync(KeycloakRealm.Username);
        var seed = await SeedHistoryAsync(actor, grantRead: false);

        using var denied = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/history"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal("record_not_found",
            JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Another_partners_user_sees_no_history()
    {
        using var browser = await LoginAsync(SecondUsername, SecondPassword);
        var partnerUser = await SubOfAsync(SecondUsername);
        var hr = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var partnerId = Guid.NewGuid();
        await JoinPartnerAsync(hr, partnerId, partnerUser);
        try
        {
            // The record belongs to another Partner; the caller may read the Entity, so only the
            // RESTRICTIVE partner_scope policy keeps the record and its history out.
            var seed = await SeedHistoryAsync(partnerUser, partnerOwner: Guid.NewGuid());

            using var response = await browser.GetAsync(new Uri(HrOrigin,
                $"/api/records/{seed.Entity}/{seed.RecordId}/history"));

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("record_not_found",
                JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }
        finally
        {
            // The Partner membership would follow sara into every later HTTP test.
            await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", partnerUser);
            await ExecuteAsync("DELETE FROM access.partners WHERE id = $1", partnerId);
        }
    }

    [Fact]
    public async Task Steps_name_the_person_who_did_them()
    {
        using var host = await CreateDirectoryHostAsync();
        using var browser = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword, host);
        var actor = await SubOfAsync(KeycloakRealm.Username);
        var examiner = await fixture.Realm.GetUserIdAsync(SecondUsername);
        var unknown = Guid.NewGuid();
        var seed = await SeedHistoryAsync(actor, examiner: examiner, registrar: unknown);

        var names = await ActorNamesAsync(browser, seed);

        Assert.Equal(new[] { await NameOfAsync(host, actor), await NameOfAsync(host, examiner) }, names[..2]);
        // Somebody the directory no longer knows leaves the name out; the id stays.
        Assert.Null(names[3]);
    }

    [Fact]
    public async Task A_Partner_reads_only_its_own_name()
    {
        using var host = await CreateDirectoryHostAsync();
        using var browser = await LoginAsync(SecondUsername, SecondPassword, host);
        var partnerUser = await SubOfAsync(SecondUsername);
        var staff = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        var hr = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var partnerId = Guid.NewGuid();
        await JoinPartnerAsync(hr, partnerId, partnerUser);
        try
        {
            var seed = await SeedHistoryAsync(partnerUser, partnerOwner: partnerId, examiner: staff);

            var names = await ActorNamesAsync(browser, seed);

            Assert.Equal(await NameOfAsync(host, partnerUser), names[0]);
            Assert.Null(names[1]);
        }
        finally
        {
            await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", partnerUser);
            await ExecuteAsync("DELETE FROM access.partners WHERE id = $1", partnerId);
        }
    }

    private async Task<WebApplicationFactory<Program>> CreateDirectoryHostAsync()
    {
        await fixture.Realm.EnsureDirectoryClientAsync();
        return fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        });
    }

    private static async Task<string> NameOfAsync(WebApplicationFactory<Program> host, Guid userId)
    {
        var user = await host.Services.GetRequiredService<IDirectory>().FindUserByIdAsync(userId);
        Assert.False(string.IsNullOrEmpty(user?.Name));
        return user.Name;
    }

    private static async Task<string?[]> ActorNamesAsync(HttpClient browser, HistorySeed seed)
    {
        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/history"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("entries")
            .EnumerateArray().Select(entry => entry.GetProperty("actorName").GetString()).ToArray();
    }

    private sealed record HistorySeed(string Entity, Guid RecordId);

    // A record and four completed steps, with a claim event (no outcome) that must not count.
    private async Task<HistorySeed> SeedHistoryAsync(Guid actor, bool grantRead = true, Guid? partnerOwner = null,
        Guid? examiner = null, Guid? registrar = null)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var entity = "Hist" + suffix;
        var recordId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version, partner_owner_id)
            VALUES ($1, $2, $3, '{"note":"Filed","secret":"hidden"}'::jsonb, 1, 1, $4)
            """, recordId, hr, entity, partnerOwner is null ? DBNull.Value : partnerOwner.Value);

        // GetAsync checks the Entity's read permission and the Partner scope, never a Release.
        await access.GrantMembershipAsync(hr, actor, creator: false, reviewer: false);
        var role = "history-" + suffix;
        await access.DefineRoleAsync(hr, role);
        if (grantRead)
            await access.GrantPermissionAsync(hr, role, "read", entity);
        await access.GrantRoleToUserAsync(hr, role, actor);

        var steps = new (string Step, string Outcome, object Comment)[]
        {
            ("Preparer", "Submit", DBNull.Value),
            ("Examiner", "Return", "Fix the amount"),
            ("Preparer", "Resubmit", DBNull.Value),
            ("Registrar", "Register", DBNull.Value),
        };
        for (var index = 0; index < steps.Length; index++)
        {
            var stepActor = steps[index].Step switch
            {
                "Examiner" => examiner ?? actor,
                "Registrar" => registrar ?? actor,
                _ => actor,
            };
            var taskId = Guid.NewGuid();
            await ExecuteAsync(
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, name, state, workflow_instance_id, activity_id,
                     form_key, form_version, record_id, partner_owner_id)
                VALUES ($1, $2, $3, 'Completed', $4, 'activity-1', 'history-form', 1, $5, $6)
                """, taskId, hr, steps[index].Step, $"instance-{taskId:N}", recordId,
                partnerOwner is null ? DBNull.Value : partnerOwner.Value);
            await ExecuteAsync(
                """
                INSERT INTO workflows.human_task_events
                    (application_id, human_task_id, event, actor_id, outcome, comment, occurred_at)
                VALUES ($1, $2, 'completed', $3, $4, $5, now() - make_interval(mins => $6))
                """, hr, taskId, stepActor, steps[index].Outcome, steps[index].Comment,
                steps.Length - index);
            if (index == 0)
                await ExecuteAsync(
                    """
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id, occurred_at)
                    VALUES ($1, $2, 'claimed', $3, now() - interval '5 minutes')
                    """, hr, taskId, actor);
        }
        return new HistorySeed(entity, recordId);
    }

    private static async Task JoinPartnerAsync(Guid applicationId, Guid partnerId, Guid userId) =>
        await ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("access"), applicationId,
            userId, PartnerScope.ForPartner(partnerId), async conn =>
            {
                await using var partner = new NpgsqlCommand(
                    "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner')", conn);
                partner.Parameters.AddWithValue(partnerId);
                partner.Parameters.AddWithValue($"partner-{partnerId:N}");
                await partner.ExecuteNonQueryAsync();
                await using var member = new NpgsqlCommand(
                    "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)", conn);
                member.Parameters.AddWithValue(userId);
                member.Parameters.AddWithValue(partnerId);
                await member.ExecuteNonQueryAsync();
                return 0;
            });

    private async Task<HttpClient> LoginAsync(string username, string password,
        WebApplicationFactory<Program>? host = null)
    {
        var browser = host is null ? fixture.CreateBrowser() : fixture.CreateBrowser(host);
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(HrOrigin, "/bff/login"), username, password);
        Assert.True(login.LoggedIn);
        return browser;
    }

    private static async Task<Guid> SubOfAsync(string username) => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, username));

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
