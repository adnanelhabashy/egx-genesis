using System.Security.Cryptography;
using System.Text.Json;
using EgxGenesis.Api.Tests.Attachments;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using MigrationRunner = EgxGenesis.Worker.MigrationRunner;

namespace EgxGenesis.Api.Tests.Signatures;

/// <summary>T8 end-to-end gates (ADR-0060): the 3 placement modes, Signed Copy as a new
/// private Mayan document with the original unchanged and its hash verified, Arabic page
/// content preserved, non-PDF/encrypted/active-content/hidden/reassigned refusals audited,
/// owner-only encrypted Saved Signature Images, idempotent retry, and the Signature Record
/// appended last so a failed append rolls the outcome and resume back.</summary>
[Collection("Postgres")]
public sealed class SignatureStepTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required ThrowawayDatabase Db { get; init; }
        public required ServiceProvider Services { get; init; }
        public required FakeMayanClient Mayan { get; init; }
        public required FailingAttachmentStore Store { get; init; }
        public required bool Archives { get; init; }
        public required IWorkflows Workflows { get; init; }
        public required ISignatures Signatures { get; init; }
        public required Guid ApplicationId { get; init; }
        public required Guid ActorId { get; init; }
        public required Guid OtherActorId { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    /// <summary>The object store, refusing to write document copies while told to.</summary>
    private sealed class FailingAttachmentStore : IAttachmentStore
    {
        private readonly InMemoryAttachmentStore inner = new();
        public bool RefuseDocuments { get; set; }

        public Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default) =>
            RefuseDocuments && key.StartsWith("documents/", StringComparison.Ordinal)
                ? throw new IOException("The object store is down.")
                : inner.PutAsync(key, content, cancellationToken);

        public Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default) =>
            inner.OpenAsync(key, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(key, cancellationToken);
    }

    private static async Task<Harness> StartAsync(int? fileReadyTimeoutMs = null, int? fileReadyPollMs = null,
        bool archives = true)
    {
        var db = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);
        var mayan = new FakeMayanClient();
        var store = new FailingAttachmentStore();
        var provider = BuildServices(db, mayan, store, archives, fileReadyTimeoutMs, fileReadyPollMs);
        var applicationId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var other = Guid.NewGuid();
        await SeedApplicationAsync(db, applicationId, actor, other);
        return new Harness
        {
            Db = db, Services = provider, Mayan = mayan, Store = store, Archives = archives,
            Workflows = provider.GetRequiredService<IWorkflows>(),
            Signatures = provider.GetRequiredService<ISignatures>(),
            ApplicationId = applicationId, ActorId = actor, OtherActorId = other,
        };
    }

    private static ServiceProvider BuildServices(ThrowawayDatabase db, FakeMayanClient mayan,
        IAttachmentStore store, bool archives, int? fileReadyTimeoutMs = null, int? fileReadyPollMs = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mayan:BaseUrl"] = archives ? "http://mayan.test" : "",
            ["Mayan:Username"] = "genesis-service",
            ["Mayan:Password"] = "test-only-password",
            ["Mayan:SourceId"] = "1",
            ["Mayan:OcrLanguage"] = "ara+eng",
            ["Secrets:SignatureImageKey"] = Convert.ToBase64String(
                Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
            ["Signatures:ImageKeyReference"] = "SignatureImageKey",
            ["Signatures:FileReadyTimeoutMs"] = fileReadyTimeoutMs?.ToString(),
            ["Signatures:FileReadyPollMs"] = fileReadyPollMs?.ToString(),
        }).Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddAccessModule(_ => RoleConnection(db, "access"))
            .AddRecordsModule(_ => RoleConnection(db, "records"))
            .AddApplicationsModule(_ => RoleConnection(db, "applications"), _ => RoleConnection(db, "app"))
            .AddAuditModule(_ => RoleConnection(db, "audit"))
            .AddWorkflowsModule(_ => RoleConnection(db, "workflows"), _ => RoleConnection(db, "app"))
            .AddSingleton(store)
            .AddSingleton<ISecretStore>(new ConfigurationSecretStore(config));
        services.AddDocumentStore(_ => RoleConnection(db, "records"), (_, key) => config[key]);
        services.RemoveAll<IMayanClient>();
        services.AddSingleton<IMayanClient>(mayan);
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> SeedTaskAsync(Harness harness, byte[] sourceBytes,
        string contentType = "application/pdf", string fileName = "disclosure.pdf",
        string signatureJson = """{"enabled":true,"field":"document","methods":["draw","saved-image"],"placementMode":"tap"}""",
        string fieldAccess = "{}", Guid? assignee = null)
    {
        var applicationId = harness.ApplicationId;
        var actor = assignee ?? harness.ActorId;
        var recordId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sha = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        var storageKey = $"clean/{applicationId:N}/{attachmentId:N}";
        var docId = harness.Archives ? harness.Mayan.SeedDocument(1, $"orig-{attachmentId:N}", sourceBytes) : 0;
        if (!harness.Archives) await harness.Store.PutAsync(storageKey, new MemoryStream(sourceBytes));
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            """
            INSERT INTO records.business_records (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, 'Disclosure', jsonb_build_object('document', $3::text, 'note', 'Filed'), 1, 1)
            """, recordId, applicationId, attachmentId);
        await ExecuteAsync(admin,
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, declared_content_type, stored_content_type,
                 size_bytes, sha256, scan_state, storage_key, uploaded_by, partner_owner_id,
                 document_id, document_file_id, document_state)
            VALUES ($1, $2, $3, 'document', $4, $5, $5, $6, $7, 'Clean', $8, $9, NULL,
                    nullif($10::bigint, 0), CASE WHEN $10::bigint <> 0 THEN $10::bigint + 1000 END,
                    CASE WHEN $10::bigint <> 0 THEN 'Stored' ELSE 'None' END)
            """, attachmentId, applicationId, recordId, fileName, contentType, sourceBytes.LongLength,
            sha, storageKey, harness.ActorId, docId);
        await ExecuteAsync(admin,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes,
                 comment_required_outcomes, field_access, signature)
            VALUES ($1, $2, $3, 'Sign disclosure', 'Pending', $4, 'activity-1', 'execution-1',
                    'review', 1, $5, '{Accept,Reject}', '{Reject}', $6::jsonb, $7::jsonb)
            """, taskId, applicationId, actor, $"instance-{taskId:N}", recordId, fieldAccess, signatureJson);
        return taskId;
    }

    private static async Task SeedApplicationAsync(ThrowawayDatabase db, Guid applicationId, Guid actor,
        Guid other)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        const string form =
            """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note"},{"type":"attachment","key":"document","label":"Document","input":true}]}""";
        const string model =
            """{"fields":[{"name":"note","type":"string"},{"name":"document","type":"attachment"}]}""";
        await ExecuteAsync(admin,
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, $2, 'Signature Test', 1)",
            applicationId, $"sig-{applicationId:N}");
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'review', 1, 0, $2::jsonb, $3)
            """, applicationId, form, actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1,
                    '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"review","version":1}],"workflows":[]}'::jsonb,
                    $2)
            """, applicationId, actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
            VALUES ($1, 'Disclosure', 1, $2::jsonb, $3)
            """, applicationId, model, actor);
        await ExecuteAsync(admin,
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2), ($1, $3)",
            applicationId, actor, other);
        await ExecuteAsync(admin,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'clerk')",
            applicationId);
        await ExecuteAsync(admin,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'clerk', 'read', 'Disclosure', ''),
                   ($1, 'clerk', 'read', 'Disclosure', 'note'),
                   ($1, 'clerk', 'write', 'Disclosure', 'note'),
                   ($1, 'clerk', 'read', 'Disclosure', 'document')
            """, applicationId);
        await ExecuteAsync(admin,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'clerk', 'user', $2::text), ($1, 'clerk', 'user', $3::text)
            """, applicationId, actor.ToString(), other.ToString());
    }

    private static SignatureSubmission Drawn(Guid intentId) => new(SignatureMethods.Draw,
        Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: intentId);

    [Fact]
    public async Task Signing_without_an_archive_keeps_the_signed_copy_in_the_object_store()
    {
        await using var harness = await StartAsync(archives: false);
        var original = SignatureTestData.RealArabicPdf();
        var taskId = await SeedTaskAsync(harness, original, fileName: "arabic.pdf");

        // No store draws the page here, so the browser gets the PDF it will draw itself.
        var page = await PreviewAsync(harness, taskId);
        Assert.Equal("application/pdf", page.ContentType);
        Assert.Equal(original, page.Bytes);
        var missing = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ActorId, [], SignaturePdf.Inspect(original).PageCount + 1);
        Assert.Equal(AttachmentOutcome.NotFound, missing.Outcome);

        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId, harness.ActorId,
            [], 1, HumanTaskOutcomes.Accept, signature: Drawn(page.IntentId!.Value), actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

        var copy = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId, harness.ActorId, []);
        Assert.Equal(AttachmentOutcome.Ok, copy.Outcome);
        Assert.Equal(SignatureTestData.RenderedArabicText(original),
            SignatureTestData.RenderedArabicText(copy.Bytes!));
        var record = await harness.Signatures.GetRecordAsync(harness.ApplicationId, taskId, HumanTaskOutcomes.Accept);
        Assert.Equal(record!.SignedSha256, Convert.ToHexStringLower(SHA256.HashData(copy.Bytes!)));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), record.OriginalSha256);
        var stranger = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId, Guid.NewGuid(), []);
        Assert.Equal(AttachmentOutcome.NotFound, stranger.Outcome);
        Assert.Equal(0, harness.Mayan.UploadCalls + harness.Mayan.DownloadCalls);
    }

    [Fact]
    public async Task Without_an_archive_a_replaced_source_is_refused()
    {
        await using var harness = await StartAsync(archives: false);
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        await ReplaceRecordAttachmentAsync(harness, taskId,
            SignatureTestData.Pdf(1, "BT /F1 12 Tf 72 720 Td (Replacement) Tj ET"));
        var refused = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId, harness.ActorId, [], 1,
            HumanTaskOutcomes.Accept, signature: Drawn(intentId));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, refused.Status);
        Assert.Equal("signature_source_changed", refused.Error);
    }

    [Fact]
    public async Task Without_an_archive_a_failed_save_leaves_the_task_open_and_a_retry_signs()
    {
        await using var harness = await StartAsync(archives: false);
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        harness.Store.RefuseDocuments = true;
        var failed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId, harness.ActorId, [], 1,
            HumanTaskOutcomes.Accept, signature: Drawn(intentId));
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, failed.Status);
        harness.Store.RefuseDocuments = false;
        var retried = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId, harness.ActorId, [], 1,
            HumanTaskOutcomes.Accept, signature: Drawn(intentId));
        Assert.Equal(TaskCompletionStatus.Completed, retried.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Signed_copies_stay_readable_after_the_archive_is_switched(bool signedWithArchive)
    {
        await using var harness = await StartAsync(archives: signedWithArchive);
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId, harness.ActorId, [], 1,
            HumanTaskOutcomes.Accept, signature: Drawn(intentId));
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var before = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId, harness.ActorId, []);

        // A new archive knows nothing of the copies made before it.
        await using var switched = BuildServices(harness.Db, new FakeMayanClient(), harness.Store, !signedWithArchive);
        var after = await switched.GetRequiredService<IWorkflows>().GetSignedCopyAsync(harness.ApplicationId,
            taskId, harness.ActorId, []);
        Assert.Equal(AttachmentOutcome.Ok, after.Outcome);
        Assert.Equal(before.Bytes, after.Bytes);
    }

    [Fact]
    public async Task Signing_reuses_the_existing_mayan_document_type_without_reposting_it()
    {
        await using var harness = await StartAsync();
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        harness.Mayan.SeedDocumentType(harness.ApplicationId, 1);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            """
            INSERT INTO records.mayan_document_types (application_id, document_type_id)
            VALUES ($1, 1) ON CONFLICT (application_id) DO NOTHING
            """, harness.ApplicationId);
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw,
                Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: intentId),
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(0, harness.Mayan.EnsureDocumentTypeCalls);
    }

    [Fact]
    public async Task First_signing_waits_for_async_mayan_file_readiness_and_retry_after_timeout_has_no_duplicate()
    {
        await using var harness = await StartAsync(fileReadyTimeoutMs: 500, fileReadyPollMs: 10);
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw,
            Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: intentId);
        var storedBefore = harness.Mayan.StoredDocuments;

        // A short delay succeeds on the first attempt (bounded polling).
        harness.Mayan.FileReadyDelayPolls = 3;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(storedBefore + 1, harness.Mayan.StoredDocuments);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal("Committed", await ScalarAsync<string>(admin,
            "SELECT state FROM records.signature_operations WHERE human_task_id = $1", taskId));

        // A still-reading document times out safely; retry uses the same document (no duplicate).
        harness.Mayan.FileReadyDelayPolls = 0;
        var slowTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(2));
        var slowIntent = (await PreviewAsync(harness, slowTask)).IntentId!.Value;
        var slowSubmission = new SignatureSubmission(SignatureMethods.Draw,
            Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: slowIntent);
        var uploadsBefore = harness.Mayan.UploadCalls;
        var storedSlow = harness.Mayan.StoredDocuments;
        harness.Mayan.FileReadyDelayPolls = 1000;
        var unavailable = await harness.Workflows.CompleteTask(harness.ApplicationId, slowTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: slowSubmission,
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, unavailable.Status);
        Assert.Equal(uploadsBefore + 1, harness.Mayan.UploadCalls);
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", slowTask));
        harness.Mayan.ReleaseFiles();
        var retried = await harness.Workflows.CompleteTask(harness.ApplicationId, slowTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: slowSubmission,
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, retried.Status);
        Assert.Equal(uploadsBefore + 1, harness.Mayan.UploadCalls);
        Assert.Equal(storedSlow + 1, harness.Mayan.StoredDocuments);
    }

    [Fact]
    public async Task Three_placement_modes_produce_a_new_signed_document_and_keep_the_original()
    {
        await using var harness = await StartAsync();
        var html = SignatureTestData.ValidPng();
        var drawn = Convert.ToBase64String(html);
        var cases = new (string Json, int? Page, double? X, double? Y, string Mode, int ExpectPage,
            double ExpectX, double ExpectY)[]
        {
            ("""{"enabled":true,"field":"document","methods":["draw"],"placementMode":"tap"}""", 2, 0.25, 0.35, "tap", 2, 0.25, 0.35),
            ("""{"enabled":true,"field":"document","methods":["draw"],"placementMode":"fixed","page":1,"x":0.8,"y":0.15}""", 2, 0.1, 0.1, "fixed", 1, 0.8, 0.15),
            ("""{"enabled":true,"field":"document","methods":["draw"],"placementMode":"last-page"}""", 1, 0.2, 0.2, "last-page", 2, 0.5, 0.9),
        };
        var originalPdf = SignatureTestData.Pdf(2, "BT /F1 12 Tf 72 720 Td (First page) Tj ET",
            "BT /F1 12 Tf 72 700 Td (Second page) Tj ET");
        var originalSha = Convert.ToHexStringLower(SHA256.HashData(originalPdf));
        foreach (var item in cases)
        {
            var taskId = await SeedTaskAsync(harness, originalPdf, signatureJson: item.Json);
            var step = await harness.Workflows.GetTaskAsync(harness.ApplicationId, taskId, harness.ActorId, []);
            Assert.NotNull(step);
            Assert.Equal("ready", step!.SignatureState!.State);
            Assert.Equal(2, step.SignatureState.PageCount);
            var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
            var uploadsBefore = harness.Mayan.UploadCalls;
            var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
                harness.ActorId, [], 1, HumanTaskOutcomes.Accept, data: null, comment: null,
                signature: new SignatureSubmission(SignatureMethods.Draw, drawn, null, item.Page, item.X,
                    item.Y, intentId), actorDisplayName: "Sara Adel");
            Assert.Equal(TaskCompletionStatus.Completed, completed.Status);

            var record = await harness.Signatures.GetRecordAsync(harness.ApplicationId, taskId,
                HumanTaskOutcomes.Accept);
            Assert.NotNull(record);
            Assert.Equal(item.Mode, record!.Placement.Mode);
            Assert.Equal(item.ExpectPage, record.Placement.Page);
            Assert.Equal(item.ExpectX, record.Placement.CentreX, 3);
            Assert.Equal(item.ExpectY, record.Placement.CentreY, 3);
            Assert.Equal(uploadsBefore + 1, harness.Mayan.UploadCalls);
            Assert.Equal(originalSha, record.OriginalSha256);

            // The original Attachment row and its Mayan bytes are unchanged; the Signed Copy is
            // a new document with its own verified SHA-256 and passes the type gate.
            var signedBytes = await harness.Mayan.DownloadFileAsync(long.Parse(record.SignedDocumentId),
                long.Parse(record.SignedFileId), SignaturePdf.MaxBytes);
            Assert.Equal(record.SignedSha256, Convert.ToHexStringLower(SHA256.HashData(signedBytes)));
            Assert.NotEqual(originalSha, record.SignedSha256);
            Assert.NotEqual(record.SignedDocumentId, record.OriginalDocumentId);
            var check = AttachmentContent.Check(signedBytes);
            Assert.Equal(AttachmentCheckOutcome.Ok, check.Outcome);
            Assert.Equal("application/pdf", check.ContentType);
            Assert.Equal(2, SignaturePdf.Inspect(signedBytes).PageCount);
            await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
            await admin.OpenAsync();
            Assert.Equal(originalSha, await ScalarAsync<string>(admin,
                "SELECT sha256 FROM records.attachments WHERE id = $1", record.AttachmentId));
            var originalStored = await harness.Mayan.DownloadFileAsync(long.Parse(record.OriginalDocumentId!),
                long.Parse(record.OriginalFileId!), SignaturePdf.MaxBytes);
            Assert.Equal(originalSha, Convert.ToHexStringLower(SHA256.HashData(originalStored)));
            Assert.Equal(originalPdf.Length, originalStored.Length);
            Assert.Equal("Completed", await ScalarAsync<string>(admin,
                "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        }
    }

    [Fact]
    public async Task Refusals_non_pdf_encrypted_active_content_hidden_reassigned_audited_and_task_stays_open()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn);
        var nonPdfTask = await SeedTaskAsync(harness, SignatureTestData.ValidPng(), "image/png", "photo.png");
        var step = await harness.Workflows.GetTaskAsync(harness.ApplicationId, nonPdfTask,
            harness.ActorId, []);
        Assert.Equal("non_pdf", step!.SignatureState!.State);
        var refused = await harness.Workflows.CompleteTask(harness.ApplicationId, nonPdfTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureRefused, refused.Status);
        Assert.Equal("signature_non_pdf", refused.Error);

        var encrypted = SignatureTestData.EncryptedPdf();
        var encryptedTask = await SeedTaskAsync(harness, encrypted);
        var encryptedIntent = (await PreviewAsync(harness, encryptedTask)).IntentId!.Value;
        var encryptedRefused = await harness.Workflows.CompleteTask(harness.ApplicationId, encryptedTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: encryptedIntent));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, encryptedRefused.Status);
        Assert.Equal("signature_pdf_encrypted", encryptedRefused.Error);

        var active = SignatureTestData.PdfWithCatalog("/OpenAction << /S /JavaScript /JS (x) >>");
        var activeTask = await SeedTaskAsync(harness, active);
        var activeIntent = (await PreviewAsync(harness, activeTask)).IntentId!.Value;
        var activeRefused = await harness.Workflows.CompleteTask(harness.ApplicationId, activeTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: activeIntent));
        Assert.Equal("signature_pdf_active_content", activeRefused.Error);

        var hiddenTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(1),
            fieldAccess: """{"document":"hidden"}""");
        var hiddenRefused = await harness.Workflows.CompleteTask(harness.ApplicationId, hiddenTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal("signature_field_hidden", hiddenRefused.Error);

        var reassignedTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        await using (var admin = new NpgsqlConnection(harness.Db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin,
                "UPDATE workflows.human_tasks SET assignee_id = $1 WHERE id = $2",
                harness.OtherActorId, reassignedTask);
        }
        var wrongUser = await harness.Workflows.CompleteTask(harness.ApplicationId, reassignedTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.Denied, wrongUser.Status);
        var otherRefused = await harness.Workflows.CompleteTask(harness.ApplicationId, reassignedTask,
            harness.OtherActorId, [], 1, HumanTaskOutcomes.Accept, signature: null);
        Assert.Equal(TaskCompletionStatus.SignatureRequired, otherRefused.Status);

        await using (var admin = new NpgsqlConnection(harness.Db.AdminConnectionString))
        {
            await admin.OpenAsync();
            Assert.Equal("Pending", await ScalarAsync<string>(admin,
                "SELECT state FROM workflows.human_tasks WHERE id = $1", nonPdfTask));
            var refusedAudit = await ScalarAsync<long>(admin,
                "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.refused'");
            Assert.True(refusedAudit >= 4);
            var recorded = await ScalarAsync<long>(admin,
                "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'");
            Assert.Equal(0L, recorded);
        }
        Assert.Equal(0, harness.Mayan.UploadCalls);
    }

    [Fact]
    public async Task Owner_only_saved_signature_image_is_encrypted_and_refused_for_another_user_or_after_delete()
    {
        await using var harness = await StartAsync();
        var png = SignatureTestData.PngWithText("Comment", "owner-secret");
        var saved = await harness.Signatures.SaveImageAsync(harness.ApplicationId, harness.ActorId, png);
        Assert.True(saved.Ok);
        Assert.NotNull(saved.Image);
        var imageId = saved.Image!.Id;

        await using (var admin = new NpgsqlConnection(harness.Db.AdminConnectionString))
        {
            await admin.OpenAsync();
            var cipher = await ScalarAsync<byte[]>(admin,
                "SELECT ciphertext FROM records.saved_signature_images WHERE id = $1", imageId);
            Assert.False(Contains(cipher, "owner-secret"u8.ToArray()));
            Assert.False(Contains(cipher, new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
        }
        var ownerView = await harness.Signatures.GetImageAsync(harness.ApplicationId, harness.ActorId, imageId);
        Assert.NotNull(ownerView);
        Assert.False(Contains(ownerView!.Bytes, "owner-secret"u8.ToArray()));
        Assert.Empty(await harness.Signatures.ListImagesAsync(harness.ApplicationId, harness.OtherActorId));
        Assert.Null(await harness.Signatures.GetImageAsync(harness.ApplicationId, harness.OtherActorId, imageId));
        Assert.False(await harness.Signatures.DeleteImageAsync(harness.ApplicationId, harness.OtherActorId, imageId));

        // Another user cannot apply the owner's saved image to their own task.
        var otherTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(1), assignee: harness.OtherActorId);
        var otherIntent = (await PreviewAsync(harness, otherTask, harness.OtherActorId)).IntentId!.Value;
        var crossUse = await harness.Workflows.CompleteTask(harness.ApplicationId, otherTask,
            harness.OtherActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.SavedImage, null, imageId,
                IntentId: otherIntent));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, crossUse.Status);
        Assert.Equal("signature_image_not_found", crossUse.Error);

        // The owner applies it successfully; the method is recorded.
        var ownerTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var ownerIntent = (await PreviewAsync(harness, ownerTask)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, ownerTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.SavedImage, null, imageId,
                IntentId: ownerIntent));
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var record = await harness.Signatures.GetRecordAsync(harness.ApplicationId, ownerTask, null);
        Assert.Equal(SignatureMethods.SavedImage, record!.Method);

        Assert.True(await harness.Signatures.DeleteImageAsync(harness.ApplicationId, harness.ActorId, imageId));
        var afterDeleteTask = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var afterDeleteIntent = (await PreviewAsync(harness, afterDeleteTask)).IntentId!.Value;
        var deleted = await harness.Workflows.CompleteTask(harness.ApplicationId, afterDeleteTask,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.SavedImage, null, imageId,
                IntentId: afterDeleteIntent));
        Assert.Equal("signature_image_not_found", deleted.Error);
    }

    [Fact]
    public async Task Idempotent_retry_and_audit_failure_rollback_reuse_the_one_signed_copy()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            "ALTER TABLE audit.audit_records ADD CONSTRAINT reject_signature_audit CHECK (event_type <> 'signature.recorded')");
        try
        {
            await Assert.ThrowsAsync<AuditUnavailableException>(() => harness.Workflows.CompleteTask(
                harness.ApplicationId, taskId, harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
                signature: submission));
        }
        finally
        {
            await ExecuteAsync(admin,
                "ALTER TABLE audit.audit_records DROP CONSTRAINT reject_signature_audit");
        }
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = $1", taskId));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
        var uploadsAfterRollback = harness.Mayan.UploadCalls;
        Assert.Equal(1, uploadsAfterRollback);

        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(uploadsAfterRollback, harness.Mayan.UploadCalls);

        // A second complete returns the stored completion and never creates a second copy or audit.
        var replay = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], completed.Revision, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.Completed, replay.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
        var details = await ScalarAsync<string>(admin,
            "SELECT details::text FROM audit.audit_records WHERE event_type = 'signature.recorded' LIMIT 1");
        using var document = JsonDocument.Parse(details);
        var root = document.RootElement;
        Assert.Equal("in-app", root.GetProperty("channel").GetString());
        Assert.Equal("draw", root.GetProperty("method").GetString());
        Assert.Equal("Sara Adel", root.GetProperty("actorName").GetString());
        Assert.Equal("Accept", root.GetProperty("outcome").GetString());

        var signed = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId,
            harness.ActorId, []);
        Assert.Equal(AttachmentOutcome.Ok, signed.Outcome);
        Assert.NotNull(signed.Bytes);
        Assert.Equal(SignaturePdfStatus.Ok, SignaturePdf.Inspect(signed.Bytes!).Status);
        // Another member without the task cannot fetch it.
        var stranger = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId,
            Guid.NewGuid(), []);
        Assert.Equal(AttachmentOutcome.NotFound, stranger.Outcome);
    }

    [Fact]
    public async Task Review_intent_refuses_replaced_record_attachment_between_preview_and_complete()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        await ReplaceRecordAttachmentAsync(harness, taskId,
            SignatureTestData.Pdf(1, "BT /F1 12 Tf 72 720 Td (Replacement) Tj ET"));

        var refused = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, refused.Status);
        Assert.Equal("signature_source_changed", refused.Error);
        Assert.Equal(0, harness.Mayan.UploadCalls);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
    }

    [Fact]
    public async Task Review_intent_refuses_remote_active_version_change_before_signing()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        var documentId = await ScalarAsync<long>(admin,
            """
            SELECT a.document_id::bigint FROM records.attachments a
            JOIN workflows.human_tasks t ON t.record_id = a.record_id AND t.application_id = a.application_id
            WHERE t.id = $1 AND a.field = 'document'
            """, taskId);
        Assert.NotEmpty(harness.Mayan.PagePreviewCalls);
        Assert.Equal(documentId + 2000, harness.Mayan.PagePreviewCalls[^1].VersionId);
        var previewCalls = harness.Mayan.PagePreviewCalls.Count;

        // The remote active version moves to a new file; the old pinned file stays readable.
        harness.Mayan.ChangeActiveVersion(documentId,
            SignatureTestData.Pdf(1, "BT /F1 12 Tf 72 720 Td (Changed remotely) Tj ET"));
        var changedPreview = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ActorId, [], 1);
        Assert.NotEqual(AttachmentOutcome.Ok, changedPreview.Outcome);
        Assert.Equal(previewCalls, harness.Mayan.PagePreviewCalls.Count);

        var refused = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, refused.Status);
        Assert.Equal("signature_source_changed", refused.Error);
        Assert.Equal(0, harness.Mayan.UploadCalls);
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
    }

    [Fact]
    public async Task Lost_upload_reply_and_delayed_label_index_reconcile_without_a_duplicate()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        harness.Mayan.LoseFirstUploadReply = true;
        harness.Mayan.LabelDelayChecks = 2;

        var first = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, first.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);

        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal("Reconciling", await ScalarAsync<string>(admin,
            "SELECT state FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.True(await ScalarAsync<bool>(admin,
            "SELECT upload_forwarded FROM records.signature_operations WHERE human_task_id = $1", taskId));

        // Two delayed label-index reads find nothing: fail closed, never a second create.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var waiting = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
                harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
            Assert.Equal(TaskCompletionStatus.SignatureUnavailable, waiting.Status);
            Assert.Equal(1, harness.Mayan.UploadCalls);
        }
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
        Assert.Equal("Committed", await ScalarAsync<string>(admin,
            "SELECT state FROM records.signature_operations WHERE human_task_id = $1", taskId));
    }

    [Fact]
    public async Task Concurrent_completions_commit_once_and_replay_the_winner()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Mayan.UploadGate = gate;

        var firstCall = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        await harness.Mayan.UploadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, second.Status);
        Assert.Equal("signature_in_progress", second.Error);
        gate.TrySetResult();
        var first = await firstCall;
        Assert.Equal(TaskCompletionStatus.Completed, first.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);

        var replay = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], first.Revision, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.Completed, replay.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
        Assert.Equal(2, await ScalarAsync<int>(admin,
            "SELECT revision FROM workflows.human_tasks WHERE id = $1", taskId));
    }

    [Fact]
    public async Task Stale_claim_writer_cannot_overwrite_the_committed_operation()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Mayan.UploadGate = gate;

        var firstCall = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        await harness.Mayan.UploadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            "UPDATE records.signature_operations SET claimed_at = now() - interval '10 minutes' WHERE human_task_id = $1",
            taskId);

        harness.Mayan.UploadGate = null;
        var winner = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, winner.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        var committedDoc = await ScalarAsync<string>(admin,
            "SELECT signed_document_id FROM records.signature_operations WHERE human_task_id = $1", taskId);
        var committedFile = await ScalarAsync<string>(admin,
            "SELECT signed_file_id FROM records.signature_operations WHERE human_task_id = $1", taskId);
        var committedSeq = await ScalarAsync<long>(admin,
            "SELECT claim_seq FROM records.signature_operations WHERE human_task_id = $1", taskId);
        Assert.Equal(2L, committedSeq);

        gate.TrySetResult();
        var stale = await firstCall;
        Assert.Equal(TaskCompletionStatus.StaleRevision, stale.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(committedDoc, await ScalarAsync<string>(admin,
            "SELECT signed_document_id FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(committedFile, await ScalarAsync<string>(admin,
            "SELECT signed_file_id FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(2L, await ScalarAsync<long>(admin,
            "SELECT claim_seq FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
    }

    [Fact]
    public async Task Stale_preparation_from_another_actor_or_revision_is_refused_after_reassignment()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            "ALTER TABLE audit.audit_records ADD CONSTRAINT reject_signature_audit CHECK (event_type <> 'signature.recorded')");
        try
        {
            await Assert.ThrowsAsync<AuditUnavailableException>(() => harness.Workflows.CompleteTask(
                harness.ApplicationId, taskId, harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
                signature: submission));
        }
        finally
        {
            await ExecuteAsync(admin,
                "ALTER TABLE audit.audit_records DROP CONSTRAINT reject_signature_audit");
        }
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(1, harness.Mayan.UploadCalls);

        await ReassignAsync(harness, taskId, harness.OtherActorId);
        var noPreview = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.OtherActorId, [], 2, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureRefused, noPreview.Status);
        Assert.Equal("signature_source_changed", noPreview.Error);
        Assert.Equal(1, harness.Mayan.UploadCalls);

        // Even with a fresh preview for Bob, Alice's committed preparation is not reused.
        await PreviewAsync(harness, taskId, harness.OtherActorId);
        var stale = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.OtherActorId, [], 2, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureRefused, stale.Status);
        Assert.Equal("signature_source_changed", stale.Error);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(harness.ActorId, await ScalarAsync<Guid>(admin,
            "SELECT actor_id FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(1, await ScalarAsync<int>(admin,
            "SELECT assignment_revision FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded'"));
        Assert.Equal("Pending", await ScalarAsync<string>(admin,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
    }

    [Fact]
    public async Task Signed_copy_requires_current_field_authorization_after_completion()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId),
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var allowed = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId,
            harness.ActorId, []);
        Assert.Equal(AttachmentOutcome.Ok, allowed.Outcome);

        var downloadsBefore = harness.Mayan.DownloadCalls;
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            """
            DELETE FROM access.role_permissions
            WHERE application_id = $1 AND role_name = 'clerk' AND action = 'read'
              AND entity = 'Disclosure' AND field = 'document'
            """, harness.ApplicationId);
        var revoked = await harness.Workflows.GetSignedCopyAsync(harness.ApplicationId, taskId,
            harness.ActorId, []);
        Assert.Equal(AttachmentOutcome.NotFound, revoked.Outcome);
        Assert.Equal(downloadsBefore, harness.Mayan.DownloadCalls);
    }

    [Fact]
    public async Task Real_rendered_arabic_pdf_keeps_pages_and_text_end_to_end()
    {
        await using var harness = await StartAsync();
        var original = SignatureTestData.RealArabicPdf();
        var originalSha = Convert.ToHexStringLower(SHA256.HashData(original));
        var arabicBefore = SignatureTestData.RenderedArabicText(original);
        Assert.NotEmpty(arabicBefore);
        var taskId = await SeedTaskAsync(harness, original, fileName: "arabic.pdf");
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw,
                Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: intentId),
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var record = await harness.Signatures.GetRecordAsync(harness.ApplicationId, taskId,
            HumanTaskOutcomes.Accept);
        Assert.NotNull(record);
        Assert.Equal(originalSha, record!.OriginalSha256);
        var signedBytes = await harness.Mayan.DownloadFileAsync(long.Parse(record.SignedDocumentId), long.Parse(record.SignedFileId),
            SignaturePdf.MaxBytes);
        Assert.Equal(record.SignedSha256, Convert.ToHexStringLower(SHA256.HashData(signedBytes)));
        var check = SignaturePdf.Inspect(signedBytes);
        Assert.Equal(SignaturePdfStatus.Ok, check.Status);
        Assert.Equal(SignaturePdf.Inspect(original).PageCount, check.PageCount);
        Assert.Equal(arabicBefore, SignatureTestData.RenderedArabicText(signedBytes));
        var originalStored = await harness.Mayan.DownloadFileAsync(long.Parse(record.OriginalDocumentId!),
            long.Parse(record.OriginalFileId!), SignaturePdf.MaxBytes);
        Assert.Equal(original.Length, originalStored.Length);
        Assert.Equal(originalSha, Convert.ToHexStringLower(SHA256.HashData(originalStored)));
    }

    [Fact]
    public async Task Review_intent_id_must_match_a_successful_preview_and_survives_failed_previews()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        async Task<long> IntentCountAsync() => await ScalarAsync<long>(admin,
            "SELECT count(*) FROM records.signature_intents WHERE application_id = $1 AND human_task_id = $2",
            harness.ApplicationId, taskId);

        // A failed preview records no intent.
        harness.Mayan.PagePreviewFails = true;
        var failed = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ActorId, [], 1);
        Assert.NotEqual(AttachmentOutcome.Ok, failed.Outcome);
        Assert.Equal(0L, await IntentCountAsync());

        harness.Mayan.PagePreviewFails = false;
        var firstIntent = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var secondIntent = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        Assert.NotEqual(firstIntent, secondIntent);
        Assert.Equal(2L, await IntentCountAsync());

        // A failed preview after a successful one neither records nor refreshes an intent.
        harness.Mayan.PagePreviewFails = true;
        var failedAgain = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ActorId, [], 1);
        Assert.NotEqual(AttachmentOutcome.Ok, failedAgain.Outcome);
        Assert.Equal(2L, await IntentCountAsync());
        harness.Mayan.PagePreviewFails = false;

        // Missing and unknown intent ids are refused before any claim or upload.
        var missing = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, missing.Status);
        Assert.Equal("signature_source_changed", missing.Error);
        var unknown = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: Guid.NewGuid()));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, unknown.Status);
        Assert.Equal("signature_source_changed", unknown.Error);
        Assert.Equal(0, harness.Mayan.UploadCalls);

        // An intent from an older assignment revision is refused; a fresh preview completes.
        await ExecuteAsync(admin,
            "UPDATE workflows.human_tasks SET revision = revision + 1 WHERE id = $1", taskId);
        var older = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 2, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: firstIntent));
        Assert.Equal(TaskCompletionStatus.SignatureRefused, older.Status);
        Assert.Equal("signature_source_changed", older.Error);
        Assert.Equal(0, harness.Mayan.UploadCalls);

        var freshIntent = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 2, HumanTaskOutcomes.Accept,
            signature: new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: freshIntent),
            actorDisplayName: "Sara Adel");
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
    }

    [Fact]
    public async Task Reclaim_race_after_forwarded_lost_response_never_creates_a_second_copy()
    {
        await using var harness = await StartAsync();
        var drawn = Convert.ToBase64String(SignatureTestData.ValidPng());
        var taskId = await SeedTaskAsync(harness, SignatureTestData.Pdf(1));
        var intentId = (await PreviewAsync(harness, taskId)).IntentId!.Value;
        var submission = new SignatureSubmission(SignatureMethods.Draw, drawn, IntentId: intentId);
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();

        // S pauses pre-upload: claim seq 1 exists, staged bytes are stored, not yet forwarded.
        var findGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Mayan.FindGate = findGate;
        var paused = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        await harness.Mayan.FindEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Mayan.FindGate = null;
        await ExecuteAsync(admin,
            "UPDATE records.signature_operations SET claimed_at = now() - interval '10 minutes' WHERE human_task_id = $1",
            taskId);
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT claim_seq FROM records.signature_operations WHERE human_task_id = $1", taskId));

        // The first reclaim (A) stalls before touching the row, so B can reclaim and forward.
        await ExecuteAsync(admin, "CREATE SEQUENCE records._t9_reclaim_enter_seq MINVALUE 1 START 1");
        await ExecuteAsync(admin,
            """
            CREATE FUNCTION records._t9_reclaim_gate_fn() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
              IF nextval('records._t9_reclaim_enter_seq') = 1 THEN
                PERFORM pg_sleep(2);
              END IF;
              RETURN NULL;
            END $$;
            """);
        await ExecuteAsync(admin,
            """
            CREATE TRIGGER t9_reclaim_gate BEFORE UPDATE ON records.signature_operations
              FOR EACH STATEMENT EXECUTE FUNCTION records._t9_reclaim_gate_fn();
            """);
        harness.Mayan.LoseFirstUploadReply = true;
        harness.Mayan.LabelDelayChecks = 3;

        var aCall = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission,
            actorDisplayName: "Sara Adel");
        var entered = false;
        for (var attempt = 0; attempt < 500 && !entered; attempt++)
        {
            entered = await ScalarAsync<bool>(admin,
                "SELECT is_called FROM records._t9_reclaim_enter_seq");
            if (!entered) await Task.Delay(10);
        }
        Assert.True(entered);

        var b = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ActorId, [], 1, HumanTaskOutcomes.Accept, signature: submission);
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, b.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal("Reconciling", await ScalarAsync<string>(admin,
            "SELECT state FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.True(await ScalarAsync<bool>(admin,
            "SELECT upload_forwarded FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal(2L, await ScalarAsync<long>(admin,
            "SELECT claim_seq FROM records.signature_operations WHERE human_task_id = $1", taskId));

        // A reclaims with a newer seq after B forwarded and lost the reply; it must not upload again.
        var a = await aCall;
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, a.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(2, harness.Mayan.StoredDocuments);
        Assert.Equal(3L, await ScalarAsync<long>(admin,
            "SELECT claim_seq FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.Equal("Reconciling", await ScalarAsync<string>(admin,
            "SELECT state FROM records.signature_operations WHERE human_task_id = $1", taskId));
        Assert.True(await ScalarAsync<bool>(admin,
            "SELECT upload_forwarded FROM records.signature_operations WHERE human_task_id = $1", taskId));

        findGate.TrySetResult();
        var setup = await paused;
        Assert.Equal(TaskCompletionStatus.SignatureUnavailable, setup.Status);
        Assert.Equal(1, harness.Mayan.UploadCalls);
        Assert.Equal(2, harness.Mayan.StoredDocuments);
    }

    private static async Task<SignaturePageResult> PreviewAsync(Harness harness, Guid taskId,
        Guid? actorId = null, int page = 1)
    {
        var result = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            actorId ?? harness.ActorId, [], page);
        Assert.Equal(AttachmentOutcome.Ok, result.Outcome);
        Assert.NotNull(result.Bytes);
        Assert.NotNull(result.IntentId);
        return result;
    }

    private static async Task ReplaceRecordAttachmentAsync(Harness harness, Guid taskId, byte[] bytes)
    {
        var attachmentId = Guid.NewGuid();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        var recordId = await ScalarAsync<Guid>(admin,
            "SELECT record_id FROM workflows.human_tasks WHERE id = $1", taskId);
        var storageKey = $"clean/{harness.ApplicationId:N}/{attachmentId:N}";
        var documentId = harness.Archives ? harness.Mayan.SeedDocument(1, $"orig-{attachmentId:N}", bytes) : 0;
        if (!harness.Archives) await harness.Store.PutAsync(storageKey, new MemoryStream(bytes));
        await ExecuteAsync(admin,
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, declared_content_type, stored_content_type,
                 size_bytes, sha256, scan_state, storage_key, uploaded_by, partner_owner_id,
                 document_id, document_file_id, document_state)
            VALUES ($1, $2, $3, 'document', 'replacement.pdf', 'application/pdf', 'application/pdf', $4, $5,
                    'Clean', $6, $7, NULL,
                    nullif($8::bigint, 0), CASE WHEN $8::bigint <> 0 THEN $8::bigint + 1000 END,
                    CASE WHEN $8::bigint <> 0 THEN 'Stored' ELSE 'None' END)
            """, attachmentId, harness.ApplicationId, recordId, bytes.LongLength, sha,
            storageKey, harness.ActorId, documentId);
        await ExecuteAsync(admin,
            "UPDATE records.business_records SET data = jsonb_set(data, '{document}', to_jsonb($2::text)) WHERE id = $1",
            recordId, attachmentId);
    }

    private static async Task ReassignAsync(Harness harness, Guid taskId, Guid assigneeId)
    {
        await using var admin = new NpgsqlConnection(harness.Db.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            "UPDATE workflows.human_tasks SET assignee_id = $1, revision = revision + 1 WHERE id = $2",
            assigneeId, taskId);
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string RoleConnection(ThrowawayDatabase db, string module) =>
        new NpgsqlConnectionStringBuilder(db.AdminConnectionString)
        {
            Username = $"egx_{module}",
            Password = $"egx-{module}-dev-only",
        }.ConnectionString;

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
