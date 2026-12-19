using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #85: Partner Disclosure flow over HTTP — Partner scoping of <c>/api/records/disclosure/mine</c>,
/// no total/count leakage, no <c>partner_owner_id</c> override, and cross-Partner isolation across
/// records, receipts and history.
/// </summary>
[Collection("Postgres")]
public sealed class PartnerDisclosureTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private const string PlatformDomain = "egx.test";
    private const string Entity = "Disclosure";
    private static readonly Uri DisclosureOrigin = new($"https://disclosure.{PlatformDomain}");

    private static readonly Guid PartnerA = Guid.Parse("85000000-0000-0000-0000-00000000000a");
    private static readonly Guid PartnerB = Guid.Parse("85000000-0000-0000-0000-00000000000b");

    private static readonly Guid PreparerA = Guid.Parse("85000000-0000-0000-0000-000000000011");
    private static readonly Guid ApproverA = Guid.Parse("85000000-0000-0000-0000-000000000012");
    private static readonly Guid AdminA = Guid.Parse("85000000-0000-0000-0000-000000000013");
    private static readonly Guid PreparerB = Guid.Parse("85000000-0000-0000-0000-000000000021");
    private static readonly Guid ApproverB = Guid.Parse("85000000-0000-0000-0000-000000000022");
    private static readonly Guid AdminB = Guid.Parse("85000000-0000-0000-0000-000000000023");
    private static readonly Guid ExaminerL1 = Guid.Parse("85000000-0000-0000-0000-000000000031");
    private static readonly Guid ExaminerL2 = Guid.Parse("85000000-0000-0000-0000-000000000032");

    private const string DisclosureModel =
        """
        {
          "fields": [
            {"name": "reference", "type": "string"},
            {"name": "title", "type": "string", "required": true},
            {"name": "amount", "type": "decimal", "precision": 18, "scale": 2},
            {"name": "reason", "type": "string"},
            {"name": "submittedAt", "type": "datetime"},
            {"name": "status", "type": "string"},
            {"name": "returnNote", "type": "string"},
            {"name": "examinerNotes", "type": "string"}
          ]
        }
        """;

    [Fact]
    public async Task Mine_scoped_by_partner()
    {
        await db.ResetDataAsync();
        using var factory = new PartnerDisclosureFactory();
        var appId = await SeedPilotAsync(factory);

        var olderId = await SeedRecordWithSubmissionAsync(appId, PreparerA, PartnerA, submissionNo: 1,
            reference: "DISC-2026-000101", title: "Q1 Disclosure", submittedAt: "2026-12-10T09:00:00Z",
            status: "Returned", returnNote: "Attach signed board minutes", examinerNotes: "Secret A1");
        var newerId = await SeedRecordWithSubmissionAsync(appId, PreparerA, PartnerA, submissionNo: 2,
            reference: "DISC-2026-000102", title: "Board meeting minutes", submittedAt: "2026-12-11T09:00:00Z",
            status: "Submitted", returnNote: null, examinerNotes: "Secret A2");
        await SeedRecordWithSubmissionAsync(appId, PreparerB, PartnerB, submissionNo: 3,
            reference: "DISC-2026-000201", title: "Partner B secret", submittedAt: "2026-12-12T09:00:00Z",
            status: "Submitted", returnNote: null, examinerNotes: "Secret B1");

        using var preparerA = await ClientAsync(factory, "preparer-a");
        using var response = await preparerA.GetAsync("/api/records/disclosure/mine?take=10&skip=0");
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK, got {(int)response.StatusCode} {response.StatusCode}: {raw}");
        Assert.False(response.Headers.Contains("X-Total-Count"));
        Assert.DoesNotContain("Partner B secret", raw);
        Assert.DoesNotContain("Secret A1", raw);
        Assert.DoesNotContain("Secret A2", raw);
        Assert.DoesNotContain("\"total\"", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"count\"", raw, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(raw);
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);

        // Ordered by submittedAt desc (newer first).
        Assert.Equal(newerId, items[0].GetProperty("id").GetGuid());
        Assert.Equal("DISC-2026-000102", items[0].GetProperty("reference").GetString());
        Assert.Equal("Board meeting minutes", items[0].GetProperty("title").GetString());
        Assert.Equal("Submitted", items[0].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("returnNote").ValueKind);
        var receipt0 = items[0].GetProperty("receipt");
        Assert.Equal(2, receipt0.GetProperty("submissionNo").GetInt32());
        Assert.StartsWith("sha256:", receipt0.GetProperty("contentHash").GetString());
        Assert.Equal(TimeSpan.Zero, DateTimeOffset.Parse(receipt0.GetProperty("submittedAt").GetString()!).Offset);

        Assert.Equal(olderId, items[1].GetProperty("id").GetGuid());
        Assert.Equal("Returned", items[1].GetProperty("status").GetString());
        Assert.Equal("Attach signed board minutes", items[1].GetProperty("returnNote").GetString());
        Assert.Equal(1, items[1].GetProperty("receipt").GetProperty("submissionNo").GetInt32());

        // Paging with take + skip drops the first skip rows.
        using var paged = await preparerA.GetAsync("/api/records/disclosure/mine?take=1&skip=1");
        Assert.Equal(HttpStatusCode.OK, paged.StatusCode);
        using var pagedDoc = JsonDocument.Parse(await paged.Content.ReadAsStringAsync());
        var pagedItem = Assert.Single(pagedDoc.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(olderId, pagedItem.GetProperty("id").GetGuid());

        // A partner query parameter is never read.
        using var forgedParam = await preparerA.GetAsync($"/api/records/disclosure/mine?partner={PartnerB}");
        Assert.Equal(HttpStatusCode.OK, forgedParam.StatusCode);
        using var forgedDoc = JsonDocument.Parse(await forgedParam.Content.ReadAsStringAsync());
        Assert.Equal(2, forgedDoc.RootElement.GetProperty("items").GetArrayLength());

        // Bounds validation: take 1..25, skip 0..25.
        foreach (var bad in new[] { "take=0", "take=26", "skip=-1", "skip=26", "take=abc", "skip=xyz" })
        {
            using var invalid = await preparerA.GetAsync($"/api/records/disclosure/mine?{bad}");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var err = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
            Assert.Equal("range_out_of_bounds", err.RootElement.GetProperty("error").GetString());
            Assert.Equal(25, err.RootElement.GetProperty("max").GetInt32());
        }

        // Internal users (Examiner L1) are refused with 403 partner_only; anonymous gets 401.
        using var examiner = await ClientAsync(factory, "examiner-l1");
        using var examinerResp = await examiner.GetAsync("/api/records/disclosure/mine");
        Assert.Equal(HttpStatusCode.Forbidden, examinerResp.StatusCode);
        using var examinerErr = JsonDocument.Parse(await examinerResp.Content.ReadAsStringAsync());
        Assert.Equal("partner_only", examinerErr.RootElement.GetProperty("error").GetString());

        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = DisclosureOrigin });
        using var anonResp = await anonymous.GetAsync("/api/records/disclosure/mine");
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        // Sending partner_owner_id in a create body gets 400 partner_owner_not_settable.
        using var spoofOwner = await preparerA.PostAsJsonAsync($"/api/records/{Entity}", new
        {
            title = "Attempted owner override",
            partner_owner_id = PartnerB,
        });
        Assert.Equal(HttpStatusCode.BadRequest, spoofOwner.StatusCode);
        using var spoofErr = JsonDocument.Parse(await spoofOwner.Content.ReadAsStringAsync());
        Assert.Equal("partner_owner_not_settable", spoofErr.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Foreign_partner_sees_nothing()
    {
        await db.ResetDataAsync();
        using var factory = new PartnerDisclosureFactory();
        var appId = await SeedPilotAsync(factory);

        var partnerARecord = await SeedRecordWithSubmissionAsync(appId, PreparerA, PartnerA, submissionNo: 1,
            reference: "DISC-2026-000301", title: "Confidential Partner A filing",
            submittedAt: "2026-12-11T10:00:00Z", status: "Submitted", returnNote: null,
            examinerNotes: "Internal examiner comment");

        using var preparerB = await ClientAsync(factory, "preparer-b");
        using var mine = await preparerB.GetAsync("/api/records/disclosure/mine");
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.False(mine.Headers.Contains("X-Total-Count"));
        var mineJson = await mine.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Confidential Partner A filing", mineJson);
        Assert.DoesNotContain("\"total\"", mineJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"count\"", mineJson, StringComparison.OrdinalIgnoreCase);
        using var mineDoc = JsonDocument.Parse(mineJson);
        Assert.Empty(mineDoc.RootElement.GetProperty("items").EnumerateArray());

        // Cross-Partner direct reads (record, submission receipt, history, update) are all 404.
        using var recordResp = await preparerB.GetAsync($"/api/records/{Entity}/{partnerARecord}");
        Assert.Equal(HttpStatusCode.NotFound, recordResp.StatusCode);

        using var receiptResp = await preparerB.GetAsync($"/api/records/{Entity}/{partnerARecord}/submissions/1");
        Assert.Equal(HttpStatusCode.NotFound, receiptResp.StatusCode);

        using var historyResp = await preparerB.GetAsync($"/api/records/{Entity}/{partnerARecord}/history");
        Assert.Equal(HttpStatusCode.NotFound, historyResp.StatusCode);

        using var updateResp = await preparerB.PutAsJsonAsync($"/api/records/{Entity}/{partnerARecord}", new
        {
            revision = 1,
            data = new { title = "Tampered" },
        });
        Assert.Equal(HttpStatusCode.NotFound, updateResp.StatusCode);
    }

    private async Task<Guid> SeedPilotAsync(PartnerDisclosureFactory factory)
    {
        var applications = factory.Services.GetRequiredService<IApplications>();
        var access = factory.Services.GetRequiredService<IAccess>();
        var records = factory.Services.GetRequiredService<IRecords>();

        await db.AdminExecuteAsync("DELETE FROM applications.applications WHERE slug = 'disclosure'");
        var app = await applications.CreateAsync("disclosure", "Disclosure")
            ?? throw new InvalidOperationException("Failed to create disclosure application.");
        await db.AdminExecuteAsync($"UPDATE applications.applications SET external = true WHERE id = '{app.Id}'");

        var draft = await applications.SaveDraftAsync(app.Id, AdminA, DefinitionKind.DataModel, Entity, DisclosureModel, 0);
        await applications.PublishAsync(app.Id, ExaminerL1, "examiner-l1",
            [new DraftDefinition(DefinitionKind.DataModel, Entity, DisclosureModel, draft.Revision)], []);

        foreach (var role in new[] { "partner-admin", "preparer", "approver", "examiner-l1", "examiner-l2" })
            await access.DefineRoleAsync(app.Id, role);

        var partnerReadable = new[] { "reference", "title", "amount", "reason", "submittedAt", "status", "returnNote" };
        foreach (var role in new[] { "partner-admin", "preparer", "approver" })
        {
            await access.GrantPermissionAsync(app.Id, role, "read", Entity);
            await access.GrantPermissionAsync(app.Id, role, "create", Entity);
            await access.GrantPermissionAsync(app.Id, role, "write", Entity);
            foreach (var field in partnerReadable)
            {
                await access.GrantPermissionAsync(app.Id, role, "read", Entity, field);
                await access.GrantPermissionAsync(app.Id, role, "write", Entity, field);
            }
        }
        foreach (var role in new[] { "examiner-l1", "examiner-l2" })
        {
            await access.GrantPermissionAsync(app.Id, role, "read", Entity);
            foreach (var field in partnerReadable.Append("examinerNotes"))
                await access.GrantPermissionAsync(app.Id, role, "read", Entity, field);
            await access.GrantPermissionAsync(app.Id, role, "write", Entity, "examinerNotes");
        }

        await SeedPartnerAsync(PartnerA, "partner-a", "Partner A",
            (AdminA, "partner-admin"), (PreparerA, "preparer"), (ApproverA, "approver"));
        await SeedPartnerAsync(PartnerB, "partner-b", "Partner B",
            (AdminB, "partner-admin"), (PreparerB, "preparer"), (ApproverB, "approver"));

        foreach (var (user, role) in new[]
        {
            (AdminA, "partner-admin"), (PreparerA, "preparer"), (ApproverA, "approver"),
            (AdminB, "partner-admin"), (PreparerB, "preparer"), (ApproverB, "approver"),
            (ExaminerL1, "examiner-l1"), (ExaminerL2, "examiner-l2"),
        })
        {
            await access.GrantMembershipAsync(app.Id, user, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(app.Id, role, user);
        }

        return app.Id;

        async Task SeedPartnerAsync(Guid partnerId, string key, string name,
            params (Guid UserId, string Role)[] members)
        {
            await db.AdminExecuteAsync(
                $"INSERT INTO access.partners (id, key, name) VALUES ('{partnerId}', '{key}', '{name}')");
            foreach (var (userId, _) in members)
            {
                await db.AdminExecuteAsync(
                    $"INSERT INTO access.partner_users (user_id, partner_id) VALUES ('{userId}', '{partnerId}')");
            }
        }
    }

    private async Task<Guid> SeedRecordWithSubmissionAsync(
        Guid appId, Guid submittedBy, Guid partnerId, int submissionNo,
        string reference, string title, string submittedAt, string status,
        string? returnNote, string examinerNotes)
    {
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var payload = new JsonObject
        {
            ["reference"] = reference,
            ["title"] = title,
            ["amount"] = "1250.50",
            ["reason"] = "Annual disclosure",
            ["submittedAt"] = submittedAt,
            ["status"] = status,
            ["returnNote"] = returnNote,
            ["examinerNotes"] = examinerNotes,
        }.ToJsonString();

        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using (var rec = new NpgsqlCommand(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version, partner_owner_id)
            VALUES ($1, $2, $3, $4::jsonb, 1, 1, $5)
            """, conn))
        {
            rec.Parameters.AddWithValue(recordId);
            rec.Parameters.AddWithValue(appId);
            rec.Parameters.AddWithValue(Entity);
            rec.Parameters.AddWithValue(payload);
            rec.Parameters.AddWithValue(partnerId);
            await rec.ExecuteNonQueryAsync();
        }
        await using (var task = new NpgsqlCommand(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, workflow_instance_id, activity_id,
                 form_key, form_version, record_id, allowed_outcomes, submission_point, partner_owner_id)
            VALUES ($1, $2, $3, 'Submit disclosure', $4, 'submit', 'disclosure.submit', 1, $5, '{Submit}', true, $6)
            """, conn))
        {
            task.Parameters.AddWithValue(taskId);
            task.Parameters.AddWithValue(appId);
            task.Parameters.AddWithValue(submittedBy);
            task.Parameters.AddWithValue($"instance-{taskId:N}");
            task.Parameters.AddWithValue(recordId);
            task.Parameters.AddWithValue(partnerId);
            await task.ExecuteNonQueryAsync();
        }
        await using (var sub = new NpgsqlCommand(
            """
            INSERT INTO records.form_submissions
                (id, application_id, partner_owner_id, submission_no, record_id, human_task_id,
                 form_key, form_version, data, attachments, content_sha256, submitted_by, submitted_at, receipt_ref)
            VALUES ($1, $2, $3, $4, $5, $6, 'disclosure.submit', 1, $7::jsonb, '[]'::jsonb, $8, $9, $10, $11)
            """, conn))
        {
            sub.Parameters.AddWithValue(Guid.NewGuid());
            sub.Parameters.AddWithValue(appId);
            sub.Parameters.AddWithValue(partnerId);
            sub.Parameters.AddWithValue(submissionNo);
            sub.Parameters.AddWithValue(recordId);
            sub.Parameters.AddWithValue(taskId);
            sub.Parameters.AddWithValue(payload);
            sub.Parameters.AddWithValue(new string((char)('0' + submissionNo), 64));
            sub.Parameters.AddWithValue(submittedBy.ToString());
            sub.Parameters.AddWithValue(DateTimeOffset.Parse(submittedAt));
            sub.Parameters.AddWithValue(reference);
            await sub.ExecuteNonQueryAsync();
        }
        return recordId;
    }

    private static async Task<HttpClient> ClientAsync(WebApplicationFactory<Program> factory, string role)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = DisclosureOrigin });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/bff/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf.GetProperty("token").GetString());
        return client;
    }

    private sealed class PartnerDisclosureFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = "http://127.0.0.1:9/realms/test",
                    ["Auth:ClientId"] = "test",
                    ["Auth:ClientSecret"] = "test",
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Platform:Domain"] = PlatformDomain,
                    ["Platform:StudioUrl"] = "",
                    ["Platform:RuntimeAudience"] = "egx-api",
                    ["Platform:InternalClient:ClientSecret"] = "test-internal",
                    ["Access:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("access"),
                    ["Applications:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("applications"),
                    ["Applications:AppConnectionString"] = SharedTablesFixture.ConnectionStringFor("app"),
                    ["Records:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("records"),
                    ["Workflows:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("workflows"),
                    ["Audit:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("audit"),
                    ["Audit:ReaderConnectionString"] = AuditFixture.ReaderConnectionString,
                    ["Endpoints:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("app"),
                    ["Integrations:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("integrations"),
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<AuthenticationOptions>(options =>
                    options.SchemeMap[CookieAuthenticationDefaults.AuthenticationScheme].HandlerType =
                        typeof(TestAuthHandler));
            });
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            if (string.IsNullOrEmpty(role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var userId = role switch
            {
                "preparer-a" => PreparerA,
                "approver-a" => ApproverA,
                "admin-a" => AdminA,
                "preparer-b" => PreparerB,
                "approver-b" => ApproverB,
                "admin-b" => AdminB,
                "examiner-l1" => ExaminerL1,
                "examiner-l2" => ExaminerL2,
                _ => Guid.Empty,
            };
            if (userId == Guid.Empty)
                return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim>
            {
                new("sub", userId.ToString()),
                new("preferred_username", role),
            };
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
