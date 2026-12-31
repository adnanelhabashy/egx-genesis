using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace EgxGenesis.Api.Tests.Attachments;

/// <summary>
/// ADR-0059 over HTTP with a fake Mayan client: only a Clean Attachment reaches Mayan, the
/// link is stored only after the SHA-256 matches, a lost reply reconciles by correlation
/// instead of duplicating, every read is authorized by Genesis first (including the task
/// field-hidden pin), and Mayan being down is a retryable 503 with no stale bytes.
/// </summary>
[Collection("Postgres")]
public sealed class MayanAttachmentTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string PartnerAUsername = KeycloakRealm.Username;
    private const string PartnerAPassword = KeycloakRealm.UserPassword;
    private const string PartnerBUsername = "ahmed.mahmoud";
    private const string PartnerBPassword = "ahmed-dev-only";

    private sealed record Seed(HttpClient Admin, HttpClient Reader, HttpClient Amira, HttpClient Ahmed,
        Guid ApplicationId, Guid RecordId, Guid AmiraSub, Guid AdminSub, Guid PartnerA, string Entity,
        string FormKey) : IDisposable
    {
        public void Dispose()
        {
            Admin.Dispose();
            Reader.Dispose();
            Amira.Dispose();
            Ahmed.Dispose();
        }
    }

    private sealed record MayanHost(WebApplicationFactory<Program> Host, FakeMayanClient Mayan)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Host.DisposeAsync();
    }

    private async Task<MayanHost> StartMayanHostAsync(FakeMayanClient? fake = null)
    {
        var mayan = fake ?? new FakeMayanClient();
        var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Mayan:BaseUrl"] = "http://mayan.test",
            ["Mayan:Username"] = "genesis-service",
            ["Mayan:Password"] = "test-only-password",
            ["Mayan:SourceId"] = "1",
            ["Mayan:OcrLanguage"] = "ara+eng",
            ["Mayan:PushPollMilliseconds"] = "50",
        }, services =>
        {
            services.RemoveAll<IMayanClient>();
            services.AddSingleton<IMayanClient>(mayan);
            services.AddHostedService<MayanPushWorker>();
        });
        // Force host start so the hosted worker and scan worker are running.
        _ = host.Services;
        return new MayanHost(host, mayan);
    }

    private async Task<Seed> SeedAsync(WebApplicationFactory<Program>? host = null)
    {
        fixture.Scanner.Reset();
        await fixture.Scanner.WaitIdleAsync();
        await AdminExecuteAsync("DELETE FROM records.attachment_mayan_operations");
        await AdminExecuteAsync("DELETE FROM records.attachments");
        await AdminExecuteAsync("DELETE FROM records.mayan_document_types");
        fixture.Store.Clear();

        var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var reader = fixture.CreateBrowser(host);
        await LoginAsync(reader, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        var amira = fixture.CreateBrowser(host);
        await LoginAsync(amira, BffLoginFixture.HrOrigin, PartnerAUsername, PartnerAPassword);
        var ahmed = fixture.CreateBrowser(host);
        await LoginAsync(ahmed, BffLoginFixture.HrOrigin, PartnerBUsername, PartnerBPassword);

        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);
        var amiraSub = await SubOfAsync(PartnerAUsername);
        var ahmedSub = await SubOfAsync(PartnerBUsername);
        var partnerA = await SeedPartnerAsync(amiraSub);
        await SeedPartnerAsync(ahmedSub);

        var access = (host ?? fixture.Factory).Services.GetRequiredService<IAccess>();
        var applications = (host ?? fixture.Factory).Services.GetRequiredService<IApplications>();
        foreach (var user in new[] { adminSub, amiraSub, ahmedSub })
            await access.GrantMembershipAsync(applicationId, user, creator: false, reviewer: false);

        var entity = "May" + Guid.NewGuid().ToString("N")[..8];
        var formKey = "review-" + Guid.NewGuid().ToString("N")[..8];
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.DataModel, entity,
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "disclosure", "type": "attachment"}
            ]}
            """);
        await SaveDraftAsync(applications, applicationId, adminSub, DefinitionKind.Form, formKey,
            $$"""
            {"title":"Review","name":"Review","entity":"{{entity}}","components":[
              {"type":"number","key":"amount","label":"Amount"},
              {"type":"attachment","key":"disclosure","label":"Disclosure","input":true}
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
        using (var published = await SendAsync(admin, HttpMethod.Post,
                   new Uri(PlatformOrigin, "/api/design/applications/hr/publish")))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        await access.GrantRoleToUserAsync(applicationId, "attachment-clerk", amiraSub);
        await access.GrantRoleToUserAsync(applicationId, "attachment-clerk", ahmedSub);
        await access.GrantRoleToUserAsync(applicationId, "attachment-reader", adminSub);

        using var created = await SendAsync(amira, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 100 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var recordId = (await JsonAsync(created)).GetProperty("id").GetGuid();

        return new Seed(admin, reader, amira, ahmed, applicationId, recordId, amiraSub, adminSub,
            partnerA, entity, formKey);
    }

    [Fact]
    public async Task Clean_upload_is_stored_in_mayan_and_surfaced_through_genesis()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());

        await WaitUntilStoredAsync(seed.Amira, id);
        Assert.Equal(1, mayan.Mayan.UploadCalls);

        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Pdf(), await download.Content.ReadAsByteArrayAsync());

        using var preview = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/preview"));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/png", preview.Content.Headers.ContentType?.MediaType);

        using var versions = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/versions"));
        Assert.Equal(HttpStatusCode.OK, versions.StatusCode);
        Assert.Equal(1, (await JsonAsync(versions)).GetProperty("versions").GetArrayLength());

        using var ocr = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/ocr"));
        Assert.Equal(HttpStatusCode.OK, ocr.StatusCode);
        Assert.Contains("compass", (await JsonAsync(ocr)).GetProperty("text").GetString());

        using var details = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/details"));
        Assert.Equal(HttpStatusCode.OK, details.StatusCode);
        var detailJson = await JsonAsync(details);
        Assert.True(detailJson.TryGetProperty("metadata", out var metadata) && metadata.GetArrayLength() >= 1);
        Assert.Equal(JsonValueKind.Null, detailJson.GetProperty("retention").GetProperty("trashTimePeriod").ValueKind);
        Assert.Equal(JsonValueKind.Null, detailJson.GetProperty("retention").GetProperty("deleteTimePeriod").ValueKind);

        using var search = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var hits = (await JsonAsync(search)).GetProperty("hits");
        Assert.Contains(hits.EnumerateArray(), hit => hit.GetProperty("attachmentId").GetGuid() == id);

        var stored = await AdminScalarAsync<string>(
            "SELECT coalesce(mayan_document_id::text, '') || ':' || mayan_state FROM records.attachments WHERE id = $1",
            id);
        Assert.EndsWith(":Stored", stored);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.mayan_stored' AND details->>'attachmentId' = $1",
            id.ToString()));
    }

    [Fact]
    public async Task Infected_and_wrong_type_never_reach_mayan()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);

        fixture.Scanner.NextVerdict = AttachmentScanVerdict.Infected;
        var infected = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await WaitUntilStateAsync(seed.Amira, infected, "Infected");

        // Wrong type is refused before anything is stored (existing type gate).
        using var wrong = Form("not-a-pdf"u8.ToArray(), "notes.txt");
        using var refused = await SendFormAsync(seed.Amira,
            $"/api/attachments?recordId={seed.RecordId}&field=disclosure", wrong);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, refused.StatusCode);

        await Task.Delay(300);
        Assert.Equal(0, mayan.Mayan.UploadCalls);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.attachment_mayan_operations WHERE attachment_id = $1", infected));
    }

    [Fact]
    public async Task Hash_mismatch_never_links_and_opens_an_incident()
    {
        var fake = new FakeMayanClient { CorruptDownload = true };
        await using var mayan = await StartMayanHostAsync(fake);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());

        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Failed",
            $"Attachment {id} to fail on hash mismatch");
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.attachments WHERE id = $1 AND mayan_document_id IS NOT NULL", id));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.mayan_failed' AND details->>'attachmentId' = $1",
            id.ToString()));
        // The Incident is opened just after the Failed state commits; wait for it.
        await Eventually.WaitAsync(async () => await AdminScalarAsync<long>(
                "SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_mayan' AND source_key = $1",
                $"attachment:{id}") == 1,
            $"Incident for Attachment {id}");
        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }

    [Fact]
    public async Task Lost_upload_reply_reconciles_by_correlation_without_a_duplicate()
    {
        var fake = new FakeMayanClient { LoseFirstUploadReply = true };
        await using var mayan = await StartMayanHostAsync(fake);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());

        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to reconcile and store");
        // The upload was accepted once; the retry reconciled by the deterministic label and
        // never created a second document.
        Assert.Equal(1, mayan.Mayan.UploadCalls);
        Assert.Equal(1, mayan.Mayan.StoredDocuments);
    }

    [Fact]
    public async Task Unauthorized_users_and_a_task_hidden_field_get_nothing()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        using (var bound = await SendAsync(seed.Amira, HttpMethod.Put,
                   new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"),
                   new { revision = 1, data = new { disclosure = id } }))
            Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
        // Authorized control: the uploader (who reads the field) gets the file and search hit.
        Assert.Equal(HttpStatusCode.OK,
            (await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"))).StatusCode);

        // The internal reader sees the Record and amount but not the Attachment field: every
        // representation is the same 404 and search returns no hit.
        foreach (var path in new[]
                 {
                     $"/api/attachments/{id}", $"/api/attachments/{id}/preview",
                     $"/api/attachments/{id}/versions", $"/api/attachments/{id}/ocr",
                     $"/api/attachments/{id}/details",
                 })
        {
            using var denied = await seed.Reader.GetAsync(new Uri(BffLoginFixture.HrOrigin, path));
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using (var readerSearch = await seed.Reader.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass")))
        {
            Assert.Equal(HttpStatusCode.OK, readerSearch.StatusCode);
            Assert.Equal(0, (await JsonAsync(readerSearch)).GetProperty("hits").GetArrayLength());
        }

        // Another Partner (Partner B) gets nothing either.
        using (var otherPartner = await seed.Ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}")))
            Assert.Equal(HttpStatusCode.NotFound, otherPartner.StatusCode);
        using (var otherSearch = await seed.Ahmed.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass")))
            Assert.Equal(0, (await JsonAsync(otherSearch)).GetProperty("hits").GetArrayLength());

        // Task pin: a task that hides the Attachment field denies it even to a caller whose
        // role reads the field, and denies search hits for that task.
        var workflows = mayan.Host.Services.GetRequiredService<IWorkflows>();
        var hiddenTask = await workflows.OpenTask(seed.ApplicationId, seed.AmiraSub, null, "user",
            "Review", "instance-" + Guid.NewGuid().ToString("N"), "activity-1",
            "execution-" + Guid.NewGuid().ToString("N"), seed.FormKey, 1, seed.RecordId, ["Approve"],
            fieldAccess: new Dictionary<string, string> { ["disclosure"] = "hidden" });
        using (var hidden = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/attachments/{id}?taskId={hiddenTask}")))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var hiddenStatus = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/attachments/{id}/status?taskId={hiddenTask}")))
            Assert.Equal(HttpStatusCode.NotFound, hiddenStatus.StatusCode);
        using (var hiddenSearch = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/attachments/search?q=compass&taskId={hiddenTask}")))
            Assert.Equal(0, (await JsonAsync(hiddenSearch)).GetProperty("hits").GetArrayLength());

        // The same task without that hidden field (visible control) can still read the file.
        var visibleTask = await workflows.OpenTask(seed.ApplicationId, seed.AmiraSub, null, "user",
            "Review", "instance-" + Guid.NewGuid().ToString("N"), "activity-1",
            "execution-" + Guid.NewGuid().ToString("N"), seed.FormKey, 1, seed.RecordId, ["Approve"]);
        using (var visible = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/attachments/{id}?taskId={visibleTask}")))
            Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
    }

    [Fact]
    public async Task Mayan_down_returns_retryable_503_without_stale_bytes()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");

        mayan.Mayan.Unavailable = true;
        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);
        Assert.Equal("document_store_unavailable",
            (await JsonAsync(download)).GetProperty("code").GetString());
        using var preview = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/preview"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, preview.StatusCode);
        using var search = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, search.StatusCode);
    }

    [Fact]
    public async Task Retention_drift_is_reported_and_audited()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");

        mayan.Mayan.DriftRetention = true;
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.mayan_retention_drift'");
        var module = mayan.Host.Services.GetRequiredService<IMayanAttachments>();
        Assert.True(await module.CheckRetentionAsync());
        var after = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.mayan_retention_drift'");
        Assert.True(after > before, "retention drift must append an audit row");
        Assert.True(await AdminScalarAsync<long>(
            "SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_mayan' AND source_key LIKE 'mayan_retention:%'") >= 1);
    }

    // --- Requests ------------------------------------------------------------

    private static byte[] Pdf() => "%PDF-1.7\n%%EOF"u8.ToArray();

    private static MultipartFormDataContent Form(byte[] bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", fileName);
        return form;
    }

    private async Task<Guid> UploadAsync(HttpClient client, Guid recordId, string field, byte[] bytes)
    {
        using var form = Form(bytes, "disclosure.pdf");
        using var response = await SendFormAsync(client,
            $"/api/attachments?recordId={recordId}&field={field}", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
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

    private static async Task<string> CsrfAsync(HttpClient browser, Uri url)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        return (await JsonAsync(csrf)).GetProperty("token").GetString()!;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string?> AttachmentStateAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}/status"));
        if (response.StatusCode != HttpStatusCode.OK) return null;
        var body = await JsonAsync(response);
        return body.TryGetProperty("documentState", out var documentState) && documentState.ValueKind == JsonValueKind.String
            ? documentState.GetString()
            : body.GetProperty("scanState").GetString();
    }

    private static async Task WaitUntilStateAsync(HttpClient client, Guid id, string state) =>
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(client, id) == state,
            $"Attachment {id} to reach {state}");

    private static async Task WaitUntilStoredAsync(HttpClient client, Guid id) =>
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(client, id) == "Stored",
            $"Attachment {id} to be stored in Mayan");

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
}

/// <summary>In-memory Mayan (ADR-0059 tests): documents by label, deterministic ids,
/// SHA-256 verified downloads and the failure switches each gate needs.</summary>
internal sealed class FakeMayanClient : IMayanClient
{
    private readonly object gate = new();
    private readonly Dictionary<long, Doc> documents = new();
    private readonly Dictionary<long, DocType> types = new();
    private readonly Dictionary<long, string> metadata = new();
    private readonly Dictionary<string, long> metadataTypeIds = new(StringComparer.Ordinal);
    private readonly HashSet<(long DocumentId, long TypeId)> attached = [];
    private long nextDoc = 100;
    private long nextType = 1;
    private long nextMetadataType = 1;

    public bool Unavailable { get; set; }
    public bool CorruptDownload { get; set; }
    public bool LoseFirstUploadReply { get; set; }
    public bool DriftRetention { get; set; }
    public int UploadCalls { get; private set; }
    public int StoredDocuments { get { lock (gate) return documents.Count; } }
    public const string OcrText = "البوصلة compass sextant";

    private sealed record Doc(long Id, string Label, byte[] Bytes, long TypeId, long FileId, long VersionId);
    private sealed record DocType(long Id, string Label);

    private void Check()
    {
        if (Unavailable) throw new MayanUnavailableException("Mayan is down.");
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(!Unavailable);

    public Task<MayanDocumentType> EnsureDocumentTypeAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            var id = nextType++;
            types[id] = new DocType(id, $"Genesis {applicationId:N}");
            return Task.FromResult(new MayanDocumentType(id, types[id].Label, !DriftRetention));
        }
    }

    public Task<MayanDocumentType?> GetDocumentTypeAsync(long documentTypeId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
            return Task.FromResult(types.TryGetValue(documentTypeId, out var type)
                ? new MayanDocumentType(type.Id, type.Label, !DriftRetention)
                : null);
    }

    public Task<long> EnsureMetadataTypeAsync(string name, string label,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            if (!metadataTypeIds.TryGetValue(name, out var id))
            {
                id = nextMetadataType++;
                metadataTypeIds[name] = id;
            }
            return Task.FromResult(id);
        }
    }

    public Task EnsureMetadataTypeAttachedAsync(long documentTypeId, long metadataTypeId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate) attached.Add((documentTypeId, metadataTypeId));
        return Task.CompletedTask;
    }

    public Task SetMetadataAsync(long documentId, long metadataTypeId, string value,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate) metadata[(documentId << 8) + metadataTypeId] = value;
        return Task.CompletedTask;
    }

    public Task<long> UploadAsync(long documentTypeId, string label, string language, string fileName,
        string contentType, byte[] bytes, CancellationToken cancellationToken = default)
    {
        Check();
        long id;
        lock (gate)
        {
            id = nextDoc++;
            documents[id] = new Doc(id, label, bytes.ToArray(), documentTypeId, id + 1000, id + 2000);
            UploadCalls++;
        }
        if (LoseFirstUploadReply)
        {
            LoseFirstUploadReply = false;
            throw new MayanUnavailableException("Lost the upload reply after Mayan accepted it.");
        }
        return Task.FromResult(id);
    }

    public Task<MayanDocumentInfo?> GetDocumentAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
            return Task.FromResult(documents.TryGetValue(documentId, out var doc)
                ? new MayanDocumentInfo(doc.Id, doc.Label, doc.FileId, null, doc.VersionId)
                : null);
    }

    public Task<MayanDocumentInfo?> FindByLabelAsync(string label,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            var doc = documents.Values.FirstOrDefault(candidate => candidate.Label == label);
            return Task.FromResult(doc is null
                ? null
                : new MayanDocumentInfo(doc.Id, doc.Label, doc.FileId, null, doc.VersionId));
        }
    }

    public Task<byte[]> DownloadFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var doc) || doc.FileId != fileId)
                throw new MayanUnavailableException("Mayan file not found.");
            var bytes = doc.Bytes.ToArray();
            if (CorruptDownload) bytes[^1] ^= 0xFF;
            return Task.FromResult(bytes);
        }
    }

    public Task<MayanPreviewResult> PreviewAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default)
    {
        Check();
        return Task.FromResult(new MayanPreviewResult(MayanPreviewKind.Ok, [0x89, 0x50, 0x4E, 0x47],
            "image/png"));
    }

    public Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        Check();
        IReadOnlyList<MayanVersionInfo> versions =
            [new MayanVersionInfo(documentId + 2000, DateTimeOffset.UtcNow, "", true)];
        return Task.FromResult(versions);
    }

    public Task<string> OcrTextAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default)
    {
        Check();
        return Task.FromResult(OcrText);
    }

    public Task<IReadOnlyList<MayanSearchHit>> SearchAsync(string query, int take,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            IReadOnlyList<MayanSearchHit> hits = documents.Values
                .Where(doc => doc.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || OcrText.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(take)
                .Select(doc => new MayanSearchHit(doc.Id, doc.Label))
                .ToList();
            return Task.FromResult(hits);
        }
    }

    public Task<MayanDocumentDetails> DetailsAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            var doc = documents.TryGetValue(documentId, out var found) ? found : null;
            var values = metadata
                .Where(entry => entry.Key >> 8 == documentId)
                .Select(entry => new MayanMetadataValue(
                    metadataTypeIds.FirstOrDefault(pair => pair.Value == (entry.Key & 0xFF)).Key ?? "meta",
                    "Meta", entry.Value))
                .ToList();
            var details = new MayanDocumentDetails(doc?.Label ?? "", "ara+eng", doc?.TypeId ?? 0,
                doc?.FileId, [new MayanVersionInfo(documentId + 2000, DateTimeOffset.UtcNow, "", true)],
                values, [new MayanTag("Finance", "#2266aa")],
                new MayanRetention(doc?.TypeId ?? 0,
                    DriftRetention ? 30 : null, null, DriftRetention ? 30 : null, null),
                [new MayanSignature("sig-1", "sig.gpg", "valid")]);
            return Task.FromResult(details);
        }
    }
}
