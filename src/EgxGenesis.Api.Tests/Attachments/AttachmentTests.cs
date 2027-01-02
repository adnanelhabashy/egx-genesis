using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Attachments;

/// <summary>
/// Issue #79 over HTTP (ADR-0028): uploads are type-checked from the bytes, quarantined,
/// scanned by the worker seam, and unopenable until Clean. Downloads honour the record's
/// field and Partner permissions; another Application's row is invisible through RLS.
/// </summary>
[Collection("Postgres")]
public sealed class AttachmentTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string PartnerAUsername = KeycloakRealm.Username; // amira.hassan
    private const string PartnerAPassword = KeycloakRealm.UserPassword;
    private const string PartnerBUsername = "ahmed.mahmoud";
    private const string PartnerBPassword = "ahmed-dev-only";

    [Fact]
    public async Task Pending_file_is_404_until_clean()
    {
        using var seed = await SeedAsync();
        fixture.Scanner.HoldNextScan();
        Guid id;
        try
        {
            id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
            Assert.Equal(HttpStatusCode.NotFound,
                (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);
        }
        finally
        {
            // The worker is waiting inside the scan; release it however the assertions end.
            fixture.Scanner.Release(AttachmentScanVerdict.Clean);
        }

        await BffLoginFixture.WaitUntilDownloadStatusAsync(seed.Amira, id, HttpStatusCode.OK);

        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Pdf(), await download.Content.ReadAsByteArrayAsync());

        // partner_owner_id and uploaded_by came from the server, not the multipart body.
        var stored = await AdminQuerySingleAsync(
            "SELECT uploaded_by::text || ',' || coalesce(partner_owner_id::text, '') FROM records.attachments WHERE id = $1",
            id);
        Assert.Equal($"{seed.AmiraSub},{seed.PartnerA}", stored);
    }

    [Fact]
    public async Task Infected_is_never_served()
    {
        using var seed = await SeedAsync();
        fixture.Scanner.NextVerdict = AttachmentScanVerdict.Infected;
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());

        await WaitUntilStateAsync(seed.Amira, id, "Infected");
        Assert.Equal(HttpStatusCode.NotFound, (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);
        // The state never flips to Clean on a later tick.
        await Task.Delay(250);
        await WaitUntilStateAsync(seed.Amira, id, "Infected");
        Assert.Equal(HttpStatusCode.NotFound, (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);
    }

    [Fact]
    public async Task Failed_verdict_is_never_clean()
    {
        using var seed = await SeedAsync();
        fixture.Scanner.NextVerdict = AttachmentScanVerdict.Failed;
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());

        await WaitUntilStateAsync(seed.Amira, id, "Failed");
        Assert.Equal(HttpStatusCode.NotFound, (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);
    }

    [Fact]
    public async Task Foreign_partner_is_404()
    {
        using var seed = await SeedAsync();
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await WaitUntilStateAsync(seed.Amira, id, "Clean");

        // Another Partner of the same Application cannot see it.
        Assert.Equal(HttpStatusCode.NotFound, (await seed.Ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);

        // Another Application cannot see it either: the row-level policy, not a filter.
        var procurement = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'procurement'");
        var attachments = fixture.Factory.Services.GetRequiredService<IAttachments>();
        var foreign = await attachments.DownloadAsync(procurement, seed.AdminSub, [], id);
        Assert.Equal(AttachmentOutcome.NotFound, foreign.Outcome);
    }

    [Fact]
    public async Task Headers()
    {
        using var seed = await SeedAsync();
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await WaitUntilStateAsync(seed.Amira, id, "Clean");

        using var response = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The stored type came from the bytes, never from the .pdf name or the declared type.
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment; filename*=UTF-8''disclosure.pdf",
            response.Content.Headers.ContentDisposition?.ToString());
        Assert.Contains("nosniff", response.Headers.GetValues("X-Content-Type-Options"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
    }

    [Fact]
    public async Task Upload_without_write_permission_is_403()
    {
        using var seed = await SeedAsync();
        // The reader may read the record and its amount, but holds no write grant on disclosure.
        using var form = Form(Pdf(), "disclosure.pdf");
        using var response = await SendFormAsync(seed.Reader,
            $"/api/attachments?recordId={seed.RecordId}&field=disclosure", form);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Start_upload_without_create_is_403()
    {
        using var seed = await SeedAsync();
        // A signed-in reader holds no create grant on the Entity: the upload never stores.
        using var missingEntity = Form(Pdf(), "disclosure.pdf");
        using var noEntity = await SendFormAsync(seed.Reader,
            $"/api/attachments?startId={Guid.NewGuid()}&field=disclosure", missingEntity);
        Assert.Equal(HttpStatusCode.BadRequest, noEntity.StatusCode);
        Assert.Equal("invalid_request", (await JsonAsync(noEntity)).GetProperty("code").GetString());

        using var form = Form(Pdf(), "disclosure.pdf");
        using var response = await SendFormAsync(seed.Reader,
            $"/api/attachments?startId={Guid.NewGuid()}&entity={seed.Entity}&field=disclosure", form);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>("SELECT count(*) FROM records.attachments"));
        Assert.Equal(0, fixture.Store.Count);
    }

    [Fact]
    public async Task Start_upload_without_field_write_is_403()
    {
        using var seed = await SeedAsync();
        // Create is granted, the disclosure field is not: the field write is its own gate.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantRoleToUserAsync(seed.ApplicationId, "attachment-starter", seed.AdminSub);

        using var form = Form(Pdf(), "disclosure.pdf");
        using var response = await SendFormAsync(seed.Reader,
            $"/api/attachments?startId={Guid.NewGuid()}&entity={seed.Entity}&field=disclosure", form);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>("SELECT count(*) FROM records.attachments"));
        Assert.Equal(0, fixture.Store.Count);
    }

    [Fact]
    public async Task Upload_to_foreign_partner_record_is_404()
    {
        using var seed = await SeedAsync();
        // Ahmed holds every write permission but the record belongs to Partner A: invisible
        // is indistinguishable from nonexistent.
        using var form = Form(Pdf(), "disclosure.pdf");
        using var response = await SendFormAsync(seed.Ahmed,
            $"/api/attachments?recordId={seed.RecordId}&field=disclosure", form);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("record_not_found", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Bind_foreign_attachment_id_is_400()
    {
        using var seed = await SeedAsync();
        // An unbound start-Form upload belongs to Partner A; Partner B cannot bind it.
        var id = await UploadStartAsync(seed.Amira, seed.Entity, "disclosure");
        await WaitUntilStateAsync(seed.Amira, id, "Clean");

        using var foreign = await SendAsync(seed.Ahmed, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"), new { disclosure = id });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        var problem = await JsonAsync(foreign);
        Assert.Contains(problem.GetProperty("errors").GetProperty("disclosure").EnumerateArray(),
            error => error.GetString() == "attachment_not_bindable");

        // An id that names no Attachment of this Application is refused the same way.
        using var unknown = await SendAsync(seed.Amira, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { disclosure = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains((await JsonAsync(unknown)).GetProperty("errors").GetProperty("disclosure")
                .EnumerateArray(),
            error => error.GetString() == "attachment_not_bindable");
    }

    [Fact]
    public async Task Unreadable_attachment_field_is_stripped()
    {
        using var seed = await SeedAsync();
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await WaitUntilStateAsync(seed.Amira, id, "Clean");

        using var bound = await SendAsync(seed.Amira, HttpMethod.Put,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"),
            new { revision = 1, data = new { disclosure = id } });
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);

        // The reader sees the record and amount, never the Attachment id, and cannot download.
        using var read = await seed.Reader.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var data = (await JsonAsync(read)).GetProperty("data");
        Assert.True(data.TryGetProperty("amount", out _));
        Assert.False(data.TryGetProperty("disclosure", out _));
        Assert.Equal(HttpStatusCode.NotFound,
            (await seed.Reader.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);

        // The uploader who can read the record's field still downloads it.
        Assert.Equal(HttpStatusCode.OK,
            (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);
    }

    [Fact]
    public async Task Unchanged_bound_attachment_saves_for_another_writer()
    {
        using var seed = await SeedAsync();
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await WaitUntilStateAsync(seed.Amira, id, "Clean");
        using (var bound = await SendAsync(seed.Amira, HttpMethod.Put,
                   new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"),
                   new { revision = 1, data = new { disclosure = id } }))
            Assert.Equal(HttpStatusCode.OK, bound.StatusCode);

        // An internal writer (no Partner, not the uploader) saves the record with the same id,
        // as a review Form that shows the Attachment does.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantRoleToUserAsync(seed.ApplicationId, "attachment-clerk", seed.AdminSub);
        try
        {
            using var saved = await SendAsync(seed.Reader, HttpMethod.Put,
                new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"),
                new { revision = 2, data = new { amount = 5, disclosure = id } });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

            // An id the record does not already hold is still a new binding and is refused.
            using var fresh = await SendAsync(seed.Reader, HttpMethod.Put,
                new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"),
                new { revision = 3, data = new { disclosure = Guid.NewGuid() } });
            Assert.Equal(HttpStatusCode.BadRequest, fresh.StatusCode);
        }
        finally
        {
            // The seed is shared per class: later tests expect Sara to hold no write grant.
            await AdminExecuteAsync(
                "DELETE FROM access.role_grants WHERE role_name = 'attachment-clerk' AND grantee = $1",
                seed.AdminSub.ToString());
        }
    }

    [Fact]
    public async Task Quota_and_rate_limit_per_user()
    {
        using var seed = await SeedAsync();
        var quotaKey = $"quota-{Guid.NewGuid():N}";
        await AdminExecuteAsync(
            """
            INSERT INTO records.attachments
                (id, application_id, field, file_name, stored_content_type, size_bytes, sha256,
                 storage_key, uploaded_by, scan_state)
            VALUES (gen_random_uuid(), $1, 'disclosure', 'big.pdf', 'application/pdf', 524288000,
                    repeat('b', 64), $2, gen_random_uuid(), 'Clean')
            """, seed.ApplicationId, quotaKey);
        try
        {
            using var form = Form(Pdf(), "disclosure.pdf");
            using var overQuota = await SendFormAsync(seed.Amira,
                $"/api/attachments?recordId={seed.RecordId}&field=disclosure", form);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overQuota.StatusCode);
            Assert.Equal("quota_exceeded", (await JsonAsync(overQuota)).GetProperty("code").GetString());
        }
        finally
        {
            await AdminExecuteAsync("DELETE FROM records.attachments WHERE storage_key = $1", quotaKey);
        }

        // A second host with a two-per-minute window: the policy is per user, and the third
        // upload is refused before the endpoint runs.
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Attachments:UploadsPerMinute"] = "2",
        });
        using var limited = fixture.CreateBrowser(host);
        await LoginAsync(limited, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        var url = $"/api/attachments?recordId={seed.RecordId}&field=disclosure";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var allowed = await SendWithoutFormAsync(limited, url);
            Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        }
        using var rejected = await SendWithoutFormAsync(limited, url);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("rate_limited", (await JsonAsync(rejected)).GetProperty("code").GetString());
    }

    // --- Seeding -------------------------------------------------------------

    private sealed record Seed(HttpClient Admin, HttpClient Reader, HttpClient Amira, HttpClient Ahmed,
        Guid ApplicationId, Guid RecordId, Guid AmiraSub, Guid AdminSub, Guid PartnerA, string Entity)
        : IDisposable
    {
        public void Dispose()
        {
            Admin.Dispose();
            Reader.Dispose();
            Amira.Dispose();
            Ahmed.Dispose();
        }
    }

    private async Task<Seed> SeedAsync()
    {
        // Release any held scan and let it finish before deleting rows: a scan holds its row
        // lock in a transaction, so a delete that runs first would wait on it.
        fixture.Scanner.Reset();
        await fixture.Scanner.WaitIdleAsync();
        await AdminExecuteAsync("DELETE FROM records.attachment_document_operations");
        await AdminExecuteAsync("DELETE FROM records.attachments");
        fixture.Store.Clear();

        var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        // Sara is the internal reader at Runtime; the platform-origin browser above only
        // publishes (BFF sessions are per host).
        var reader = fixture.CreateBrowser();
        await LoginAsync(reader, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        var amira = fixture.CreateBrowser();
        await LoginAsync(amira, BffLoginFixture.HrOrigin, PartnerAUsername, PartnerAPassword);
        var ahmed = fixture.CreateBrowser();
        await LoginAsync(ahmed, BffLoginFixture.HrOrigin, PartnerBUsername, PartnerBPassword);

        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);
        var amiraSub = await SubOfAsync(PartnerAUsername);
        var ahmedSub = await SubOfAsync(PartnerBUsername);
        var partnerA = await SeedPartnerAsync(amiraSub);
        await SeedPartnerAsync(ahmedSub);

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        foreach (var user in new[] { adminSub, amiraSub, ahmedSub })
            await access.GrantMembershipAsync(applicationId, user, creator: false, reviewer: false);

        var entity = "Att" + Guid.NewGuid().ToString("N")[..8];
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.DataModel, entity,
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "disclosure", "type": "attachment"}
            ]}
            """);
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.RolePermissions,
            "attachment-clerk", $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"amount"},
              {"action":"write","entity":"{{entity}}","field":"disclosure"},
              {"action":"read","entity":"{{entity}}","field":"amount"},
              {"action":"read","entity":"{{entity}}","field":"disclosure"}
            ]}
            """);
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.RolePermissions,
            "attachment-reader", $$"""
            {"permissions":[
              {"action":"read","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}","field":"amount"}
            ]}
            """);
        // Granted by the field-write negative only: create yes, write on disclosure no.
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.RolePermissions,
            "attachment-starter", $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"amount"},
              {"action":"read","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}","field":"amount"}
            ]}
            """);
        using (var published = await SendAsync(admin, HttpMethod.Post,
                   new Uri(PlatformOrigin, "/api/design/applications/hr/publish")))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        await access.GrantRoleToUserAsync(applicationId, "attachment-clerk", amiraSub);
        await access.GrantRoleToUserAsync(applicationId, "attachment-clerk", ahmedSub);
        await access.GrantRoleToUserAsync(applicationId, "attachment-reader", adminSub);

        // The record is Partner A's; its Partner Owner comes from the server, not this body.
        using var created = await SendAsync(amira, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 100 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var recordId = (await JsonAsync(created)).GetProperty("id").GetGuid();

        return new Seed(admin, reader, amira, ahmed, applicationId, recordId, amiraSub, adminSub,
            partnerA, entity);
    }

    private static async Task<Guid> SeedPartnerAsync(Guid userId)
    {
        var partnerId = Guid.NewGuid();
        await AdminExecuteAsync(
            "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner')",
            partnerId, $"partner-{partnerId:N}");
        await AdminExecuteAsync(
            """
            INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)
            ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id
            """, userId, partnerId);
        return partnerId;
    }

    private static async Task SaveDraftAsync(IApplications applications, Guid applicationId,
        Guid actorId, DefinitionKind kind, string key, string content)
    {
        var draft = await applications.GetDraftAsync(applicationId, new DefinitionKey(kind, key));
        await applications.SaveDraftAsync(applicationId, actorId, kind, key, content,
            draft?.Revision ?? 0);
    }

    // --- Requests ------------------------------------------------------------

    private static byte[] Pdf() => "%PDF-1.7\n%%EOF"u8.ToArray();

    private static MultipartFormDataContent Form(byte[] bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", fileName);
        // A crafted caller naming the server-owned columns must have no effect.
        form.Add(new StringContent(Guid.NewGuid().ToString()), "uploaded_by");
        form.Add(new StringContent(Guid.NewGuid().ToString()), "partner_owner_id");
        return form;
    }

    private async Task<Guid> UploadAsync(HttpClient client, Guid recordId, string field, byte[] bytes)
    {
        using var form = Form(bytes, "disclosure.pdf");
        using var response = await SendFormAsync(client,
            $"/api/attachments?recordId={recordId}&field={field}", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("Quarantined", body.GetProperty("scanState").GetString());
        return body.GetProperty("id").GetGuid();
    }

    private async Task<Guid> UploadStartAsync(HttpClient client, string entity, string field)
    {
        using var form = Form(Pdf(), "disclosure.pdf");
        using var response = await SendFormAsync(client,
            $"/api/attachments?startId={Guid.NewGuid()}&entity={Uri.EscapeDataString(entity)}&field={field}",
            form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username,
        string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
            username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", await CsrfAsync(browser, url));
        return await browser.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendFormAsync(HttpClient browser, string path,
        HttpContent form)
    {
        var url = new Uri(BffLoginFixture.HrOrigin, path);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", await CsrfAsync(browser, url));
        return await browser.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWithoutFormAsync(HttpClient browser,
        string path)
    {
        var url = new Uri(BffLoginFixture.HrOrigin, path);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", await CsrfAsync(browser, url));
        return await browser.SendAsync(request);
    }

    private static async Task<string> CsrfAsync(HttpClient browser, Uri url)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        return (await JsonAsync(csrf)).GetProperty("token").GetString()!;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // --- State and administration -------------------------------------------

    private static async Task WaitUntilStateAsync(HttpClient client, Guid id, string state) =>
        await Eventually.WaitAsync(async () =>
        {
            using var response = await client.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/status"));
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            return (await JsonAsync(response)).GetProperty("scanState").GetString() == state;
        }, $"Attachment {id} to reach {state}");

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """, username));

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

    private static async Task<string> AdminQuerySingleAsync(string sql, params object[] args) =>
        await AdminScalarAsync<string>(sql, args);
}
