using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Export;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class PackageExportTests(SharedTablesFixture db, AuditActionFixture api)
    : IClassFixture<SharedTablesFixture>, IClassFixture<AuditActionFixture>
{
    private static readonly Guid AppId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Member = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private const string ValidForm = """{"display":"form","components":[{"type":"textfield","key":"name"}]}""";
    private const string WorkflowVersionId = "0f1e2d3c-0000-0000-0000-000000000000";
    private readonly ApplicationPackage package = new(SharedTablesFixture.ConnectionStringFor("applications"));

    [Fact]
    public async Task Package_has_no_secrets_or_data()
    {
        await db.ResetDataAsync();
        await SeedReleaseWithSecretAndRecordAsync(db, AppId, releaseNo: 1);
        var zip = await package.ExportAsync(AppId, 1);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var text = string.Join("\n", archive.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()));
        Assert.DoesNotContain("super-secret-value", text);
        Assert.DoesNotContain("Amira Hassan", text);
        Assert.DoesNotContain("55555555-5555-5555-5555-555555555555", text);
        Assert.DoesNotContain("seeded-grantee", text);
    }

    [Fact]
    public async Task Round_trip_preserves_release_numbers()
    {
        await db.ResetDataAsync();
        await SeedReleaseWithSecretAndRecordAsync(db, AppId, releaseNo: 1);
        var first = await package.ExportAsync(AppId, 1);
        var second = await package.ExportAsync(AppId, 1);
        Assert.Equal(first, second);

        using var archive = new ZipArchive(new MemoryStream(first), ZipArchiveMode.Read);
        var paths = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Equal(paths.OrderBy(path => path, StringComparer.Ordinal), paths);
        Assert.All(archive.Entries, entry =>
            Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0), entry.LastWriteTime.DateTime));

        var manifestBytes = ReadBytes(archive.GetEntry("manifest.json")!);
        Assert.False(manifestBytes.Length >= 3 && manifestBytes[0] == 0xEF
            && manifestBytes[1] == 0xBB && manifestBytes[2] == 0xBF);
        var manifestText = Encoding.UTF8.GetString(manifestBytes);
        Assert.DoesNotContain("\n", manifestText);
        Assert.StartsWith(
            "{\"packageVersion\":1,\"application\":{\"key\":\"pilot\",\"name\":\"Pilot\"},\"releaseNo\":1," +
            "\"definitions\":[{\"kind\":\"Form\",\"key\":\"Disclosure\",\"version\":2}]," +
            "\"workflows\":[{\"key\":\"disclosure-review\",\"versionId\":\"" + WorkflowVersionId + "\"}]," +
            "\"plugins\":[],\"contentSha256\":\"",
            manifestText);

        using var manifest = JsonDocument.Parse(manifestBytes);
        var root = manifest.RootElement;
        Assert.Equal(1, root.GetProperty("packageVersion").GetInt32());
        Assert.Equal("pilot", root.GetProperty("application").GetProperty("key").GetString());
        Assert.Equal("Pilot", root.GetProperty("application").GetProperty("name").GetString());
        Assert.Equal(1, root.GetProperty("releaseNo").GetInt32());
        var pin = Assert.Single(root.GetProperty("definitions").EnumerateArray());
        Assert.Equal("Form", pin.GetProperty("kind").GetString());
        Assert.Equal("Disclosure", pin.GetProperty("key").GetString());
        Assert.Equal(2, pin.GetProperty("version").GetInt32());
        var workflow = Assert.Single(root.GetProperty("workflows").EnumerateArray());
        Assert.Equal("disclosure-review", workflow.GetProperty("key").GetString());
        Assert.Equal(WorkflowVersionId, workflow.GetProperty("versionId").GetString());
        Assert.Empty(root.GetProperty("plugins").EnumerateArray());

        using (var definition = JsonDocument.Parse(ReadBytes(archive.GetEntry("definitions/Form/Disclosure.json")!)))
        {
            Assert.Equal("form", definition.RootElement.GetProperty("display").GetString());
            Assert.Equal("name", definition.RootElement.GetProperty("components")[0].GetProperty("key").GetString());
        }

        var hash = root.GetProperty("contentSha256").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", hash);
        var placeholder = Encoding.UTF8.GetBytes(
            manifestText.Replace($"\"contentSha256\":\"{hash}\"", "\"contentSha256\":\"\""));
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        incremental.AppendData(placeholder);
        foreach (var entry in archive.Entries
                     .Where(entry => entry.FullName.StartsWith("definitions/", StringComparison.Ordinal))
                     .OrderBy(entry => entry.FullName, StringComparer.Ordinal))
            incremental.AppendData(ReadBytes(entry));
        Assert.Equal(hash, Convert.ToHexString(incremental.GetHashAndReset()).ToLowerInvariant());
    }

    [Fact]
    public async Task Export_is_audited()
    {
        var appId = Guid.NewGuid();
        await SeedReleaseAsync(api.AdminConnectionString, appId, "pilot-export", "Pilot Export", 1, 2, ValidForm);

        using (var reviewer = await AuditActionFixture.CreateClientAsync(api.Factory, "reviewer"))
        using (var denied = await reviewer.PostAsync(
                   $"/api/admin/applications/{appId}/packages?releaseNo=1", content: null))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0L, await ExportAuditCountAsync(api, appId));

        using var admin = await AuditActionFixture.CreateClientAsync(api.Factory, "admin");
        string contentSha;
        using (var response = await admin.PostAsync(
                   $"/api/admin/applications/{appId}/packages?releaseNo=1", content: null))
        {
            var failure = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, failure);
            Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
            var disposition = response.Content.Headers.ContentDisposition!;
            Assert.Equal("attachment", disposition.DispositionType);
            Assert.Contains("pilot-export-1.zip", disposition.ToString());
            var zip = await response.Content.ReadAsByteArrayAsync();
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            using var manifest = JsonDocument.Parse(ReadBytes(archive.GetEntry("manifest.json")!));
            contentSha = manifest.RootElement.GetProperty("contentSha256").GetString()!;
        }

        var details = await api.ScalarAsync<string>(
            """
            SELECT details::text FROM audit.audit_records
            WHERE event_type = 'package.exported' AND details->>'application' = $1
            ORDER BY seq DESC LIMIT 1
            """, appId.ToString());
        using (var audit = JsonDocument.Parse(details!))
        {
            Assert.Equal(appId.ToString(), audit.RootElement.GetProperty("application").GetString());
            Assert.Equal("1", audit.RootElement.GetProperty("releaseNo").GetString());
            Assert.Equal(contentSha, audit.RootElement.GetProperty("contentSha256").GetString());
        }

        using (var missing = await admin.PostAsync(
                   $"/api/admin/applications/{appId}/packages?releaseNo=99", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var body = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            Assert.Equal("release_not_found", body.RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(1L, await ExportAuditCountAsync(api, appId));
    }

    [Fact]
    public async Task Broken_release_cannot_export()
    {
        var appId = Guid.NewGuid();
        await SeedReleaseAsync(api.AdminConnectionString, appId, "pilot-broken", "Pilot Broken", 1, 2,
            """{"display":"form","components":[{"type":"editgrid"}]}""");
        using var admin = await AuditActionFixture.CreateClientAsync(api.Factory, "admin");
        using var response = await admin.PostAsync(
            $"/api/admin/applications/{appId}/packages?releaseNo=1", content: null);

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, text);
        Assert.Null(response.Content.Headers.ContentDisposition);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("release_invalid", body.RootElement.GetProperty("error").GetString());
        Assert.NotEmpty(body.RootElement.GetProperty("errors").EnumerateArray().ToArray());
        Assert.Equal(0L, await ExportAuditCountAsync(api, appId));
    }

    [Fact]
    public async Task Active_release_with_stars_exports()
    {
        var appId = Guid.NewGuid();
        const string starsForm = """
            {"display":"form","entity":"Review","components":[
              {"type":"stars","key":"rating","label":"Rating"}
            ]}
            """;
        await SeedReleaseAsync(api.AdminConnectionString, appId, "stars-export", "Stars Export", 1, 1,
            starsForm);

        var zip = await new ApplicationPackage(api.ConnectionStringFor("applications")).ExportAsync(appId, 1);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var form = Encoding.UTF8.GetString(ReadBytes(archive.GetEntry("definitions/Form/Disclosure.json")!));
        Assert.Equal("stars", JsonNode.Parse(form)!["components"]![0]!["type"]!.GetValue<string>());
    }

    private static Task<long> ExportAuditCountAsync(AuditActionFixture fixture, Guid appId) =>
        fixture.ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'package.exported' AND details->>'application' = $1",
            appId.ToString());

    private static byte[] ReadBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static async Task SeedReleaseWithSecretAndRecordAsync(SharedTablesFixture _, Guid applicationId, int releaseNo) =>
        await SeedReleaseAsync(PostgresTestSettings.AdminConnectionString, applicationId, "pilot", "Pilot", releaseNo, 2,
            ValidForm);

    private static async Task SeedReleaseAsync(string adminConnectionString, Guid applicationId, string slug,
        string name, int releaseNo, int formVersion, string formContent)
    {
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            definitions = new[] { new { kind = "Form", key = "Disclosure", version = formVersion } },
            workflows = new[] { new { definitionId = "disclosure-review", version = 1, versionId = WorkflowVersionId } },
        });
        await using var conn = new NpgsqlConnection(adminConnectionString);
        await conn.OpenAsync();
        await ExecuteAsync(conn,
            """
            INSERT INTO applications.applications (id, slug, name, active_release)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (id) DO UPDATE
            SET slug = excluded.slug, name = excluded.name, active_release = excluded.active_release
            """, applicationId, slug, name, releaseNo);
        await ExecuteAsync(conn,
            "INSERT INTO applications.releases (application_id, release_no, manifest, published_by) VALUES ($1, $2, $3::jsonb, $4)",
            applicationId, releaseNo, manifest, Guid.NewGuid());
        await ExecuteAsync(conn,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'Disclosure', $2, 1, $3::jsonb, $4)
            """, applicationId, formVersion, formContent, Guid.NewGuid());
        await ExecuteAsync(conn,
            """
            INSERT INTO integrations.data_sources
                (application_id, key, name, kind, mode, is_production, secret_reference, allowed_hosts, settings, created_by)
            VALUES ($1, 'erp', 'ERP', 'postgres', 'read_only', false, 'super-secret-value',
                    ARRAY['db.internal:5432'], '{"password":"super-secret-value"}'::jsonb, $2)
            """, applicationId, Guid.NewGuid());
        await ExecuteAsync(conn,
            "INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer) VALUES ($1, $2, true, true)",
            applicationId, Member);
        await ExecuteAsync(conn,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'seeded-role')",
            applicationId);
        await ExecuteAsync(conn,
            "INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES ($1, 'seeded-role', 'group', 'seeded-grantee')",
            applicationId);
        await ExecuteAsync(conn,
            "INSERT INTO access.role_permissions (application_id, role_name, action, entity, field) VALUES ($1, 'seeded-role', 'read', 'Disclosure', '')",
            applicationId);
        await ExecuteAsync(conn,
            "INSERT INTO records.business_records (id, application_id, entity, data_model_version, data, revision) VALUES ($1, $2, 'Disclosure', 1, '{\"name\":\"Amira Hassan\"}'::jsonb, 1)",
            Guid.NewGuid(), applicationId);
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params object[] values)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        await cmd.ExecuteNonQueryAsync();
    }
}
