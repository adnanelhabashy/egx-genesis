using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

    private async Task<MayanHost> StartMayanHostAsync(FakeMayanClient? fake = null,
        bool pushWorker = true, Action<IServiceCollection>? extra = null)
    {
        var mayan = fake ?? new FakeMayanClient();
        // The fixture's own host has no archive, and its scan worker shares this database: a file
        // it took would stay in the object store instead of being pushed.
        foreach (var worker in fixture.Factory.Services.GetServices<IHostedService>().OfType<AttachmentScanWorker>())
            await worker.StopAsync(default);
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
            if (pushWorker) services.AddHostedService<DocumentPushWorker>();
            extra?.Invoke(services);
        });
        // Force host start so the hosted worker and scan worker are running.
        _ = host.Services;
        return new MayanHost(host, mayan);
    }

    /// <summary>The host's push worker already polls here. Between the two deletes it can queue an
    /// earlier test's file again, which then refuses the second delete, so the pair is retried.</summary>
    private static async Task ClearAttachmentsAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            await AdminExecuteAsync("DELETE FROM records.attachment_document_operations");
            try
            {
                await AdminExecuteAsync("DELETE FROM records.attachments");
                return;
            }
            catch (PostgresException exception)
                when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation && attempt < 10)
            {
            }
        }
    }

    private async Task<Seed> SeedAsync(WebApplicationFactory<Program>? host = null)
    {
        fixture.Scanner.Reset();
        await fixture.Scanner.WaitIdleAsync();
        await ClearAttachmentsAsync();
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
            "SELECT coalesce(document_id::text, '') || ':' || document_state FROM records.attachments WHERE id = $1",
            id);
        Assert.EndsWith(":Stored", stored);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_stored' AND details->>'attachmentId' = $1",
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
            "SELECT count(*) FROM records.attachment_document_operations WHERE attachment_id = $1", infected));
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
            "SELECT count(*) FROM records.attachments WHERE id = $1 AND document_id IS NOT NULL", id));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_failed' AND details->>'attachmentId' = $1",
            id.ToString()));
        // The Incident is opened just after the Failed state commits; wait for it.
        await Eventually.WaitAsync(async () => await AdminScalarAsync<long>(
                "SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = $1",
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
    public async Task Delayed_label_reconciliation_never_uploads_a_second_document()
    {
        var fake = new FakeMayanClient { LoseFirstUploadReply = true };
        await using var mayan = await StartMayanHostAsync(fake);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await fake.LostReply.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The accepted document is not yet in the search index: reconciliation must defer,
        // never send a second POST, and store once the label appears.
        fake.LabelDelayChecks = 1;
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to reconcile after the delayed label appears");
        Assert.Equal(1, fake.UploadCalls);
        Assert.Equal(1, fake.StoredDocuments);
    }

    [Fact]
    public async Task Pre_053_ambiguous_operation_reconciles_without_a_second_post()
    {
        var fake = new FakeMayanClient();
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await QueueForMayanAsync(module, id);
        var remoteId = fake.SeedDocument(999, $"genesis-{id:N}", Pdf());
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachment_document_operations
             SET state = 'Reconciling', upload_forwarded = false, document_id = NULL,
                 attempts = 1, next_attempt_at = now()
             WHERE attachment_id = '{id}'
             """);
        // Migration 053 backfill marks a pre-053 in-flight/reconciling row as forwarded.
        await AdminExecuteAsync(
            """
            UPDATE records.attachment_document_operations
            SET upload_forwarded = true
            WHERE state IN ('InFlight', 'Reconciling') AND upload_forwarded = false
            """);
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT upload_forwarded FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
        fake.LabelDelayChecks = 1;
        Assert.True(await module.PushNextAsync());
        Assert.Equal(0, fake.UploadCalls);
        Assert.Equal("Reconciling", await AdminScalarAsync<string>(
            $"SELECT state FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
        await AdminExecuteAsync(
            $"UPDATE records.attachment_document_operations SET next_attempt_at = now() WHERE attachment_id = '{id}'");
        Assert.True(await module.PushNextAsync());
        Assert.Equal(0, fake.UploadCalls);
        Assert.Equal("Stored", await AdminScalarAsync<string>(
            $"SELECT state FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
        Assert.Equal(remoteId, await AdminScalarAsync<long>(
            $"SELECT document_id::bigint FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(1, fake.StoredDocuments);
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
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_retention_drift'");
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        Assert.True(await module.CheckRetentionAsync());
        var after = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_retention_drift'");
        Assert.True(after > before, "retention drift must append an audit row");
        Assert.True(await AdminScalarAsync<long>(
            "SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key LIKE 'document_retention:%'") >= 1);
    }

    [Fact]
    public async Task Mayan_down_at_upload_then_up_stores_exactly_one()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        mayan.Mayan.Unavailable = true;
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () =>
            await AdminScalarAsync<string>(
                $"SELECT state FROM records.attachment_document_operations WHERE attachment_id = '{id}'") == "Reconciling",
            "first push attempt to record a retryable failure");
        Assert.Equal(0, mayan.Mayan.UploadCalls);
        mayan.Mayan.Unavailable = false;
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store after Mayan recovers");
        Assert.Equal(1, mayan.Mayan.UploadCalls);
        Assert.Equal(1, mayan.Mayan.StoredDocuments);
    }

    [Fact]
    public async Task Local_clean_bytes_hash_is_checked_before_remote_write()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        mayan.Mayan.Unavailable = true;
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () =>
            await AdminScalarAsync<string>(
                $"SELECT state FROM records.attachment_document_operations WHERE attachment_id = '{id}'") == "Reconciling",
            "first push attempt to defer while Mayan is down");
        await fixture.Store.PutAsync($"clean/{seed.ApplicationId:N}/{id:N}",
            new MemoryStream("%PDF-1.7\ntampered"u8.ToArray()));
        mayan.Mayan.Unavailable = false;
        await Eventually.WaitAsync(async () =>
            await AdminScalarAsync<string>(
                $"SELECT document_state FROM records.attachments WHERE id = '{id}'") == "Failed",
            "tampered local bytes to fail without a remote upload");
        Assert.Equal(0, mayan.Mayan.UploadCalls);
        Assert.Equal("source_hash_mismatch", await AdminScalarAsync<string>(
            $"SELECT last_error FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
    }

    [Fact]
    public async Task Hidden_search_hits_do_not_crowd_out_authorized_results()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        mayan.Mayan.LeadingSearchHits = Enumerable.Range(0, 25)
            .Select(index => new MayanSearchHit(9000 + index, "hidden-doc")).ToList();
        using var search = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var hits = (await JsonAsync(search)).GetProperty("hits");
        Assert.Equal(1, hits.GetArrayLength());
        Assert.Equal(id, hits[0].GetProperty("attachmentId").GetGuid());
    }

    [Fact]
    public async Task Search_keeps_paging_past_the_first_window_until_authorized_hit_found()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        mayan.Mayan.LeadingSearchHits = Enumerable.Range(0, 600)
            .Select(index => new MayanSearchHit(9000 + index, "hidden-doc")).ToList();
        using var search = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var hits = (await JsonAsync(search)).GetProperty("hits");
        Assert.Equal(1, hits.GetArrayLength());
        Assert.Equal(id, hits[0].GetProperty("attachmentId").GetGuid());
    }

    [Fact]
    public async Task Concurrent_search_miss_transition_is_audited_once()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        mayan.Mayan.HideSearch = true;
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_stored_at = now() - interval '1 minute', document_search_state = 'Pending',
                 document_search_checks = 7, document_search_incident_pending = false
             WHERE id = '{id}'
             """);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'");
        mayan.Mayan.OcrGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await Task.WhenAll(
            Task.Run(() => module.CheckSearchReadinessAsync(10)),
            Task.Run(() => module.CheckSearchReadinessAsync(10)));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
    }

    [Fact]
    public async Task Stale_claim_cannot_overwrite_a_successor()
    {
        var fake = new FakeMayanClient();
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await QueueForMayanAsync(module, id);
        fake.UploadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var push = module.PushNextAsync();
        await fake.UploadEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Simulate a successor claim that already stored a different document while claim 1 is
        // still waiting on the uploaded reply.
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachment_document_operations
             SET state = 'Stored', claim_seq = claim_seq + 1, document_id = 999,
                 upload_forwarded = true, updated_at = now()
             WHERE attachment_id = '{id}'
             """);
        var storedAuditBefore = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_stored'");
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_state = 'Stored', document_id = 999, document_file_id = 1999,
                 document_stored_at = now(), legacy_clean = false
             WHERE id = '{id}'
             """);
        fake.UploadGate.SetResult();
        await fake.DownloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Await the stale worker itself: it has reached and attempted its terminal write.
        await push.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("Stored", await AdminScalarAsync<string>(
            $"SELECT state FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
        Assert.Equal(999L, await AdminScalarAsync<long>(
            $"SELECT document_id::bigint FROM records.attachment_document_operations WHERE attachment_id = '{id}'"));
        Assert.Equal(999L, await AdminScalarAsync<long>(
            $"SELECT document_id::bigint FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(storedAuditBefore, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_stored'"));
    }

    [Fact]
    public async Task A_file_uploaded_before_the_archive_stays_readable_after_it_is_configured()
    {
        Guid id;
        // A host without an archive, gone before the one with an archive starts.
        await using (var plain = fixture.CreateHost(new Dictionary<string, string?>()))
        {
            using var before = await SeedAsync(plain);
            id = await UploadAsync(before.Amira, before.RecordId, "disclosure", Pdf());
            await BffLoginFixture.WaitUntilDownloadStatusAsync(before.Amira, id, HttpStatusCode.OK);
        }
        await using var mayan = await StartMayanHostAsync(pushWorker: false);
        using var browser = fixture.CreateBrowser(mayan.Host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var download = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Pdf(), await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, mayan.Mayan.UploadCalls);
    }

    [Fact]
    public async Task Search_is_scoped_to_the_application_document_type()
    {
        var fake = new FakeMayanClient();
        // 500 matches from another document type fill the old global candidate window.
        for (var index = 0; index < 500; index++)
            fake.SeedDocument(99999, $"other-application-{index}", Pdf());
        await using var mayan = await StartMayanHostAsync(fake);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        using var search = await seed.Amira.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/attachments/search?q=compass"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var hits = (await JsonAsync(search)).GetProperty("hits");
        Assert.Equal(1, hits.GetArrayLength());
        Assert.Equal(id, hits[0].GetProperty("attachmentId").GetGuid());
    }

    [Fact]
    public async Task Concurrent_search_miss_workers_append_one_audit()
    {
        var fake = new FakeMayanClient();
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await PushUntilStoredAsync(module, id);
        fake.HideSearch = true;
        fake.OcrGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_stored_at = now() - interval '1 minute', document_search_state = 'Pending',
                 document_search_checks = 7, document_search_incident_pending = false
             WHERE id = '{id}'
             """);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'");
        await Task.WhenAll(module.CheckSearchReadinessAsync(10), module.CheckSearchReadinessAsync(10));
        Assert.Equal("Missed", await AdminScalarAsync<string>(
            $"SELECT document_search_state FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(8, await AdminScalarAsync<int>(
            $"SELECT document_search_checks FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
    }

    [Fact]
    public async Task Search_miss_audit_failure_leaves_state_pending_without_incident()
    {
        var fake = new FakeMayanClient();
        var audit = new FaultingAudit(fixture.Factory.Services.GetRequiredService<IAudit>())
        {
            FailEvent = "attachment.document_search_missed",
        };
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false, extra: services =>
        {
            services.RemoveAll<IAudit>();
            services.AddSingleton<IAudit>(audit);
        });
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await PushUntilStoredAsync(module, id);
        fake.HideSearch = true;
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_stored_at = now() - interval '1 minute', document_search_state = 'Pending',
                 document_search_checks = 7, document_search_incident_pending = false
             WHERE id = '{id}'
             """);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'");
        await Assert.ThrowsAnyAsync<AuditUnavailableException>(() => module.CheckSearchReadinessAsync(10));
        Assert.Equal("Pending", await AdminScalarAsync<string>(
            $"SELECT document_search_state FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(7, await AdminScalarAsync<int>(
            $"SELECT document_search_checks FROM records.attachments WHERE id = '{id}'"));
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_search_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
        audit.FailEvent = null;
        await module.CheckSearchReadinessAsync(10);
        Assert.Equal("Missed", await AdminScalarAsync<string>(
            $"SELECT document_search_state FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
    }

    [Fact]
    public async Task Search_miss_incident_outage_keeps_marker_and_retries_without_duplicate_audit()
    {
        var fake = new FakeMayanClient();
        var sink = new FaultingIncidentSink(fixture.Factory.Services.GetRequiredService<IDocumentIncidentSink>())
        {
            Fail = true,
        };
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false, extra: services =>
        {
            services.RemoveAll<IDocumentIncidentSink>();
            services.AddSingleton<IDocumentIncidentSink>(sink);
        });
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await PushUntilStoredAsync(module, id);
        fake.HideSearch = true;
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_stored_at = now() - interval '1 minute', document_search_state = 'Pending',
                 document_search_checks = 7, document_search_incident_pending = false
             WHERE id = '{id}'
             """);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'");
        await module.CheckSearchReadinessAsync(10);
        Assert.Equal("Missed", await AdminScalarAsync<string>(
            $"SELECT document_search_state FROM records.attachments WHERE id = '{id}'"));
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT document_search_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
        sink.Fail = false;
        await module.CheckSearchReadinessAsync(10);
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_search_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
    }

    [Fact]
    public async Task Search_miss_commits_state_audit_and_incident_together_and_retries_incident()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        mayan.Mayan.HideSearch = true;
        await AdminExecuteAsync(
            $"""
             UPDATE records.attachments
             SET document_stored_at = now() - interval '1 minute', document_search_state = 'Pending',
                 document_search_checks = 7, document_search_incident_pending = false
             WHERE id = '{id}'
             """);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'");
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await module.CheckSearchReadinessAsync(10);
        Assert.Equal("Missed", await AdminScalarAsync<string>(
            $"SELECT document_search_state FROM records.attachments WHERE id = '{id}'"));
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_search_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment_search:{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
        // A pending marker left by a failed Incident delivery is retried without a new audit.
        await AdminExecuteAsync(
            $"UPDATE records.attachments SET document_search_incident_pending = true WHERE id = '{id}'");
        await module.CheckSearchReadinessAsync(10);
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_search_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_search_missed'"));
    }

    [Fact]
    public async Task Integrity_drift_is_reported_and_tampered_bytes_are_not_served()
    {
        await using var mayan = await StartMayanHostAsync();
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await Eventually.WaitAsync(async () => await AttachmentStateAsync(seed.Amira, id) == "Stored",
            $"Attachment {id} to store");
        mayan.Mayan.CorruptDownload = true;
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'");
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        Assert.True(await module.CheckIntegrityAsync(10) >= 1);
        var after = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'");
        Assert.True(after > before, "integrity drift must append an audit row");
        Assert.True(await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment:{id}:integrity'") == 1);
        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);
    }

    [Fact]
    public async Task Missing_mayan_file_on_download_reports_drift_and_returns_503()
    {
        var fake = new FakeMayanClient();
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false);
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await PushUntilStoredAsync(module, id);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'");
        fake.MissingFile = true;
        using var download = await seed.Amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/attachments/{id}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);
        Assert.Equal("document_store_unavailable", (await JsonAsync(download)).GetProperty("code").GetString());
        Assert.Equal("Drift", await AdminScalarAsync<string>(
            $"SELECT document_integrity_state FROM records.attachments WHERE id = '{id}'"));
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_checked_at IS NOT NULL FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment:{id}:integrity'"));
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_incident_pending FROM records.attachments WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Integrity_check_marks_missing_file_drift_and_continues_other_rows()
    {
        var fake = new FakeMayanClient();
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false);
        using var seed = await SeedAsync(mayan.Host);
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        var first = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await PushUntilStoredAsync(module, first);
        var second = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        await PushUntilStoredAsync(module, second);
        var firstDocumentId = await AdminScalarAsync<long>(
            $"SELECT document_id::bigint FROM records.attachments WHERE id = '{first}'");
        fake.MissingFileIds.Add(firstDocumentId);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'");
        Assert.True(await module.CheckIntegrityAsync(10) >= 2);
        Assert.Equal("Drift", await AdminScalarAsync<string>(
            $"SELECT document_integrity_state FROM records.attachments WHERE id = '{first}'"));
        Assert.Equal("Ok", await AdminScalarAsync<string>(
            $"SELECT document_integrity_state FROM records.attachments WHERE id = '{second}'"));
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_checked_at IS NOT NULL FROM records.attachments WHERE id = '{second}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment:{first}:integrity'"));
    }

    [Fact]
    public async Task Integrity_incident_outage_keeps_pending_and_retries_without_duplicate_audit()
    {
        var fake = new FakeMayanClient();
        var sink = new FaultingIncidentSink(fixture.Factory.Services.GetRequiredService<IDocumentIncidentSink>())
        {
            Fail = true,
        };
        await using var mayan = await StartMayanHostAsync(fake, pushWorker: false, extra: services =>
        {
            services.RemoveAll<IDocumentIncidentSink>();
            services.AddSingleton<IDocumentIncidentSink>(sink);
        });
        using var seed = await SeedAsync(mayan.Host);
        var id = await UploadAsync(seed.Amira, seed.RecordId, "disclosure", Pdf());
        var module = mayan.Host.Services.GetRequiredService<IDocumentPushes>();
        await PushUntilStoredAsync(module, id);
        var before = await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'");
        fake.MissingFile = true;
        await module.CheckIntegrityAsync(10);
        Assert.Equal("Drift", await AdminScalarAsync<string>(
            $"SELECT document_integrity_state FROM records.attachments WHERE id = '{id}'"));
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_checked_at IS NOT NULL FROM records.attachments WHERE id = '{id}'"));
        Assert.True(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'"));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment:{id}:integrity'"));
        sink.Fail = false;
        await module.CheckIntegrityAsync(10);
        Assert.False(await AdminScalarAsync<bool>(
            $"SELECT document_integrity_incident_pending FROM records.attachments WHERE id = '{id}'"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE kind = 'attachment_document' AND source_key = 'attachment:{id}:integrity'"));
        Assert.Equal(before + 1, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'attachment.document_integrity_drift'"));
    }

    // --- Requests ------------------------------------------------------------

    private static async Task QueueForMayanAsync(IDocumentPushes module, Guid id)
    {
        await Eventually.WaitAsync(async () => await AdminScalarAsync<string>(
                $"SELECT scan_state FROM records.attachments WHERE id = '{id}'") == "Clean",
            $"Attachment {id} to be Clean");
        await module.BackfillAsync(20);
        await Eventually.WaitAsync(async () => await AdminScalarAsync<long>(
                "SELECT count(*) FROM records.attachment_document_operations WHERE attachment_id = $1 AND state = 'Pending'", id) == 1,
            $"Attachment {id} to be queued for Mayan");
    }

    private static async Task PushUntilStoredAsync(IDocumentPushes module, Guid id)
    {
        await QueueForMayanAsync(module, id);
        await Eventually.WaitAsync(async () =>
        {
            await module.PushNextAsync();
            return await AdminScalarAsync<string>(
                $"SELECT document_state FROM records.attachments WHERE id = '{id}'") == "Stored";
        }, $"Attachment {id} to be stored in Mayan");
    }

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
    private readonly Dictionary<(long DocumentId, long FileId), byte[]> files = new();
    private readonly Dictionary<long, DocType> types = new();
    private readonly Dictionary<long, string> metadata = new();
    private readonly Dictionary<string, long> metadataTypeIds = new(StringComparer.Ordinal);
    private readonly HashSet<(long DocumentId, long TypeId)> attached = [];
    private long nextDoc = 100;
    private long nextFile = 100000;
    private long nextVersion = 200000;
    private long nextType = 1;
    private long nextMetadataType = 1;
    private int ocrCalls;

    public bool Unavailable { get; set; }
    public bool CorruptDownload { get; set; }
    public bool LoseFirstUploadReply { get; set; }
    public bool DriftRetention { get; set; }
    public bool HideSearch { get; set; }
    public bool MissingFile { get; set; }
    public int FileReadyDelayPolls { get; set; }
    private readonly Dictionary<long, int> pendingFilePolls = new();
    public HashSet<long> MissingFileIds { get; } = [];
    public int LabelDelayChecks { get; set; }
    public bool PagePreviewFails { get; set; }
    public TaskCompletionSource? FindGate { get; set; }
    public TaskCompletionSource FindEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? UploadGate { get; set; }
    public TaskCompletionSource UploadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource LostReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DownloadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? OcrGate { get; set; }
    public IReadOnlyList<MayanSearchHit> LeadingSearchHits { get; set; } = [];
    public int UploadCalls { get; private set; }
    public int EnsureDocumentTypeCalls { get; private set; }
    public int DownloadCalls { get; private set; }
    public List<(long DocumentId, long VersionId)> PagePreviewCalls { get; } = [];
    public int StoredDocuments { get { lock (gate) return documents.Count; } }
    public const string OcrText = "البوصلة compass sextant";

    private sealed record Doc(long Id, string Label, byte[] Bytes, long TypeId, long FileId, long VersionId);
    private sealed record DocType(long Id, string Label);

    private void Check()
    {
        if (Unavailable) throw new DocumentNotSentException("Mayan is down.");
    }

    public Task<MayanDocumentType> EnsureDocumentTypeAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            EnsureDocumentTypeCalls++;
            var label = $"Genesis {applicationId:N}";
            // Pinned Mayan rejects a second POST for the same label with HTTP 400 (T24/#137).
            if (types.Values.Any(type => type.Label == label))
                throw new DocumentStoreUnavailableException("Document type with this Label already exists.");
            var id = nextType++;
            types[id] = new DocType(id, label);
            return Task.FromResult(new MayanDocumentType(id, types[id].Label, !DriftRetention));
        }
    }

    public void SeedDocumentType(Guid applicationId, long id)
    {
        lock (gate)
        {
            types[id] = new DocType(id, $"Genesis {applicationId:N}");
            nextType = Math.Max(nextType, id + 1);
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
            files[(id, id + 1000)] = bytes.ToArray();
            if (FileReadyDelayPolls > 0) pendingFilePolls[id] = FileReadyDelayPolls;
            UploadCalls++;
        }
        if (LoseFirstUploadReply)
        {
            LoseFirstUploadReply = false;
            LostReply.TrySetResult();
            throw new DocumentStoreUnavailableException("Lost the upload reply after Mayan accepted it.");
        }
        if (UploadGate is { } uploadGate)
        {
            UploadEntered.TrySetResult();
            return WaitForGateAsync(id, uploadGate);
        }
        return Task.FromResult(id);
    }

    private static async Task<long> WaitForGateAsync(long id, TaskCompletionSource gate)
    {
        await gate.Task;
        return id;
    }

    public Task<MayanDocumentInfo?> GetDocumentAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var doc)) return Task.FromResult<MayanDocumentInfo?>(null);
            if (pendingFilePolls.TryGetValue(documentId, out var remaining) && remaining > 0)
            {
                pendingFilePolls[documentId] = remaining - 1;
                return Task.FromResult<MayanDocumentInfo?>(new MayanDocumentInfo(doc.Id, doc.Label, null, null));
            }
            return Task.FromResult<MayanDocumentInfo?>(new MayanDocumentInfo(doc.Id, doc.Label, doc.FileId, doc.VersionId));
        }
    }

    public void ReleaseFiles()
    {
        lock (gate) pendingFilePolls.Clear();
    }

    public async Task<MayanDocumentInfo?> FindByLabelAsync(string label,
        CancellationToken cancellationToken = default)
    {
        Check();
        if (FindGate is { } findGate)
        {
            FindEntered.TrySetResult();
            await findGate.Task.WaitAsync(cancellationToken);
        }
        lock (gate)
        {
            var doc = documents.Values.FirstOrDefault(candidate => candidate.Label == label);
            if (doc is null) return null;
            if (LabelDelayChecks > 0)
            {
                LabelDelayChecks--;
                return null;
            }
            return new MayanDocumentInfo(doc.Id, doc.Label, doc.FileId, doc.VersionId);
        }
    }

    public long SeedDocument(long documentTypeId, string label, byte[] bytes)
    {
        lock (gate)
        {
            var id = nextDoc++;
            documents[id] = new Doc(id, label, bytes.ToArray(), documentTypeId, id + 1000, id + 2000);
            files[(id, id + 1000)] = bytes.ToArray();
            return id;
        }
    }

    // T15: simulate a remote version change; the previously recorded file stays downloadable
    // under its own file id (as Mayan keeps old versions) while the active pointers move.
    public void ChangeActiveVersion(long documentId, byte[] bytes)
    {
        lock (gate)
        {
            if (!documents.TryGetValue(documentId, out var doc))
                throw new InvalidOperationException("Unknown document.");
            var fileId = nextFile++;
            var versionId = nextVersion++;
            files[(documentId, fileId)] = bytes.ToArray();
            documents[documentId] = doc with { Bytes = bytes.ToArray(), FileId = fileId, VersionId = versionId };
        }
    }

    public Task<byte[]> DownloadFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default)
    {
        Check();
        DownloadEntered.TrySetResult();
        lock (gate)
        {
            DownloadCalls++;
            if (MissingFile || MissingFileIds.Contains(documentId)
                || !documents.ContainsKey(documentId) || !files.TryGetValue((documentId, fileId), out var stored))
                throw new DocumentFileMissingException("Mayan file not found.");
            var bytes = stored.ToArray();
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

    public Task<byte[]?> PagePreviewAsync(long documentId, long versionId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate) PagePreviewCalls.Add((documentId, versionId));
        if (PagePreviewFails || pageNumber < 1 || !documents.ContainsKey(documentId))
            return Task.FromResult<byte[]?>(null);
        return Task.FromResult<byte[]?>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    public Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        Check();
        IReadOnlyList<MayanVersionInfo> versions =
            [new MayanVersionInfo(documentId + 2000, DateTimeOffset.UtcNow, "", true)];
        return Task.FromResult(versions);
    }

    public async Task<string> OcrTextAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default)
    {
        Check();
        if (OcrGate is { } gate)
        {
            if (Interlocked.Increment(ref ocrCalls) >= 2) gate.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }
        return OcrText;
    }

    public Task<IReadOnlyList<MayanSearchHit>> SearchAsync(string query, int take,
        long? documentTypeId = null, CancellationToken cancellationToken = default)
    {
        Check();
        lock (gate)
        {
            IReadOnlyList<MayanSearchHit> hits = LeadingSearchHits
                .Concat((HideSearch ? [] : documents.Values
                    .Where(doc => documentTypeId is null || doc.TypeId == documentTypeId)
                    .Where(doc => doc.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || OcrText.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .Select(doc => new MayanSearchHit(doc.Id, doc.Label)))
                .Take(take)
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
                new MayanRetention(
                    DriftRetention ? 30 : null, null, DriftRetention ? 30 : null, null),
                [new MayanSignature("sig-1", "sig.gpg", "valid")]);
            return Task.FromResult(details);
        }
    }
}

internal sealed class FaultingAudit(IAudit inner) : IAudit
{
    public string? FailEvent { get; set; }

    public Task Record(AuditEvent auditEvent) => inner.Record(auditEvent);

    public Task<long> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        if (FailEvent == auditEvent.EventType)
            throw new AuditUnavailableException(new InvalidOperationException("Injected audit outage."));
        return inner.RecordAsync(connection, transaction, auditEvent, cancellationToken);
    }
}

internal sealed class FaultingIncidentSink(IDocumentIncidentSink inner) : IDocumentIncidentSink
{
    public bool Fail { get; set; }

    public Task OpenAsync(Guid applicationId, string sourceKey, int attempt, string outcome,
        string errorCode, CancellationToken cancellationToken = default) =>
        Fail
            ? Task.FromException(new InvalidOperationException("Injected Incident sink outage."))
            : inner.OpenAsync(applicationId, sourceKey, attempt, outcome, errorCode, cancellationToken);
}
