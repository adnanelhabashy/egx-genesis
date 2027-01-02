using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Tests.Attachments;
using EgxGenesis.Api.Tests.Signatures;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Threading.RateLimiting;

namespace EgxGenesis.Api.Tests.EmailApproval;

/// <summary>T9 Email Approval end-to-end gates (ADR-0061): link-only email and token custody,
/// TOTP before document, atomic timestep spend, lockout across reissued links, ticket CSRF
/// and cookie flags, single-use completion with the Signature Record appended last, and the
/// negative refusals (reused/expired/forged/wrong-user/reassigned/cancelled/source-changed).</summary>
[Collection("Postgres")]
public sealed class EmailApprovalTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private const string DeliveryKey = "EmailDesigner:DeliveryKey";
    private const string TotpKey = "EmailApproval:TotpKey";

    private sealed class Harness : IAsyncDisposable
    {
        public required SharedTablesFixture Db { get; init; }
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required FakeMayanClient Mayan { get; init; }
        public required InMemoryAttachmentStore Store { get; init; }
        public required bool Archives { get; init; }
        public required IServiceProvider Services { get; init; }
        public required IWorkflows Workflows { get; init; }
        public required EmailApprovals Approvals { get; init; }
        public required IConfiguration Configuration { get; init; }
        public required Guid ApplicationId { get; init; }
        public required string Slug { get; init; }
        public required Guid ApproverId { get; init; }
        public required Guid OtherId { get; init; }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            Client.Dispose();
        }
    }

    private static async Task<Harness> StartAsync(SharedTablesFixture db, bool archives = true)
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        var approver = Guid.NewGuid();
        var other = Guid.NewGuid();
        await SeedApplicationAsync(db, applicationId, approver, other);
        var mayan = new FakeMayanClient();
        var store = new InMemoryAttachmentStore();
        var settings = new Dictionary<string, string?>
        {
            ["Access:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("access"),
            ["Applications:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("applications"),
            ["Applications:AppConnectionString"] = SharedTablesFixture.ConnectionStringFor("app"),
            ["Records:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("records"),
            ["Workflows:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("workflows"),
            ["Audit:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("audit"),
            ["EmailApproval:BaseUrl"] = "https://{slug}.egx.test",
            ["EmailApproval:TicketMinutes"] = "15",
            ["EmailApproval:VerifyAttemptsPerMinute"] = "1000",
            ["EmailDesigner:DeliveryKeySecret"] = DeliveryKey,
            ["EmailApproval:TotpKeySecret"] = TotpKey,
            ["Secrets:EmailDesigner:DeliveryKey"] = Convert.ToBase64String(
                Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
            ["Secrets:EmailApproval:TotpKey"] = Convert.ToBase64String(
                Enumerable.Range(10, 32).Select(i => (byte)i).ToArray()),
            ["Secrets:SignatureImageKey"] = Convert.ToBase64String(
                Enumerable.Range(40, 32).Select(i => (byte)i).ToArray()),
            ["Signatures:ImageKeyReference"] = "SignatureImageKey",
            ["Mayan:BaseUrl"] = archives ? "http://mayan.test" : "",
            ["Mayan:Username"] = "genesis-service",
            ["Mayan:Password"] = "test-only-password",
            ["Mayan:SourceId"] = "1",
            ["Mayan:OcrLanguage"] = "ara+eng",
            ["Outbox:RelayHost"] = "relay.egx.test",
            ["Outbox:FromAddress"] = "no-reply@egx.test",
        };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton<IConfiguration>(builder.Configuration);
        builder.Services
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"))
            .AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
                _ => SharedTablesFixture.ConnectionStringFor("app"))
            .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
            .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"),
                _ => SharedTablesFixture.ConnectionStringFor("app"))
            .AddSingleton<IAttachmentStore>(store)
            .AddSingleton<ISecretStore>(new ConfigurationSecretStore(builder.Configuration));
        builder.Services.AddDocumentStore(_ => SharedTablesFixture.ConnectionStringFor("records"),
            (_, key) => builder.Configuration[key]);
        builder.Services.RemoveAll<IMayanClient>();
        builder.Services.AddSingleton<IMayanClient>(mayan);
        builder.Services.AddSingleton(sp => new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            sp.GetRequiredService<IOutbox>(),
            sp.GetRequiredService<ISecretStore>(),
            DeliveryKey));
        builder.Services.AddSingleton(sp => new EmailApprovals(
            () => SharedTablesFixture.ConnectionStringFor("workflows"),
            sp.GetRequiredService<ISecretStore>(), TotpKey));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                CookieAuthenticationDefaults.AuthenticationScheme, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy(
            AdminEndpoints.PlatformAdminPolicy, policy => policy.RequireAuthenticatedUser()
                .RequireClaim("groups", AdminEndpoints.PlatformAdminGroup)));
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy(EmailApprovalEndpoints.VerifyPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    EmailApprovalEndpoints.VerifyPartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 1000,
                        Window = TimeSpan.FromMinutes(1),
                    }));
        });
        var app = builder.Build();
        app.UseMiddleware<SecurityHeaders>();
        app.UseApplicationHost("egx.test");
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapEmailApprovalEndpoints();
        app.MapMethods("/sign", new[] { "GET", "HEAD" }, () =>
            Results.Content("<!doctype html><html><body>sign</body></html>", "text/html"));
        app.MapMethods("/sign/{token}", new[] { "GET", "HEAD" }, () =>
            Results.Content("<!doctype html><html><body>sign</body></html>", "text/html"));
        await app.StartAsync();
        var client = app.GetTestServer().CreateClient();
        var services = app.Services;
        return new Harness
        {
            Db = db, App = app, Client = client, Mayan = mayan, Services = services,
            Store = store, Archives = archives,
            Workflows = services.GetRequiredService<IWorkflows>(),
            Approvals = services.GetRequiredService<EmailApprovals>(),
            Configuration = builder.Configuration,
            ApplicationId = applicationId, Slug = $"mail-{applicationId:N}",
            ApproverId = approver, OtherId = other,
        };
    }

    private static async Task SeedApplicationAsync(SharedTablesFixture db, Guid applicationId,
        Guid actor, Guid other)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        const string form =
            """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note"},{"type":"attachment","key":"document","label":"Document","input":true}]}""";
        const string model =
            """{"fields":[{"name":"note","type":"string"},{"name":"document","type":"attachment"}]}""";
        await ExecuteAsync(admin,
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, $2, 'Email Approval Test', 1)",
            applicationId, $"mail-{applicationId:N}");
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

    private async Task<(Guid TaskId, Guid RecordId, Guid AttachmentId)> SeedTaskAsync(Harness harness,
        byte[]? pdf = null, Guid? assignee = null, DateTimeOffset? dueAt = null,
        string outcomes = "{Accept,Reject}", string? instanceId = null)
    {
        var bytes = pdf ?? SignatureTestData.Pdf(1);
        var applicationId = harness.ApplicationId;
        var actor = assignee ?? harness.ApproverId;
        var recordId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var storageKey = $"clean/{applicationId:N}/{attachmentId:N}";
        var docId = harness.Archives ? harness.Mayan.SeedDocument(1, $"orig-{attachmentId:N}", bytes) : 0;
        if (!harness.Archives) await harness.Store.PutAsync(storageKey, new MemoryStream(bytes));
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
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
            VALUES ($1, $2, $3, 'document', 'disclosure.pdf', 'application/pdf', 'application/pdf', $4,
                    $5, 'Clean', $6, $7, NULL,
                    nullif($8::bigint, 0), CASE WHEN $8::bigint <> 0 THEN $8::bigint + 1000 END,
                    CASE WHEN $8::bigint <> 0 THEN 'Stored' ELSE 'None' END)
            """, attachmentId, applicationId, recordId, bytes.LongLength, sha, storageKey, actor, docId);
        var signatureJson =
            """{"enabled":true,"field":"document","methods":["draw","saved-image"],"placementMode":"tap"}""";
        var emailApprovalJson = """{"enabled":true,"tokenHours":24}""";
        await ExecuteAsync(admin,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes,
                 comment_required_outcomes, field_access, signature, email_approval, due_at)
            VALUES ($1, $2, $3, 'Approve disclosure', 'Pending', $4, 'activity-1', 'execution-1',
                    'review', 1, $5, $6::text[], '{Reject}'::text[], '{}', $7::jsonb, $8::jsonb, $9)
            """, taskId, applicationId, actor, instanceId ?? $"instance-{taskId:N}", recordId, outcomes,
            signatureJson, emailApprovalJson, dueAt is { } due ? due : DBNull.Value);
        return (taskId, recordId, attachmentId);
    }

    private static async Task<byte[]> EnrollAsync(Harness harness, Guid userId)
    {
        var enrollment = await harness.Approvals.StartEnrollmentAsync(userId, harness.ApplicationId);
        var secret = Totp.Base32Decode(enrollment.Secret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        var confirmed = await harness.Approvals.ConfirmEnrollmentAsync(userId,
            Totp.Compute(secret, step - 1));
        Assert.Equal(TotpConfirmStatus.Confirmed, confirmed);
        return secret;
    }

    private static string CurrentCode(byte[] secret) =>
        Totp.Compute(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds);

    private static string WrongCode(byte[] secret)
    {
        var code = CurrentCode(secret);
        return (code[0] == '9' ? '8' : '9') + code[1..];
    }

    private static async Task<(string Token, string Url, Guid DeliveryId)> IssueAndReadAsync(Harness harness,
        Guid taskId, Guid? approver = null)
    {
        var actor = approver ?? harness.ApproverId;
        var issued = await harness.Workflows.IssueEmailApprovalAsync(harness.ApplicationId, taskId, actor, []);
        Assert.True(issued.Issued, $"issue failed: {issued.ErrorCode}");
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        var deliveryId = await ScalarAsync<Guid>(admin,
            "SELECT id FROM email.email_deliveries WHERE user_id = $1 AND token_id = $2 ORDER BY created_at DESC LIMIT 1",
            actor, issued.TokenId);
        var deliveries = new ApprovalEmailDeliveries(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new ConfigurationSecretStore(harness.Configuration), DeliveryKey);
        var mail = await deliveries.ReadPendingAsync(deliveryId, default);
        Assert.NotNull(mail);
        var token = mail!.Url[(mail.Url.LastIndexOf('/') + 1)..];
        return (token, mail.Url, deliveryId);
    }

    private static async Task<(string SetupToken, string SetupUrl, Guid DeliveryId)> ReadEnrollmentDeliveryAsync(
        Harness harness, Guid userId)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        var deliveryId = await ScalarAsync<Guid>(admin,
            """
            SELECT id FROM email.email_deliveries
            WHERE user_id = $1 AND purpose = 'enrollment' AND state = 'Pending'
            ORDER BY created_at DESC LIMIT 1
            """, userId);
        var deliveries = new ApprovalEmailDeliveries(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new ConfigurationSecretStore(harness.Configuration), DeliveryKey);
        var mail = await deliveries.ReadPendingAsync(deliveryId, default);
        Assert.NotNull(mail);
        var token = mail!.Url[(mail.Url.LastIndexOf('/') + 1)..];
        return (token, mail.Url, deliveryId);
    }

    private static async Task RunOutboxAsync(Harness harness, IRelaySender relay, IDirectory directory)
    {
        var services = new ServiceCollection();
        services.AddSingleton(directory);
        services.AddSingleton(relay);
        await using var provider = services.BuildServiceProvider();
        var worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxWorker>.Instance);
        await worker.RunOnceAsync(default);
    }

    private static async Task<HttpResponseMessage> SendAsync(Harness harness, HttpMethod method, string path,
        object? body = null, string? cookie = null, string? csrf = null, string? origin = null,
        string? user = null, bool admin = false, string? host = null)
    {
        using var request = new HttpRequestMessage(method, path);
        var requestHost = host ?? $"{harness.Slug}.egx.test";
        request.Headers.Host = requestHost;
        if (body is not null) request.Content = JsonContent.Create(body);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (csrf is not null) request.Headers.Add(EmailApprovalEndpoints.CsrfHeader, csrf);
        if (origin is not null)
        {
            // Existing tests pass http://localhost as "same origin"; TestHost now carries an
            // Application host header, so rewrite only that placeholder to the same scheme/host.
            if (Uri.TryCreate(origin, UriKind.Absolute, out var parsed)
                && parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                origin = $"{parsed.Scheme}://{requestHost}";
            request.Headers.Add("Origin", origin);
        }
        if (user is not null) request.Headers.Add("X-Test-User", user);
        if (admin) request.Headers.Add("X-Test-Admin", "1");
        return await harness.Client.SendAsync(request);
    }

    private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var userId = Request.Headers["X-Test-User"].ToString();
            if (!Guid.TryParse(userId, out _)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("sub", userId) };
            if (Request.Headers["X-Test-Admin"] == "1")
                claims.Add(new Claim("groups", AdminEndpoints.PlatformAdminGroup));
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private static string CookieOf(HttpResponseMessage response)
    {
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join(";", values) : "";
        Assert.Contains(EmailApprovalEndpoints.CookieName + "=", setCookie);
        return setCookie.Split(';')[0];
    }

    private static async Task<(string Cookie, string Csrf)> VerifyOkAsync(Harness harness, string token,
        byte[] secret)
    {
        using var response = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
            new { code = CurrentCode(secret) });
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var events = string.Join(" || ", (await AuditEventsAsync(harness))
                .Where(row => row.Event.StartsWith("email_approval") || row.Event.StartsWith("signature"))
                .Select(row => row.Event + ":" + row.Details).TakeLast(8));
            Assert.Fail($"verify failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()} :: {events}");
        }
        var setCookie = string.Join(";", response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/sign", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        var cookie = setCookie.Split(';')[0];
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (cookie, body.RootElement.GetProperty("csrfToken").GetString()!);
    }

    [Fact]
    public async Task OpenTask_snapshots_email_approval_and_issues_a_link_capped_by_due_time()
    {
        await using var harness = await StartAsync(db);
        await EnrollAsync(harness, harness.ApproverId);
        var (_, recordId, _) = await SeedTaskAsync(harness);
        var due = DateTimeOffset.UtcNow.AddHours(2);
        var taskId = await harness.Workflows.OpenTask(harness.ApplicationId, harness.ApproverId, null,
            "user", "Email step", "instance-email-open", "activity-email", "execution-email",
            "review", 1, recordId, new[] { "Accept", "Reject" }, dueAt: due,
            commentRequiredOutcomes: new[] { "Reject" },
            signature: new SignatureStepSnapshot(true, "document", new[] { "draw", "saved-image" },
                SignaturePlacements.Tap),
            emailApproval: new EmailApprovalStepSnapshot(true, 12));
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            var snapshot = await ScalarAsync<string>(admin,
                "SELECT email_approval::text FROM workflows.human_tasks WHERE id = $1", taskId);
            Assert.Contains("\"tokenHours\": 12", snapshot);
            var capped = await ScalarAsync<bool>(admin,
                "SELECT EXISTS (SELECT 1 FROM email.approval_tokens WHERE human_task_id = $1 AND expires_at <= $2 + interval '1 second')",
                taskId, due);
            Assert.True(capped, "token expiry was not capped by the task due time");
            Assert.Equal(1L, await ScalarAsync<long>(admin,
                "SELECT count(*) FROM email.email_deliveries WHERE user_id = $1 AND state = 'Pending'",
                harness.ApproverId));
        }
    }

    // A running Workflow opens its Human Tasks in the worker, never in the Api: the link must
    // be issued from the services WorkerHost registers.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Task_opened_by_the_worker_host_queues_the_approval_email(bool archives)
    {
        await using var harness = await StartAsync(db, archives);
        await EnrollAsync(harness, harness.ApproverId);
        var (_, recordId, _) = await SeedTaskAsync(harness);
        var settings = new[]
        {
            "Access:ConnectionString", "Applications:ConnectionString", "Applications:AppConnectionString",
            "Records:ConnectionString", "Workflows:ConnectionString", "Audit:ConnectionString",
            "EmailApproval:BaseUrl", "Secrets:EmailDesigner:DeliveryKey", "Mayan:BaseUrl", "Mayan:SourceId",
        }.Select(key => $"--{key}={harness.Configuration[key]}")
            .Append("--Attachments:Endpoint=http://store.test").ToArray();
        await using var worker = WorkerHost.Build(settings, services =>
        {
            services.RemoveAll<IMayanClient>();
            services.AddSingleton<IMayanClient>(harness.Mayan);
            services.RemoveAll<IAttachmentStore>();
            services.AddSingleton<IAttachmentStore>(harness.Store);
        });

        var taskId = await worker.Services.GetRequiredService<IWorkflows>().OpenTask(
            harness.ApplicationId, harness.ApproverId, null, "user", "Email step", "instance-worker-email",
            "activity-email", "execution-email", "review", 1, recordId, new[] { "Accept", "Reject" },
            commentRequiredOutcomes: new[] { "Reject" },
            signature: new SignatureStepSnapshot(true, "document", new[] { "draw" }, SignaturePlacements.Tap),
            emailApproval: new EmailApprovalStepSnapshot(true, 12));

        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM email.approval_tokens WHERE human_task_id = $1", taskId));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM email.email_deliveries WHERE user_id = $1 AND state = 'Pending'",
            harness.ApproverId));
    }

    [Fact]
    public async Task Link_only_email_has_one_button_and_is_wiped_after_send()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, url, deliveryId) = await IssueAndReadAsync(harness, taskId);
        Assert.DoesNotContain(token, await AuditDumpAsync(harness));
        Assert.DoesNotContain(token, await DeliveryDumpAsync(harness));

        var relay = new FakeRelaySender();
        var services = new ServiceCollection();
        services.AddSingleton<IDirectory>(new FakeDirectory(
            new Dictionary<Guid, string> { [harness.ApproverId] = "approver@egx.test" }));
        services.AddSingleton<IRelaySender>(relay);
        await using (var provider = services.BuildServiceProvider())
        {
            var worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),
                harness.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxWorker>.Instance);
            Assert.True(await worker.RunOnceAsync(default) >= 1);
        }
        var email = Assert.Single(relay.Emails);
        Assert.Equal("approver@egx.test", email.To);
        Assert.Contains("Review and sign", email.HtmlBody);
        Assert.Equal(1, CountOccurrences(email.HtmlBody!, url));
        Assert.Contains(url, email.Body);
        Assert.DoesNotContain("disclosure.pdf", email.HtmlBody!, StringComparison.OrdinalIgnoreCase);
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal("Sent", await ScalarAsync<string>(admin,
            "SELECT state FROM email.email_deliveries WHERE id = $1", deliveryId));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            """
            SELECT count(*) FROM email.email_deliveries WHERE id = $1
              AND html_cipher IS NULL AND text_cipher IS NULL AND url_cipher IS NULL AND images_cipher IS NULL
            """, deliveryId));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.audit_records WHERE details::text LIKE '%' || $1 || '%'", url));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM audit.outbox_messages WHERE payload::text LIKE '%' || $1 || '%'", url));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1", token));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task GET_and_HEAD_link_never_approve_or_reveal_and_raw_token_cannot_fetch_document()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var shell = await SendAsync(harness, method, $"/sign/{token}");
            Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
        }
        // The raw token alone can never fetch the session, document or receipt.
        using (var session = await SendAsync(harness, HttpMethod.Get, "/api/sign/session"))
            Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        using (var page = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1"))
            Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
        using (var rawDoc = await SendAsync(harness, HttpMethod.Get, $"/api/sign/session/pages/1?token={token}"))
            Assert.Equal(HttpStatusCode.Unauthorized, rawDoc.StatusCode);
        using (var receipt = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/receipt"))
            Assert.Equal(HttpStatusCode.Unauthorized, receipt.StatusCode);
        // No state changed and no ticket was issued; no document was ever requested.
        Assert.Equal(0L, await CountAsync(harness, "SELECT count(*) FROM email.approval_tickets"));
        Assert.Equal("Pending", await ScalarAsync<string>(harness, "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0, harness.Mayan.PagePreviewCalls.Count);
        _ = secret;
    }

    [Fact]
    public async Task Forged_expired_wrong_user_reassigned_cancelled_tokens_are_refused_and_audited()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);

        using (var forged = await SendAsync(harness, HttpMethod.Post,
                   "/api/sign/not-a-valid-token/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var (tamperTask, _, _) = await SeedTaskAsync(harness);
        var (tamperToken, _, _) = await IssueAndReadAsync(harness, tamperTask);
        var tampered = tamperToken[..^1] + (tamperToken[^1] == 'A' ? 'B' : 'A');
        using (var response = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{tampered}/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var (expiredTask, _, _) = await SeedTaskAsync(harness);
        var (expiredToken, _, _) = await IssueAndReadAsync(harness, expiredTask);
        await ExecuteAdminAsync(harness,
            "UPDATE email.approval_tokens SET expires_at = now() - interval '1 minute' WHERE token_hash = $1",
            EmailApprovals.Hash(expiredToken));
        using (var expired = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{expiredToken}/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);

        // A code from another user's enrollment never verifies against the token's named approver.
        var otherSecret = await EnrollAsync(harness, harness.OtherId);
        var (wrongUserTask, _, _) = await SeedTaskAsync(harness);
        var (wrongUserToken, _, _) = await IssueAndReadAsync(harness, wrongUserTask);
        using (var wrongUser = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{wrongUserToken}/verify", new { code = CurrentCode(otherSecret) }))
            Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);
        // The token is still active after a wrong code; the named approver's code succeeds.
        using (var rightUser = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{wrongUserToken}/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.OK, rightUser.StatusCode);

        var (reassignedTask, _, _) = await SeedTaskAsync(harness);
        var (reassignedToken, _, _) = await IssueAndReadAsync(harness, reassignedTask);
        var reassigned = await harness.Workflows.ReassignTask(harness.ApplicationId, reassignedTask,
            harness.ApproverId, harness.OtherId, null, "user", 1);
        Assert.Equal(TaskActionStatus.Applied, reassigned.Status);
        using (var response = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{reassignedToken}/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var instanceId = $"cancel-instance-{Guid.NewGuid():N}";
        var (cancelledTask, _, _) = await SeedTaskAsync(harness, instanceId: instanceId);
        var (cancelledToken, _, _) = await IssueAndReadAsync(harness, cancelledTask);
        await ExecuteAdminAsync(harness,
            """
            INSERT INTO workflows.workflow_instances
                (application_id, instance_id, definition_key, release_no, started_by, state, record_id)
            VALUES ($1, $2, 'review', 1, 'test', 'Executing', gen_random_uuid())
            """, harness.ApplicationId, instanceId);
        await harness.Workflows.MarkInstanceAsync(harness.ApplicationId, instanceId, state: "Cancelled",
            cancelledBy: harness.ApproverId);
        using (var response = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/{cancelledToken}/verify", new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var audit = await AuditEventsAsync(harness);
        Assert.Contains(audit, row => row.Event == "email_approval.token_refused"
            && row.Details.Contains("\"reason\": \"forged\""));
        Assert.Contains(audit, row => row.Event == "email_approval.token_refused"
            && row.Details.Contains("\"reason\": \"unknown\""));
        Assert.Contains(audit, row => row.Event == "email_approval.token_refused"
            && row.Details.Contains("\"reason\": \"expired\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_failed");
        Assert.Contains(audit, row => row.Event == "email_approval.token_refused"
            && row.Details.Contains("\"reason\": \"invalidated\""));
    }

    [Fact]
    public async Task Wrong_totp_replay_and_lockout_apply_across_reissued_links()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);

        // Replay across tasks: one accepted code cannot be reused for a second task.
        var acceptedCode = CurrentCode(secret);
        using (var first = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
                   new { code = acceptedCode }))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var (secondTask, _, _) = await SeedTaskAsync(harness);
        var (secondToken, _, _) = await IssueAndReadAsync(harness, secondTask);
        using (var replay = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{secondToken}/verify",
                   new { code = acceptedCode }))
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tickets WHERE token_hash = $1",
            EmailApprovals.Hash(secondToken)));

        // Five wrong codes lock the approver-wide budget; the lockout survives a reissued link.
        var (lockTask, _, _) = await SeedTaskAsync(harness);
        var (lockToken, _, _) = await IssueAndReadAsync(harness, lockTask);
        for (var attempt = 0; attempt < EmailApprovals.MaxFailedAttempts; attempt++)
        {
            using var wrong = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{lockToken}/verify",
                new { code = WrongCode(secret) });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.False(wrong.Headers.Contains("Set-Cookie"));
        }
        var reissued = await harness.Workflows.IssueEmailApprovalAsync(harness.ApplicationId, lockTask,
            harness.ApproverId, []);
        Assert.True(reissued.Issued);
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            var latest = await ScalarAsync<Guid>(admin,
                "SELECT id FROM email.email_deliveries WHERE user_id = $1 AND token_id = $2 ORDER BY created_at DESC LIMIT 1",
                harness.ApproverId, reissued.TokenId);
            var deliveries = new ApprovalEmailDeliveries(
                () => SharedTablesFixture.ConnectionStringFor("audit"),
                new ConfigurationSecretStore(harness.Configuration), DeliveryKey);
            var mail = await deliveries.ReadPendingAsync(latest, default);
            var newToken = mail!.Url[(mail.Url.LastIndexOf('/') + 1)..];
            using var locked = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{newToken}/verify",
                new { code = CurrentCode(secret) });
            Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
            Assert.False(locked.Headers.Contains("Set-Cookie"));
        }
        var audit = await AuditEventsAsync(harness);
        Assert.Contains(audit, row => row.Event == "email_approval.locked");
        Assert.Contains(audit, row => row.Event == "email_approval.totp_failed"
            && row.Details.Contains("\"reason\": \"replay\""));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tickets WHERE approver_id = $1 AND invalidated_at IS NULL",
            harness.ApproverId));
    }

    [Fact]
    public async Task Concurrent_verifications_for_one_timestep_issue_at_most_one_ticket()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskA, _, _) = await SeedTaskAsync(harness);
        var (taskB, _, _) = await SeedTaskAsync(harness);
        var (tokenA, _, _) = await IssueAndReadAsync(harness, taskA);
        var (tokenB, _, _) = await IssueAndReadAsync(harness, taskB);
        var code = CurrentCode(secret);
        var responses = await Task.WhenAll(
            SendAsync(harness, HttpMethod.Post, $"/api/sign/{tokenA}/verify", new { code }),
            SendAsync(harness, HttpMethod.Post, $"/api/sign/{tokenB}/verify", new { code }));
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.BadRequest));
        foreach (var response in responses) response.Dispose();
        Assert.Equal(1L, await CountAsync(harness, "SELECT count(*) FROM email.approval_tickets"));
    }

    [Fact]
    public async Task Ticket_cookie_csrf_and_origin_are_enforced_and_no_document_before_totp()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var otherSecret = await EnrollAsync(harness, harness.OtherId);
        var (taskA, _, _) = await SeedTaskAsync(harness);
        var (taskB, _, _) = await SeedTaskAsync(harness, assignee: harness.OtherId);
        var (tokenA, _, _) = await IssueAndReadAsync(harness, taskA);
        var (tokenB, _, _) = await IssueAndReadAsync(harness, taskB, harness.OtherId);

        // The document endpoint is refused until TOTP has issued a ticket; wrong code mints no cookie.
        using (var page = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1"))
            Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
        using (var wrong = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{tokenA}/verify",
                   new { code = WrongCode(secret) }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.False(wrong.Headers.Contains("Set-Cookie"));
        }
        Assert.Equal(0, harness.Mayan.PagePreviewCalls.Count);

        var (cookieA, csrfA) = await VerifyOkAsync(harness, tokenA, secret);
        var (cookieB, csrfB) = await VerifyOkAsync(harness, tokenB, otherSecret);
        using (var session = await SendAsync(harness, HttpMethod.Get, "/api/sign/session", cookie: cookieA))
        {
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            var json = await session.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Approve disclosure", json.GetProperty("taskName").GetString());
            Assert.Equal(csrfA, json.GetProperty("csrfToken").GetString());
            Assert.True(json.GetProperty("signatureState").GetProperty("pageCount").GetInt32() >= 1);
        }
        using (var page = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1", cookie: cookieA))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal("image/png", page.Content.Headers.ContentType?.MediaType);
            Assert.True(page.Headers.TryGetValues("Cache-Control", out var cache)
                && cache.Any(value => value.Contains("no-store")));
            Assert.True(page.Headers.TryGetValues("X-Content-Type-Options", out var nosniff)
                && nosniff.Contains("nosniff"));
            Assert.True(page.Headers.TryGetValues("X-Signature-Intent", out var intentValues)
                && Guid.TryParse(intentValues.Single(), out _));
        }
        // The raw token is never a document capability even with the cookie absent.
        using (var raw = await SendAsync(harness, HttpMethod.Get, $"/api/sign/session/pages/1?token={tokenA}"))
            Assert.Equal(HttpStatusCode.Unauthorized, raw.StatusCode);
        // Cookie + CSRF must match the same ticket, and state changes require same-origin.
        var signature = new
        {
            method = "draw",
            imageBase64 = Convert.ToBase64String(SignatureTestData.ValidPng()),
        };
        using (var noCsrf = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie: cookieA))
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        using (var wrongCsrf = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie: cookieA, csrf: csrfB))
            Assert.Equal(HttpStatusCode.Forbidden, wrongCsrf.StatusCode);
        using (var crossOrigin = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie: cookieA, csrf: csrfA,
                   origin: "https://evil.example"))
            Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        // Token B's ticket is a different task; A's CSRF/cookie pair never unlocks B.
        using (var mismatch = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie: cookieB, csrf: csrfA, origin: null))
            Assert.Equal(HttpStatusCode.Forbidden, mismatch.StatusCode);
        // Without the preview intent id the completion is refused and the session stays open.
        using (var noIntent = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie: cookieA, csrf: csrfA,
                   origin: "http://localhost"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noIntent.StatusCode);
            var body = await noIntent.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("signature_refused", body.GetProperty("error").GetString());
            Assert.Equal("signature_source_changed", body.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Approve_from_the_email_link_signs_without_an_archive()
    {
        await using var harness = await StartAsync(db, archives: false);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        using (var page = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1", cookie: cookie))
            Assert.Equal("application/pdf", page.Content.Headers.ContentType?.MediaType);
        var signature = new
        {
            method = "draw",
            imageBase64 = Convert.ToBase64String(SignatureTestData.ValidPng()),
            intentId = await PageIntentAsync(harness, cookie),
        };
        using var approve = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
            new { outcome = "Approve", signature }, cookie, csrf, "http://localhost");
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0, harness.Mayan.UploadCalls);
    }

    [Fact]
    public async Task Approve_signed_copy_receipt_idempotent_retry_and_audit_last()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        var intentId = await PageIntentAsync(harness, cookie);
        // Mayan creates the file asynchronously (T26/#144): the first email approval waits for it.
        harness.Mayan.FileReadyDelayPolls = 3;
        var signature = new
        {
            method = "draw",
            imageBase64 = Convert.ToBase64String(SignatureTestData.ValidPng()),
            intentId,
        };
        using (var approve = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie, csrf, "http://localhost"))
        {
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
            var receipt = await approve.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("approve", receipt.GetProperty("decision").GetString());
            Assert.Equal("Accept", receipt.GetProperty("outcome").GetString());
            Assert.Equal("draw", receipt.GetProperty("method").GetString());
            Assert.Equal(64, receipt.GetProperty("originalSha256").GetString()!.Length);
            Assert.Equal(64, receipt.GetProperty("signedSha256").GetString()!.Length);
            Assert.True(long.Parse(receipt.GetProperty("signedDocumentId").GetString()!) > 0);
        }
        var signedRecords = await CountAsync(harness,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded' AND details::text LIKE '%' || $1 || '%'",
            taskId);
        Assert.Equal(1L, signedRecords);
        var uploads = harness.Mayan.UploadCalls;
        Assert.Equal(1, uploads);
        Assert.Equal("Completed", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE id = $1",
            await ScalarAsync<Guid>(harness, "SELECT id FROM email.approval_tokens WHERE token_hash = $1",
                EmailApprovals.Hash(token))));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL AND consumed_outcome = 'Accept'",
            EmailApprovals.Hash(token)));
        Assert.Equal(1L, await CountAsync(harness,
            """
            SELECT count(*) FROM email.approval_tickets
            WHERE token_hash = $1 AND invalidation_reason = 'decision' AND decided_at IS NOT NULL
            """, EmailApprovals.Hash(token)));

        // Audit order inside the decision transaction: email_approval.completed precedes the
        // Signature Record, which is appended last.
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            var completedSeq = await ScalarAsync<long>(admin,
                "SELECT max(seq) FROM audit.audit_records WHERE event_type = 'email_approval.completed' AND details::text LIKE '%' || $1 || '%'",
                taskId);
            var signatureSeq = await ScalarAsync<long>(admin,
                "SELECT max(seq) FROM audit.audit_records WHERE event_type = 'signature.recorded' AND details::text LIKE '%' || $1 || '%'",
                taskId);
            Assert.True(signatureSeq > completedSeq);
            var resume = await ScalarAsync<long>(admin,
                "SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = $1", taskId);
            Assert.Equal(1L, resume);
        }

        // Retry from the still-valid session returns the same receipt and grants nothing new.
        using (var retry = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Approve", signature }, cookie, csrf, "http://localhost"))
        {
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            var receipt = await retry.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("approve", receipt.GetProperty("decision").GetString());
        }
        using (var receipt = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/receipt", cookie: cookie))
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded' AND details::text LIKE '%' || $1 || '%'",
            taskId));
        Assert.Equal(uploads, harness.Mayan.UploadCalls);

        // Reusing the raw link after the decision is refused with a generic answer.
        using (var reused = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
                   new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        Assert.Contains((await AuditEventsAsync(harness)).Where(row => row.Event == "email_approval.token_refused"
                && row.Details.Contains(taskId.ToString())),
            row => row.Details.Contains("\"reason\": \"reused\""));
        // No secret, token or signature image bytes appear in the audit trail.
        var dump = await AuditDumpAsync(harness);
        Assert.DoesNotContain(token, dump);
        Assert.DoesNotContain(Totp.Base32Encode(secret), dump);
        Assert.DoesNotContain(Convert.ToBase64String(SignatureTestData.ValidPng()), dump);
    }

    [Fact]
    public async Task Reject_requires_comment_consumes_token_and_audits_reference_not_text()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        using (var missing = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Reject" }, cookie, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NULL",
            EmailApprovals.Hash(token)));

        const string comment = "Missing the claimant signature page";
        using (var reject = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Reject", comment }, cookie, csrf, "http://localhost"))
        {
            Assert.Equal(HttpStatusCode.OK, reject.StatusCode);
            var receipt = await reject.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("reject", receipt.GetProperty("decision").GetString());
            Assert.Equal("Reject", receipt.GetProperty("outcome").GetString());
            Assert.Null(receipt.GetProperty("method").GetString());
        }
        Assert.Equal("Reject", await ScalarAsync<string>(harness,
            "SELECT outcome FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL AND consumed_outcome = 'Reject'",
            EmailApprovals.Hash(token)));
        Assert.DoesNotContain(comment, await AuditDumpAsync(harness));
        var completedAudit = (await AuditEventsAsync(harness))
            .LastOrDefault(row => row.Event == "email_approval.completed"
                && row.Details.Contains(taskId.ToString()));
        Assert.True(completedAudit.Event == "email_approval.completed");
        Assert.Contains("commentRef", completedAudit.Details);
    }

    [Fact]
    public async Task Source_changed_refuses_token_and_ticket_and_is_audited()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, recordId, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        // Replace the record's document with another Attachment after the link was issued.
        var bytes = SignatureTestData.Pdf(1, "BT /F1 12 Tf 72 720 Td (Replaced) Tj ET");
        var replacementId = Guid.NewGuid();
        var docId = harness.Mayan.SeedDocument(1, $"repl-{replacementId:N}", bytes);
        await ExecuteAdminAsync(harness,
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, declared_content_type, stored_content_type,
                 size_bytes, sha256, scan_state, storage_key, uploaded_by, partner_owner_id,
                 document_id, document_file_id, document_state)
            VALUES ($1, $2, $3, 'document', 'replaced.pdf', 'application/pdf', 'application/pdf', $4,
                    $5, 'Clean', $6, $7, NULL, $8::bigint, $9::bigint, 'Stored')
            """, replacementId, harness.ApplicationId, recordId, bytes.LongLength,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            $"clean/{harness.ApplicationId:N}/{replacementId:N}", harness.ApproverId, docId, docId + 1000);
        await ExecuteAdminAsync(harness,
            "UPDATE records.business_records SET data = jsonb_set(data, '{document}', to_jsonb($2::text)) WHERE id = $1",
            recordId, replacementId.ToString());

        using (var response = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
                   new { code = CurrentCode(secret) }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, harness.Mayan.PagePreviewCalls.Count);
        Assert.Contains((await AuditEventsAsync(harness)), row =>
            row.Event == "email_approval.token_refused" && row.Details.Contains("\"reason\": \"source_changed\""));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND invalidation_reason = 'source_changed'",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task Only_one_active_token_reissue_invalidates_old_and_stale_delivery_is_not_sent()
    {
        await using var harness = await StartAsync(db);
        await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (oldToken, oldUrl, oldDelivery) = await IssueAndReadAsync(harness, taskId);
        var issued = await harness.Workflows.IssueEmailApprovalAsync(harness.ApplicationId, taskId,
            harness.ApproverId, []);
        Assert.True(issued.Issued);
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        Assert.Equal("Failed", await ScalarAsync<string>(admin,
            "SELECT state FROM email.email_deliveries WHERE id = $1", oldDelivery));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM email.email_deliveries WHERE id = $1 AND url_cipher IS NULL", oldDelivery));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            """
            SELECT count(*) FROM email.approval_tokens
            WHERE application_id = $1 AND human_task_id = $2
              AND consumed_at IS NULL AND invalidated_at IS NULL
            """, harness.ApplicationId, taskId));
        Assert.Equal(1L, await ScalarAsync<long>(admin,
            """
            SELECT count(*) FROM email.approval_tokens
            WHERE token_hash = $1 AND invalidation_reason = 'reissued'
            """, EmailApprovals.Hash(oldToken)));

        var relay = new FakeRelaySender();
        var services = new ServiceCollection();
        services.AddSingleton<IDirectory>(new FakeDirectory(
            new Dictionary<Guid, string> { [harness.ApproverId] = "approver@egx.test" }));
        services.AddSingleton<IRelaySender>(relay);
        await using (var provider = services.BuildServiceProvider())
        {
            var worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),
                harness.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxWorker>.Instance);
            await worker.RunOnceAsync(default);
            await worker.RunOnceAsync(default);
        }
        Assert.DoesNotContain(relay.Emails, email => email.Body.Contains(oldUrl));
        Assert.Single(relay.Emails);
        Assert.Contains("/sign/", relay.Emails[0].Body);
    }

    [Fact]
    public async Task Reissue_waits_for_an_in_flight_send_between_check_and_relay()
    {
        await using var harness = await StartAsync(db);
        await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (oldToken, oldUrl, oldDelivery) = await IssueAndReadAsync(harness, taskId);

        var relay = new BlockingRelaySender();
        var services = new ServiceCollection();
        services.AddSingleton<IDirectory>(new FakeDirectory(
            new Dictionary<Guid, string> { [harness.ApproverId] = "approver@egx.test" }));
        services.AddSingleton<IRelaySender>(relay);
        await using var provider = services.BuildServiceProvider();
        var worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxWorker>.Instance);
        var run = worker.RunOnceAsync(default);
        await relay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The worker holds the token + delivery lock and is inside the SMTP call. A reissue now
        // must wait for the send to finish instead of invalidating under it.
        var reissue = harness.Workflows.IssueEmailApprovalAsync(harness.ApplicationId, taskId,
            harness.ApproverId, []);
        var early = await Task.WhenAny(reissue, Task.Delay(500));
        Assert.NotEqual(reissue, early);

        relay.Release.TrySetResult();
        Assert.True(await run >= 1);
        var reissued = await reissue;
        Assert.True(reissued.Issued, reissued.ErrorCode);

        var email = Assert.Single(relay.Emails);
        Assert.Contains(oldUrl, email.Body);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.email_deliveries WHERE id = $1 AND state = 'Sent' AND url_cipher IS NULL",
            oldDelivery));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND invalidation_reason = 'reissued'",
            EmailApprovals.Hash(oldToken)));
        Assert.Equal(1L, await CountAsync(harness,
            """
            SELECT count(*) FROM email.approval_tokens
            WHERE application_id = $1 AND human_task_id = $2
              AND consumed_at IS NULL AND invalidated_at IS NULL
            """, harness.ApplicationId, taskId));
    }

    [Fact]
    public async Task Enrollment_seals_totp_secret_and_reset_revokes_tokens_and_tickets()
    {
        await using var harness = await StartAsync(db);
        var enrollment = await harness.Approvals.StartEnrollmentAsync(harness.ApproverId,
            harness.ApplicationId);
        Assert.StartsWith("otpauth://totp/", enrollment.Uri);
        Assert.Equal(32, enrollment.Secret.Length);
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            var cipher = await ScalarAsync<string>(admin,
                "SELECT secret_cipher FROM email.approver_totp_credentials WHERE user_id = $1",
                harness.ApproverId);
            Assert.DoesNotContain(enrollment.Secret, cipher);
        }
        var secret = Totp.Base32Decode(enrollment.Secret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        Assert.Equal(TotpConfirmStatus.Confirmed,
            await harness.Approvals.ConfirmEnrollmentAsync(harness.ApproverId, Totp.Compute(secret, step - 1)));
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.ApproverId));
        Assert.Equal(TotpConfirmStatus.NotPending,
            await harness.Approvals.ConfirmEnrollmentAsync(harness.ApproverId, CurrentCode(secret)));

        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tickets WHERE approver_id = $1 AND invalidated_at IS NULL",
            harness.ApproverId));
        await harness.Approvals.ResetAsync(harness.ApproverId, default);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.ApproverId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE approver_id = $1 AND invalidated_at IS NULL",
            harness.ApproverId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tickets WHERE approver_id = $1 AND invalidated_at IS NULL",
            harness.ApproverId));
        using (var session = await SendAsync(harness, HttpMethod.Get, "/api/sign/session", cookie: cookie))
            Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        using (var decision = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Reject", comment = "x" }, cookie, csrf))
            Assert.NotEqual(HttpStatusCode.OK, decision.StatusCode);
    }

    [Fact]
    public async Task Concurrent_decisions_commit_once_and_a_retry_returns_the_same_receipt()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        var intentId = await PageIntentAsync(harness, cookie);
        // Mayan creates the file asynchronously (T26/#144): the first email approval waits for it.
        harness.Mayan.FileReadyDelayPolls = 3;
        var signature = new
        {
            method = "draw",
            imageBase64 = Convert.ToBase64String(SignatureTestData.ValidPng()),
            intentId,
        };
        var first = SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
            new { outcome = "Approve", signature }, cookie, csrf, "http://localhost");
        var second = SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
            new { outcome = "Approve", signature }, cookie, csrf, "http://localhost");
        var responses = await Task.WhenAll(first, second);
        Assert.Contains(responses, response => response.StatusCode == HttpStatusCode.OK);
        foreach (var response in responses) response.Dispose();

        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded' AND details::text LIKE '%' || $1 || '%'",
            taskId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = $1", taskId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
        using var retry = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
            new { outcome = "Approve", signature }, cookie, csrf, "http://localhost");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var receipt = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("approve", receipt.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task Expired_ticket_before_commit_is_refused_and_task_stays_open()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);
        // The ticket passed the endpoint's preliminary validation; it expires before commit.
        await ExecuteAdminAsync(harness,
            "UPDATE email.approval_tickets SET expires_at = now() - interval '1 second' WHERE id = $1",
            ticket.Id);
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], ticket.Token.AssignmentRevision, "Reject", comment: "late reject",
            emailApproval: DecisionOf(ticket));
        Assert.Equal(TaskCompletionStatus.EmailApprovalRefused, completed.Status);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task Ticket_expiring_during_completion_lock_wait_is_refused()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);

        // Hold the task row so completion starts its transaction and waits on the lock.
        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using var blockerTx = await blocker.BeginTransactionAsync();
        await using (var lockTask = new NpgsqlCommand(
            "SELECT id FROM workflows.human_tasks WHERE id = $1 FOR UPDATE", blocker, blockerTx))
        {
            lockTask.Parameters.AddWithValue(taskId);
            await lockTask.ExecuteNonQueryAsync();
        }
        var completion = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], ticket.Token.AssignmentRevision, "Reject",
            comment: "late reject during lock wait", emailApproval: DecisionOf(ticket));

        await using var observer = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await observer.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        long waiting = 0;
        while (DateTime.UtcNow < deadline)
        {
            waiting = await ScalarAsync<long>(observer,
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND state = 'active'
                  AND pid <> pg_backend_pid()
                """);
            if (waiting > 0) break;
            await Task.Delay(20);
        }
        Assert.True(waiting > 0, "completion did not reach the task row lock wait");

        // Expire the ticket while the completion transaction is already open and waiting:
        // its transaction-start now() is still before the expiry, wall-clock is after it.
        await ExecuteAsync(observer,
            "UPDATE email.approval_tickets SET expires_at = clock_timestamp() + interval '100 milliseconds' WHERE id = $1",
            ticket.Id);
        await Task.Delay(400);
        await blockerTx.CommitAsync();
        var completed = await completion;

        Assert.Equal(TaskCompletionStatus.EmailApprovalRefused, completed.Status);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task Newer_totp_rotates_ticket_before_commit_and_older_ticket_is_refused()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var olderTicket = await ResolveTicketFromCookieAsync(harness, cookie);
        // A newer valid TOTP code issues a fresh ticket and invalidates the older one.
        var nextCode = Totp.Compute(secret,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds + 1);
        using (var rotated = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
                   new { code = nextCode }))
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        Assert.Equal("rotated", await ScalarAsync<string>(harness,
            "SELECT invalidation_reason FROM email.approval_tickets WHERE id = $1", olderTicket.Id));

        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], olderTicket.Token.AssignmentRevision, "Reject",
            comment: "stale ticket", emailApproval: DecisionOf(olderTicket));
        Assert.Equal(TaskCompletionStatus.EmailApprovalRefused, completed.Status);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task Source_replaced_between_preview_and_decision_refuses_approve_and_reject()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);

        var (approveTask, approveRecord, _) = await SeedTaskAsync(harness);
        var (approveToken, _, _) = await IssueAndReadAsync(harness, approveTask);
        var (approveCookie, approveCsrf) = await VerifyOkAsync(harness, approveToken, secret);
        var intentId = await PageIntentAsync(harness, approveCookie);
        await ReplaceRecordDocumentAsync(harness, approveRecord);
        using (var approve = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new
                   {
                       outcome = "Approve",
                       signature = new
                       {
                           method = "draw",
                           imageBase64 = Convert.ToBase64String(SignatureTestData.ValidPng()),
                           intentId,
                       },
                   }, approveCookie, approveCsrf, "http://localhost"))
            Assert.False(approve.IsSuccessStatusCode);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", approveTask));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(approveToken)));

        await RewindTotpAsync(harness, harness.ApproverId);
        var (rejectTask, rejectRecord, _) = await SeedTaskAsync(harness);
        var (rejectToken, _, _) = await IssueAndReadAsync(harness, rejectTask);
        var (rejectCookie, rejectCsrf) = await VerifyOkAsync(harness, rejectToken, secret);
        await PageIntentAsync(harness, rejectCookie);
        await ReplaceRecordDocumentAsync(harness, rejectRecord);
        using (var reject = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Reject", comment = "changed after preview" },
                   rejectCookie, rejectCsrf, "http://localhost"))
            Assert.False(reject.IsSuccessStatusCode);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", rejectTask));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(rejectToken)));
    }

    [Fact]
    public async Task Reject_completion_rechecks_the_link_source_under_the_decision_lock()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, recordId, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);
        // Simulates a replacement between the endpoint's preliminary validation and commit.
        await ReplaceRecordDocumentAsync(harness, recordId);
        var completed = await harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], ticket.Token.AssignmentRevision, "Reject",
            comment: "source changed in flight", emailApproval: DecisionOf(ticket));
        Assert.Equal(TaskCompletionStatus.EmailApprovalRefused, completed.Status);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
    }

    [Fact]
    public async Task Attachment_replacement_waits_for_the_reject_decision_source_lock()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, recordId, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);

        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using var blockerTx = await blocker.BeginTransactionAsync();
        await using (var lockTicket = new NpgsqlCommand(
            "SELECT id FROM email.approval_tickets WHERE id = $1 FOR UPDATE", blocker, blockerTx))
        {
            lockTicket.Parameters.AddWithValue(ticket.Id);
            await lockTicket.ExecuteNonQueryAsync();
        }
        // Reject does not need a Signed Copy; completion holds the Record advisory lock while
        // it waits on the ticket row inside ConsumeEmailApprovalAsync.
        var completion = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], ticket.Token.AssignmentRevision, "Reject",
            comment: "serialized reject", emailApproval: DecisionOf(ticket));
        await using var observer = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await observer.OpenAsync();
        await WaitForWaitingLockAsync(observer);

        var replacement = ReplaceRecordDocumentAsync(harness, recordId);
        var early = await Task.WhenAny(replacement, Task.Delay(750));
        Assert.NotEqual(replacement, early); // still waiting on the completion's Record lock

        await blockerTx.CommitAsync();
        var completed = await completion;
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        var replacementId = await replacement;
        Assert.Equal("Completed", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approval_tokens WHERE token_hash = $1 AND consumed_at IS NOT NULL",
            EmailApprovals.Hash(token)));
        Assert.Equal(2, await ScalarAsync<int>(harness,
            "SELECT revision FROM records.business_records WHERE id = $1", recordId));
        Assert.Equal(replacementId.ToString(), await ScalarAsync<string>(harness,
            "SELECT data->>'document' FROM records.business_records WHERE id = $1", recordId));
    }

    [Fact]
    public async Task Attachment_replacement_waits_for_the_approve_decision_source_lock()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, recordId, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);
        var intentId = await PageIntentAsync(harness, cookie);
        var signature = new SignatureSubmission("draw",
            Convert.ToBase64String(SignatureTestData.ValidPng()), IntentId: Guid.Parse(intentId));

        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using var blockerTx = await blocker.BeginTransactionAsync();
        await using (var lockTicket = new NpgsqlCommand(
            "SELECT id FROM email.approval_tickets WHERE id = $1 FOR UPDATE", blocker, blockerTx))
        {
            lockTicket.Parameters.AddWithValue(ticket.Id);
            await lockTicket.ExecuteNonQueryAsync();
        }
        var completion = harness.Workflows.CompleteTask(harness.ApplicationId, taskId,
            harness.ApproverId, [], ticket.Token.AssignmentRevision, "Accept", signature: signature,
            emailApproval: DecisionOf(ticket));
        await using var observer = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await observer.OpenAsync();
        await WaitForWaitingLockAsync(observer);

        var replacement = ReplaceRecordDocumentAsync(harness, recordId);
        var early = await Task.WhenAny(replacement, Task.Delay(750));
        Assert.NotEqual(replacement, early);

        await blockerTx.CommitAsync();
        var completed = await completion;
        Assert.True(completed.Status == TaskCompletionStatus.Completed,
            completed.Error ?? completed.Status.ToString());
        var replacementId = await replacement;
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'signature.recorded' AND details::text LIKE '%' || $1 || '%'",
            taskId));
        Assert.Equal(replacementId.ToString(), await ScalarAsync<string>(harness,
            "SELECT data->>'document' FROM records.business_records WHERE id = $1", recordId));
    }

    [Fact]
    public async Task Email_page_binding_refuses_a_replacement_and_reads_the_ticket_source()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, recordId, _) = await SeedTaskAsync(harness);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId);
        var (cookie, _) = await VerifyOkAsync(harness, token, secret);
        var ticket = await ResolveTicketFromCookieAsync(harness, cookie);

        var bound = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ApproverId, [], 1, default, ticket.Token.Binding);
        Assert.Equal(AttachmentOutcome.Ok, bound.Outcome);

        var replacementId = await ReplaceRecordDocumentAsync(harness, recordId);
        var previewsBefore = harness.Mayan.PagePreviewCalls.Count;
        var refused = await harness.Workflows.GetSignaturePageAsync(harness.ApplicationId, taskId,
            harness.ApproverId, [], 1, default, ticket.Token.Binding);
        Assert.NotEqual(AttachmentOutcome.Ok, refused.Outcome);
        Assert.Equal(previewsBefore, harness.Mayan.PagePreviewCalls.Count);
        using var page = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1",
            cookie: cookie);
        Assert.NotEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.NotEqual(replacementId, Guid.Empty);
    }

    [Fact]
    public async Task Token_and_ticket_are_refused_on_another_application_host()
    {
        await using var harness = await StartAsync(db);
        var secret = await EnrollAsync(harness, harness.ApproverId);
        var (taskId, _, _) = await SeedTaskAsync(harness);
        var (token, url, _) = await IssueAndReadAsync(harness, taskId);
        Assert.StartsWith($"https://{harness.Slug}.egx.test/sign/", url);

        var otherAppId = Guid.NewGuid();
        var otherSlug = $"other-{otherAppId:N}";
        await ExecuteAdminAsync(harness,
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, 'Other application')",
            otherAppId, otherSlug);
        var otherHost = $"{otherSlug}.egx.test";

        using (var wrongHost = await SendAsync(harness, HttpMethod.Post, $"/api/sign/{token}/verify",
                   new { code = CurrentCode(secret) }, host: otherHost))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrongHost.StatusCode);
            Assert.False(wrongHost.Headers.Contains("Set-Cookie"));
        }
        Assert.Equal(0L, await CountAsync(harness, "SELECT count(*) FROM email.approval_tickets"));

        var (cookie, csrf) = await VerifyOkAsync(harness, token, secret);
        using (var wrongSession = await SendAsync(harness, HttpMethod.Get, "/api/sign/session",
                   cookie: cookie, host: otherHost))
            Assert.Equal(HttpStatusCode.Unauthorized, wrongSession.StatusCode);
        using (var wrongPage = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/pages/1",
                   cookie: cookie, host: otherHost))
            Assert.Equal(HttpStatusCode.Unauthorized, wrongPage.StatusCode);
        using (var wrongDecision = await SendAsync(harness, HttpMethod.Post, "/api/sign/session/decision",
                   new { outcome = "Reject", comment = "cross host" }, cookie, csrf,
                   "http://localhost", host: otherHost))
            Assert.Equal(HttpStatusCode.Unauthorized, wrongDecision.StatusCode);
        using (var wrongReceipt = await SendAsync(harness, HttpMethod.Get, "/api/sign/session/receipt",
                   cookie: cookie, host: otherHost))
            Assert.Equal(HttpStatusCode.Unauthorized, wrongReceipt.StatusCode);
        Assert.Equal("Pending", await ScalarAsync<string>(harness,
            "SELECT state FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Contains(await AuditEventsAsync(harness), row =>
            row.Event == "email_approval.token_refused" && row.Details.Contains("\"reason\": \"wrong_host\""));
    }

    [Fact]
    public async Task Admin_start_sends_setup_link_only_to_approver_directory_email_and_reveals_nothing()
    {
        await using var harness = await StartAsync(db);
        var adminId = Guid.NewGuid().ToString();
        using (var adminEnroll = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/enroll",
                   new { }, user: adminId, admin: true))
        {
            Assert.Equal(HttpStatusCode.OK, adminEnroll.StatusCode);
            var body = await adminEnroll.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.TryGetProperty("revision", out _));
            Assert.True(body.TryGetProperty("expiresAt", out _));
            foreach (var forbidden in new[] { "handoffCode", "setupToken", "secret", "uri", "confirmationCode" })
                Assert.False(body.TryGetProperty(forbidden, out _), $"admin received {forbidden}");
            var raw = await adminEnroll.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sign/enroll", raw);
        }
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        Assert.False(await harness.Approvals.IsSetupPendingAsync(harness.OtherId));

        var (setupToken, setupUrl, deliveryId) = await ReadEnrollmentDeliveryAsync(harness, harness.OtherId);
        Assert.StartsWith($"https://{harness.Slug}.egx.test/sign/enroll/", setupUrl);
        Assert.DoesNotContain(setupToken, await AuditDumpAsync(harness));
        Assert.DoesNotContain(setupToken, await DeliveryDumpAsync(harness));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM audit.outbox_messages WHERE payload::text LIKE '%' || $1 || '%'",
            setupToken));

        var relay = new FakeRelaySender();
        await RunOutboxAsync(harness, relay, new FakeDirectory(
            new Dictionary<Guid, string> { [harness.OtherId] = "approver@egx.test" }));
        var email = Assert.Single(relay.Emails);
        Assert.Equal("approver@egx.test", email.To);
        Assert.Contains(setupUrl, email.Body);
        Assert.Contains("Set up your authenticator", email.HtmlBody!);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.email_deliveries WHERE id = $1 AND state = 'Sent' AND url_cipher IS NULL",
            deliveryId));
        Assert.Equal(1L, await CountAsync(harness,
            """
            SELECT count(*) FROM email.approver_totp_credentials
            WHERE user_id = $1 AND setup_hash IS NOT NULL AND secret_cipher IS NULL
              AND pending_secret_cipher IS NULL AND confirmed_at IS NULL
            """, harness.OtherId));

        // Admin alone cannot activate before the approver completes device setup.
        using (var activate = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/activate",
                   new { code = "ABCD2345" }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.BadRequest, activate.StatusCode);
        using (var adminConfirm = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/confirm",
                   new { code = "123456" }, user: adminId, admin: true))
            Assert.False(adminConfirm.IsSuccessStatusCode, "admin still has a confirmation route");
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
    }

    [Fact]
    public async Task Approver_setup_stays_pending_until_admin_activation_and_email_alone_cannot_make_eligible()
    {
        await using var harness = await StartAsync(db);
        var adminId = Guid.NewGuid().ToString();
        using (var adminEnroll = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/enroll",
                   new { }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.OK, adminEnroll.StatusCode);
        var (setupToken, _, _) = await ReadEnrollmentDeliveryAsync(harness, harness.OtherId);

        var approverSecret = Totp.NewSecret();
        var approverBytes = Totp.Base32Decode(approverSecret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        using (var wrong = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = approverSecret, code = Totp.Compute(approverBytes, step - 2) }))
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approver_totp_credentials WHERE user_id = $1 AND setup_hash IS NOT NULL",
            harness.OtherId));

        string confirmationCode;
        using (var setup = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = approverSecret, code = Totp.Compute(approverBytes, step) }))
        {
            Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            var body = await setup.Content.ReadFromJsonAsync<JsonElement>();
            confirmationCode = body.GetProperty("confirmationCode").GetString()!;
            Assert.Matches("^[A-Z2-9]{8}$", confirmationCode);
        }
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        Assert.True(await harness.Approvals.IsSetupPendingAsync(harness.OtherId));
        Assert.Equal(1L, await CountAsync(harness,
            """
            SELECT count(*) FROM email.approver_totp_credentials
            WHERE user_id = $1 AND secret_cipher IS NULL AND pending_secret_cipher IS NOT NULL
              AND confirmed_at IS NULL AND setup_hash IS NULL AND activation_code_hash IS NOT NULL
            """, harness.OtherId));

        // Mailbox access alone cannot make the approver eligible: token issuance refuses and
        // the signed-in confirm route cannot approve the pending admin-assisted setup.
        var (taskId, _, _) = await SeedTaskAsync(harness, assignee: harness.OtherId);
        var issued = await harness.Workflows.IssueEmailApprovalAsync(harness.ApplicationId, taskId,
            harness.OtherId, []);
        Assert.False(issued.Issued);
        Assert.Equal("totp_not_enrolled", issued.ErrorCode);
        using (var selfConfirm = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/confirm",
                   new { code = Totp.Compute(approverBytes, step) }, user: harness.OtherId.ToString()))
            Assert.Equal(HttpStatusCode.BadRequest, selfConfirm.StatusCode);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));

        // Single-use setup link.
        using (var reused = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = approverSecret, code = Totp.Compute(approverBytes, step) }))
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);

        // Wrong confirmation code, and a code presented for the wrong user, change nothing.
        using (var wrongCode = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/activate",
                   new { code = "ZZZZZZZZ" }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.BadRequest, wrongCode.StatusCode);
        using (var wrongUser = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.ApproverId}/totp/activate",
                   new { code = confirmationCode }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.ApproverId));

        using (var activate = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/activate",
                   new { code = confirmationCode }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.NoContent, activate.StatusCode);
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        Assert.False(await harness.Approvals.IsSetupPendingAsync(harness.OtherId));
        Assert.Equal(1L, await CountAsync(harness,
            """
            SELECT count(*) FROM email.approver_totp_credentials
            WHERE user_id = $1 AND secret_cipher IS NOT NULL AND pending_secret_cipher IS NULL
              AND confirmed_at IS NOT NULL AND activation_code_hash IS NULL
              AND setup_application_id IS NULL
            """, harness.OtherId));

        // The activated authenticator now works for an approval link.
        await RewindTotpAsync(harness, harness.OtherId);
        var (token, _, _) = await IssueAndReadAsync(harness, taskId, harness.OtherId);
        await VerifyOkAsync(harness, token, approverBytes);

        var audit = await AuditEventsAsync(harness);
        Assert.Contains(audit, row => row.Event == "email_approval.totp_setup_completed"
            && row.Details.Contains("\"path\": \"admin-assisted-setup\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_activated"
            && row.Details.Contains("\"path\": \"admin-assisted-activation\""));
        var dump = await AuditDumpAsync(harness);
        Assert.DoesNotContain(approverSecret, dump);
        Assert.DoesNotContain(setupToken, dump);
        Assert.DoesNotContain(confirmationCode, dump);
    }

    [Fact]
    public async Task Setup_link_is_application_bound_expiring_and_activation_is_application_bound()
    {
        await using var harness = await StartAsync(db);
        var adminId = Guid.NewGuid().ToString();
        using (var adminEnroll = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/enroll",
                   new { }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.OK, adminEnroll.StatusCode);
        var (setupToken, _, _) = await ReadEnrollmentDeliveryAsync(harness, harness.OtherId);

        var otherAppId = Guid.NewGuid();
        var otherSlug = $"other-{otherAppId:N}";
        await ExecuteAdminAsync(harness,
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, $2, 'Other application')",
            otherAppId, otherSlug);
        var approverSecret = Totp.NewSecret();
        var approverBytes = Totp.Base32Decode(approverSecret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        using (var wrongHost = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = approverSecret, code = Totp.Compute(approverBytes, step) },
                   host: $"{otherSlug}.egx.test"))
            Assert.Equal(HttpStatusCode.BadRequest, wrongHost.StatusCode);
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approver_totp_credentials WHERE user_id = $1 AND setup_hash IS NOT NULL",
            harness.OtherId));

        string confirmationCode;
        using (var setup = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = approverSecret, code = Totp.Compute(approverBytes, step) }))
        {
            Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            confirmationCode = (await setup.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("confirmationCode").GetString()!;
        }
        using (var wrongApp = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{otherAppId}/users/{harness.OtherId}/totp/activate",
                   new { code = confirmationCode }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.BadRequest, wrongApp.StatusCode);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        using (var activate = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/activate",
                   new { code = confirmationCode }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.NoContent, activate.StatusCode);
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.OtherId));

        // Expired setup link: start for the other approver, expire it, and confirm refuses.
        using (var expiring = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.ApproverId}/totp/enroll",
                   new { }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.OK, expiring.StatusCode);
        var (expiredToken, _, _) = await ReadEnrollmentDeliveryAsync(harness, harness.ApproverId);
        await ExecuteAdminAsync(harness,
            "UPDATE email.approver_totp_credentials SET setup_expires_at = clock_timestamp() - interval '1 minute' WHERE user_id = $1",
            harness.ApproverId);
        var expiredSecret = Totp.NewSecret();
        var expiredBytes = Totp.Base32Decode(expiredSecret);
        using (var expired = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{expiredToken}/confirm",
                   new { secret = expiredSecret, code = Totp.Compute(expiredBytes, step) }))
            Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.ApproverId));
        Assert.False(await harness.Approvals.IsSetupPendingAsync(harness.ApproverId));
    }

    [Fact]
    public async Task Enrollment_audit_failure_rolls_back_credential_mutations()
    {
        await using var harness = await StartAsync(db);
        static Task FailingAudit(NpgsqlConnection _, NpgsqlTransaction __) =>
            throw new InvalidOperationException("audit store down");
        static Task FailingUserAudit(NpgsqlConnection _, NpgsqlTransaction __, Guid ___, Guid? ____) =>
            throw new InvalidOperationException("audit store down");

        // Self enrollment: audit failure rolls back the pending secret and revision.
        var pending = await harness.Approvals.StartEnrollmentAsync(harness.ApproverId,
            harness.ApplicationId);
        var pendingBytes = Totp.Base32Decode(pending.Secret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        var beforeCipher = await ScalarAsync<string>(harness,
            "SELECT secret_cipher FROM email.approver_totp_credentials WHERE user_id = $1", harness.ApproverId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Approvals.ConfirmEnrollmentAsync(harness.ApproverId,
                Totp.Compute(pendingBytes, step), default, FailingAudit));
        Assert.Equal(beforeCipher, await ScalarAsync<string>(harness,
            "SELECT secret_cipher FROM email.approver_totp_credentials WHERE user_id = $1", harness.ApproverId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approver_totp_credentials WHERE user_id = $1 AND confirmed_at IS NOT NULL",
            harness.ApproverId));
        Assert.Equal(pending.Revision, await ScalarAsync<int>(harness,
            "SELECT enrollment_revision FROM email.approver_totp_credentials WHERE user_id = $1", harness.ApproverId));

        // A successful confirmation, then a reset whose audit fails leaves the seed confirmed.
        Assert.Equal(TotpConfirmStatus.Confirmed, await harness.Approvals.ConfirmEnrollmentAsync(
            harness.ApproverId, Totp.Compute(pendingBytes, step)));
        var confirmedCipher = await ScalarAsync<string>(harness,
            "SELECT secret_cipher FROM email.approver_totp_credentials WHERE user_id = $1", harness.ApproverId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Approvals.ResetAsync(harness.ApproverId, default, FailingAudit));
        Assert.Equal(confirmedCipher, await ScalarAsync<string>(harness,
            "SELECT secret_cipher FROM email.approver_totp_credentials WHERE user_id = $1", harness.ApproverId));
        Assert.Equal(1L, await CountAsync(harness,
            "SELECT count(*) FROM email.approver_totp_credentials WHERE user_id = $1 AND confirmed_at IS NOT NULL",
            harness.ApproverId));

        // Admin-assisted start: audit failure rolls back the credential, delivery and outbox.
        var adminId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Workflows.StartAdminTotpEnrollmentAsync(harness.ApplicationId, harness.OtherId,
                adminId, default, FailingAudit));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.approver_totp_credentials WHERE user_id = $1", harness.OtherId));
        Assert.Equal(0L, await CountAsync(harness,
            "SELECT count(*) FROM email.email_deliveries WHERE user_id = $1 AND purpose = 'enrollment'",
            harness.OtherId));

        // Admin-assisted setup confirmation: audit failure leaves the setup link pending and
        // no pending secret or confirmation code recorded.
        var started = await harness.Workflows.StartAdminTotpEnrollmentAsync(harness.ApplicationId,
            harness.OtherId, adminId);
        Assert.True(started.Revision > 0);
        var (setupToken, _, _) = await ReadEnrollmentDeliveryAsync(harness, harness.OtherId);
        var approverSecret = Totp.NewSecret();
        var approverBytes = Totp.Base32Decode(approverSecret);
        var approverStep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Approvals.ConfirmAdminEnrollmentSetupAsync(setupToken, approverSecret,
                Totp.Compute(approverBytes, approverStep), harness.ApplicationId, default,
                FailingUserAudit));
        Assert.Equal("0:0:1:0", await ScalarAsync<string>(harness,
            """
            SELECT (CASE WHEN secret_cipher IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN pending_secret_cipher IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN setup_hash IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN confirmed_at IS NULL THEN 0 ELSE 1 END)
            FROM email.approver_totp_credentials WHERE user_id = $1
            """, harness.OtherId));
        var setup = await harness.Approvals.ConfirmAdminEnrollmentSetupAsync(setupToken,
            approverSecret, Totp.Compute(approverBytes, approverStep), harness.ApplicationId);
        Assert.Equal(TotpConfirmStatus.Confirmed, setup.Status);
        Assert.NotNull(setup.ConfirmationCode);

        // Activation: audit failure rolls back the confirmed credential.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Approvals.ActivateAdminEnrollmentAsync(harness.OtherId, setup.ConfirmationCode,
                harness.ApplicationId, adminId, default, FailingUserAudit));
        Assert.Equal("0:1:1:0", await ScalarAsync<string>(harness,
            """
            SELECT (CASE WHEN secret_cipher IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN pending_secret_cipher IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN activation_code_hash IS NULL THEN 0 ELSE 1 END) || ':' ||
                   (CASE WHEN confirmed_at IS NULL THEN 0 ELSE 1 END)
            FROM email.approver_totp_credentials WHERE user_id = $1
            """, harness.OtherId));
        Assert.Equal(TotpConfirmStatus.Confirmed,
            await harness.Approvals.ActivateAdminEnrollmentAsync(harness.OtherId, setup.ConfirmationCode,
                harness.ApplicationId, adminId));
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
    }

    [Fact]
    public async Task Totp_enrollment_endpoints_show_secret_once_confirm_and_audit_without_secret()
    {
        await using var harness = await StartAsync(db);
        using var enroll = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/enroll",
            new { }, user: harness.ApproverId.ToString());
        Assert.Equal(HttpStatusCode.OK, enroll.StatusCode);
        var enrollment = await enroll.Content.ReadFromJsonAsync<JsonElement>();
        var secret = enrollment.GetProperty("secret").GetString()!;
        Assert.StartsWith("otpauth://totp/", enrollment.GetProperty("uri").GetString());
        using (var status = await SendAsync(harness, HttpMethod.Get, "/api/account/totp",
                   user: harness.ApproverId.ToString()))
        {
            var body = await status.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("confirmed").GetBoolean());
        }
        // A second call returns a fresh pending secret (re-enrollment), never the old one.
        using (var again = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/enroll",
                   new { }, user: harness.ApproverId.ToString()))
        {
            var second = await again.Content.ReadFromJsonAsync<JsonElement>();
            Assert.NotEqual(secret, second.GetProperty("secret").GetString());
            secret = second.GetProperty("secret").GetString()!;
        }
        var secretBytes = Totp.Base32Decode(secret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        using (var confirm = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/confirm",
                   new { code = Totp.Compute(secretBytes, step - 1) }, user: harness.ApproverId.ToString()))
            Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        using (var status = await SendAsync(harness, HttpMethod.Get, "/api/account/totp",
                   user: harness.ApproverId.ToString()))
        {
            var body = await status.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("confirmed").GetBoolean());
        }

        // Admin-assisted enrollment for an approver who will not log in: admin gets only a
        // handoff code, and the approver confirms with their own generated seed; then reset.
        var adminId = Guid.NewGuid().ToString();
        using (var adminEnroll = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/enroll",
                   new { }, user: adminId, admin: true))
        {
            Assert.Equal(HttpStatusCode.OK, adminEnroll.StatusCode);
            var body = await adminEnroll.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.TryGetProperty("secret", out _));
            Assert.False(body.TryGetProperty("uri", out _));
            Assert.False(body.TryGetProperty("handoffCode", out _));
        }
        var (setupToken, _, _) = await ReadEnrollmentDeliveryAsync(harness, harness.OtherId);
        var otherSecret = Totp.NewSecret();
        var otherBytes = Totp.Base32Decode(otherSecret);
        var handoffStep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        string confirmationCode;
        using (var setup = await SendAsync(harness, HttpMethod.Post,
                   $"/api/sign/enroll/{setupToken}/confirm",
                   new { secret = otherSecret, code = Totp.Compute(otherBytes, handoffStep) }))
        {
            Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            confirmationCode = (await setup.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("confirmationCode").GetString()!;
        }
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        using (var activate = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/activate",
                   new { code = confirmationCode }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.NoContent, activate.StatusCode);
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        using (var reset = await SendAsync(harness, HttpMethod.Post,
                   $"/api/admin/applications/{harness.ApplicationId}/users/{harness.OtherId}/totp/reset",
                   new { }, user: adminId, admin: true))
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.False(await harness.Approvals.IsConfirmedAsync(harness.OtherId));
        // An anonymous caller cannot enroll.
        using (var anonymous = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/enroll", new { }))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var audit = await AuditEventsAsync(harness);
        Assert.Contains(audit, row => row.Event == "email_approval.totp_enroll_started"
            && row.Details.Contains("\"path\": \"self\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_enroll_started"
            && row.Details.Contains("\"path\": \"admin-assisted\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_setup_completed"
            && row.Details.Contains("\"path\": \"admin-assisted-setup\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_activated"
            && row.Details.Contains("\"path\": \"admin-assisted-activation\""));
        Assert.Contains(audit, row => row.Event == "email_approval.totp_reset"
            && row.Details.Contains("\"path\": \"admin-assisted\""));
        var dump = await AuditDumpAsync(harness);
        Assert.DoesNotContain(secret, dump);
        Assert.DoesNotContain(otherSecret, dump);
        Assert.DoesNotContain(setupToken, dump);
        Assert.DoesNotContain(confirmationCode, dump);
        Assert.DoesNotContain("otpauth://", dump);
    }

    [Fact]
    public async Task Self_enrollment_seals_an_approver_generated_secret()
    {
        await using var harness = await StartAsync(db);
        var localSecret = Totp.NewSecret();
        using (var enroll = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/enroll",
                   new { secret = localSecret }, user: harness.ApproverId.ToString()))
            Assert.Equal(HttpStatusCode.OK, enroll.StatusCode);
        var bytes = Totp.Base32Decode(localSecret);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds;
        using (var confirm = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/confirm",
                   new { code = Totp.Compute(bytes, step) }, user: harness.ApproverId.ToString()))
            Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        Assert.True(await harness.Approvals.IsConfirmedAsync(harness.ApproverId));
        Assert.DoesNotContain(localSecret, await AuditDumpAsync(harness));
        using (var invalid = await SendAsync(harness, HttpMethod.Post, "/api/account/totp/enroll",
                   new { secret = "not-base32!" }, user: harness.ApproverId.ToString()))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public void Totp_matches_rfc6238_vector_and_rejects_replay()
    {
        var secret = Totp.Base32Decode("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        var at = DateTimeOffset.FromUnixTimeSeconds(59);
        Assert.Equal("287082", Totp.Compute(secret, 59 / 30));
        Assert.Equal(1L, Totp.Verify(secret, "287082", at));
        Assert.Null(Totp.Verify(secret, "287083", at));
        Assert.Null(Totp.Verify(secret, "12345", at));
    }

    private static async Task<EmailApprovalTicketContext> ResolveTicketFromCookieAsync(Harness harness,
        string cookie)
    {
        var prefix = EmailApprovalEndpoints.CookieName + "=";
        var raw = cookie.StartsWith(prefix, StringComparison.Ordinal) ? cookie[prefix.Length..] : cookie;
        if (raw.Contains(';')) raw = raw[..raw.IndexOf(';')];
        var ticket = await harness.Approvals.ResolveTicketAsync(raw);
        Assert.NotNull(ticket);
        return ticket!;
    }

    private static EmailApprovalDecision DecisionOf(EmailApprovalTicketContext ticket) =>
        new(ticket.TokenId, ticket.Token.TokenHash, ticket.Id, ticket.ApproverId,
            ticket.Token.AssignmentRevision, ticket.Token.Binding);

    private static Task RewindTotpAsync(Harness harness, Guid userId) =>
        ExecuteAdminAsync(harness,
            "UPDATE email.approver_totp_credentials SET last_timestep = last_timestep - 3 WHERE user_id = $1",
            userId);

    private static async Task<Guid> ReplaceRecordDocumentAsync(Harness harness, Guid recordId, int revision = 1)
    {
        await ExecuteAdminAsync(harness,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'clerk', 'write', 'Disclosure', 'document')
            ON CONFLICT DO NOTHING
            """, harness.ApplicationId);
        var bytes = SignatureTestData.Pdf(1, "BT /F1 12 Tf 72 720 Td (Replaced) Tj ET");
        var replacementId = Guid.NewGuid();
        var docId = harness.Mayan.SeedDocument(1, $"repl-{replacementId:N}", bytes);
        await ExecuteAdminAsync(harness,
            """
            INSERT INTO records.attachments
                (id, application_id, record_id, field, file_name, declared_content_type, stored_content_type,
                 size_bytes, sha256, scan_state, storage_key, uploaded_by, partner_owner_id,
                 document_id, document_file_id, document_state)
            VALUES ($1, $2, $3, 'document', 'replaced.pdf', 'application/pdf', 'application/pdf', $4,
                    $5, 'Clean', $6, $7, NULL, $8::bigint, $9::bigint, 'Stored')
            """, replacementId, harness.ApplicationId, recordId, bytes.LongLength,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            $"clean/{harness.ApplicationId:N}/{replacementId:N}", harness.ApproverId, docId, docId + 1000);
        // Through Records (the only path to Business Records), not direct SQL, so the real
        // Attachment replacement lock is exercised.
        var records = harness.Services.GetRequiredService<IRecords>();
        var written = await records.UpdateAsync(harness.ApplicationId, harness.ApproverId, [],
            "Disclosure", recordId, revision,
            JsonSerializer.Serialize(new { document = replacementId.ToString() }), 1);
        Assert.Equal(RecordOutcome.Ok, written.Outcome);
        return replacementId;
    }

    private static async Task WaitForWaitingLockAsync(NpgsqlConnection observer)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        long waiting = 0;
        while (DateTime.UtcNow < deadline)
        {
            waiting = await ScalarAsync<long>(observer,
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND state = 'active'
                  AND pid <> pg_backend_pid()
                """);
            if (waiting > 0) return;
            await Task.Delay(20);
        }
        Assert.Fail("the decision did not block on the held row lock");
    }

    private static async Task ExecuteAdminAsync(Harness harness, string sql, params object[] args)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, sql, args);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<T> ScalarAsync<T>(Harness harness, string sql, params object[] args)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        return await ScalarAsync<T>(admin, sql, args);
    }

    private static async Task<long> CountAsync(Harness harness, string sql, params object[] args) =>
        await ScalarAsync<long>(harness, sql, args);

    private static async Task<string> PageIntentAsync(Harness harness, string cookie, int page = 1)
    {
        using var response = await SendAsync(harness, HttpMethod.Get,
            $"/api/sign/session/pages/{page}", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-Signature-Intent", out var values));
        var intentId = Assert.Single(values);
        Assert.True(Guid.TryParse(intentId, out _));
        return intentId;
    }

    private static async Task<string> AuditDumpAsync(Harness harness)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        return await ScalarAsync<string>(admin,
            "SELECT coalesce(string_agg(event_type || actor || details::text, ' '), '') FROM audit.audit_records");
    }

    private static async Task<string> DeliveryDumpAsync(Harness harness)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        return await ScalarAsync<string>(admin,
            "SELECT coalesce(string_agg(coalesce(html_cipher,'') || coalesce(url_cipher,''), ' '), '') FROM email.email_deliveries");
    }

    private static async Task<IReadOnlyList<(string Event, string Details)>> AuditEventsAsync(Harness harness)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT event_type, details::text FROM audit.audit_records ORDER BY seq", admin);
        var rows = new List<(string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    private static int CountOccurrences(string haystack, string needle) =>
        needle.Length == 0 ? 0 : (haystack.Length - haystack.Replace(needle, "").Length) / needle.Length;

    private sealed class BlockingRelaySender : IRelaySender
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<RelayEmail> Emails { get; } = [];
        public async Task SendAsync(RelayEmail email, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            Emails.Add(email);
        }
    }

    private sealed class FakeRelaySender : IRelaySender
    {
        public List<RelayEmail> Emails { get; } = [];
        public Task SendAsync(RelayEmail email, CancellationToken ct)
        {
            Emails.Add(email);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDirectory(IReadOnlyDictionary<Guid, string> emails) : IDirectory
    {
        public Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName,
            CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);
        public Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(emails.ContainsKey(userId) ? userId : (Guid?)null);
        public Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(emails.GetValueOrDefault(userId));
        public Task<string?> FindManagerDistinguishedNameAsync(Guid userId,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DirectoryUser>>([]);
        public Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DirectoryGroup>>([]);
    }
}
