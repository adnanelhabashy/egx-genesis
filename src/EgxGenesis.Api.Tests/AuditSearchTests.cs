using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Api.Tests;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

/// <summary>
/// Issue #240: the Admin searches the audit trail by Application, actor, event and time with
/// keyset paging, and verifies the hash chain. Reads go through the SELECT-only
/// egx_audit_reader role; the search itself is audited and a non-Admin is refused.
/// </summary>
[Collection("Postgres")]
public sealed class AuditSearchTests(AuditFixture _) : IClassFixture<AuditFixture>
{
    // The fixture is injected only so xUnit applies the migrations before the first test.

    private static IAudit Writer() => new ServiceCollection()
        .AddAuditModule(_ => AuditFixture.WriterConnectionString)
        .BuildServiceProvider()
        .GetRequiredService<IAudit>();

    private static IAuditSearch Reader() => new ServiceCollection()
        .AddAuditSearchModule(_ => AuditFixture.ReaderConnectionString)
        .BuildServiceProvider()
        .GetRequiredService<IAuditSearch>();

    [Fact]
    public async Task Audit_search_filters()
    {
        // Unique per run: the shared audit table keeps rows from other suites and earlier runs.
        var hr = $"audit-hr-{Guid.NewGuid():N}";
        var other = $"audit-other-{Guid.NewGuid():N}";
        var actor = $"actor-{Guid.NewGuid():N}";
        var audit = Writer();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        foreach (var (app, evt) in new[] { (hr, "login"), (hr, "record.updated"), (other, "login") })
            await audit.Record(new AuditEvent(evt, actor,
                new Dictionary<string, string?> { ["application"] = app }));
        var after = DateTimeOffset.UtcNow.AddSeconds(5);

        var search = Reader();
        var page = await search.SearchAsync(new AuditQuery(hr, null, null, null, null, 100, null));

        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal(hr, row.Details["application"].GetString()));
        Assert.Equal(new[] { "record.updated", "login" }, page.Items.Select(row => row.EventType));

        // actor and event are exact; from/to are inclusive on occurred_at, which is stored UTC.
        Assert.Equal(3, (await search.SearchAsync(
            new AuditQuery(null, actor, null, null, null, 100, null))).Items.Count);
        Assert.Equal(2, (await search.SearchAsync(
            new AuditQuery(null, actor, "login", null, null, 100, null))).Items.Count);
        Assert.Equal(3, (await search.SearchAsync(
            new AuditQuery(null, actor, null, before, after, 100, null))).Items.Count);
        Assert.Empty((await search.SearchAsync(
            new AuditQuery(null, actor, null, after, null, 100, null))).Items);
    }

    [Fact]
    public async Task Audit_search_indexes_exist()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT indexname FROM pg_indexes
            WHERE schemaname = 'audit' AND tablename = 'audit_records'
            """, conn);
        var indexes = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                indexes.Add(reader.GetString(0));

        Assert.Contains("audit_records_occurred_at_idx", indexes);
        Assert.Contains("audit_records_event_seq_idx", indexes);
        Assert.Contains("audit_records_actor_seq_idx", indexes);
        Assert.Contains("audit_records_app_seq_idx", indexes);
    }
}

/// <summary>
/// Issue #240, the HTTP half: the two Admin routes, their 400s, the audit of the search and the
/// refusals. A throwaway database, so a tampered chain never touches the shared one.
/// </summary>
[Collection("Postgres")]
public sealed class AuditSearchEndpointTests(AuditActionFixture db) : IClassFixture<AuditActionFixture>
{
    private string ReaderConnectionString => new NpgsqlConnectionStringBuilder(
        AuditFixture.ReaderConnectionString) { Database = db.DatabaseName }.ConnectionString;

    private WebApplicationFactory<Program> Host() => db.CreateFactory(new Dictionary<string, string?>
    {
        ["Audit:ReaderConnectionString"] = ReaderConnectionString,
    });

    [Fact]
    public async Task Page_cap_and_reader_read_only()
    {
        var actor = Guid.NewGuid().ToString();
        await WriteAsync(actor, count: 5);
        using var host = Host();
        using var admin = await AuditActionFixture.CreateClientAsync(host, "admin");

        using (var tooLarge = await admin.GetAsync("/api/admin/audit?take=101"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
            var body = await tooLarge.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("take_too_large", body.GetProperty("error").GetString());
            Assert.Equal(100, body.GetProperty("max").GetInt32());
        }
        using (var zero = await admin.GetAsync("/api/admin/audit?take=0"))
            Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        using (var badTime = await admin.GetAsync("/api/admin/audit?from=yesterday"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badTime.StatusCode);
            Assert.Equal("invalid_time", (await badTime.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("error").GetString());
        }

        // Keyset paging: the cursor is the last row of the page, and it is null on the last page.
        var first = await ReadPageAsync(admin, $"/api/admin/audit?actor={actor}&take=2");
        Assert.Equal(2, first.Items.Count);
        Assert.Equal(first.Items[1].Seq, first.NextBeforeSeq);
        var second = await ReadPageAsync(admin,
            $"/api/admin/audit?actor={actor}&take=2&before_seq={first.NextBeforeSeq}");
        Assert.Equal(2, second.Items.Count);
        Assert.True(second.Items[0].Seq < first.Items[1].Seq);
        var third = await ReadPageAsync(admin,
            $"/api/admin/audit?actor={actor}&take=2&before_seq={second.NextBeforeSeq}");
        Assert.Single(third.Items);
        Assert.Null(third.NextBeforeSeq);

        // total counts every matching row, not just the page, and is capped at 1000.
        var counted = await ReadPageAsync(admin, $"/api/admin/audit?actor={actor}&take=2&total=true");
        Assert.Equal(5, counted.Total);
        Assert.False(counted.TotalCapped);

        // The role that serves the search cannot write: reads never reach the writer.
        await using var conn = new NpgsqlConnection(ReaderConnectionString);
        await conn.OpenAsync();
        foreach (var sql in new[]
        {
            "INSERT INTO audit.audit_records (event_type, actor) VALUES ('x', 'y')",
            "UPDATE audit.audit_records SET actor = 'mallory'",
            "DELETE FROM audit.audit_records",
        })
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal("42501", denied.SqlState);
        }
    }

    [Fact]
    public async Task Verify_reports_break()
    {
        var actor = Guid.NewGuid().ToString();
        await WriteAsync(actor, count: 3);
        var edited = await db.ScalarAsync<long>(
            "SELECT max(seq) FROM audit.audit_records WHERE actor = $1", actor);
        await TamperAsync($"UPDATE audit.audit_records SET actor = 'mallory' WHERE seq = {edited}");

        using var host = Host();
        using var admin = await AuditActionFixture.CreateClientAsync(host, "admin");
        using var response = await admin.GetAsync("/api/admin/audit/verify");

        // A broken chain is a verification result, not a server error.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var breaks = (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("breaks").EnumerateArray().ToArray();
        Assert.Contains(breaks, chainBreak => chainBreak.GetProperty("seq").GetInt64() == edited
            && chainBreak.GetProperty("reason").GetString() == "hash-mismatch");
    }

    [Fact]
    public async Task Search_is_audited()
    {
        var application = Guid.NewGuid().ToString();
        await WriteAsync(Guid.NewGuid().ToString(), count: 2, application);
        var marker = await db.MaxAuditSeqAsync();

        using var host = Host();
        using var admin = await AuditActionFixture.CreateClientAsync(host, "admin");
        using var response = await admin.GetAsync(
            $"/api/admin/audit?application={application}&take=5&total=true");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        const string searched =
            "SELECT {0} FROM audit.audit_records WHERE seq > $1 AND event_type = 'audit.searched'";
        Assert.Equal(1L, await db.ScalarAsync<long>(string.Format(searched, "count(*)"), marker));
        Assert.Equal(AuditActionFixture.AdminUserId.ToString(),
            await db.ScalarAsync<string>(string.Format(searched, "actor"), marker));
        var details = JsonDocument.Parse(
            await db.ScalarAsync<string>(string.Format(searched, "details::text"), marker)).RootElement;

        // The filters and the row count only: never the records the search returned.
        Assert.Equal(
            new[] { "actor", "application", "before_seq", "event", "from", "result_count",
                "take", "to", "username" },
            details.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(application, details.GetProperty("application").GetString());
        Assert.Equal("5", details.GetProperty("take").GetString());
        Assert.Equal("2", details.GetProperty("result_count").GetString());
        foreach (var absent in new[] { "actor", "event", "from", "to", "before_seq" })
            Assert.Equal(JsonValueKind.Null, details.GetProperty(absent).ValueKind);
    }

    [Fact]
    public async Task Search_resolves_actor_name_and_leaves_unknown_actor_unnamed()
    {
        var known = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        await WriteAsync(known.ToString(), count: 1);
        await WriteAsync(unknown.ToString(), count: 1);
        var identities = db.Factory.Services.GetRequiredService<IServiceIdentities>();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var service = await identities.CreateAsync(
            $"svc-{suffix}", "Release Service", $"client-{suffix}", null);
        await WriteAsync(service.Id.ToString(), count: 1);

        using var host = Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDirectory>();
            services.AddSingleton<IDirectory>(new StubDirectory(known, "Sara Adel"));
        }));
        using var admin = await AuditActionFixture.CreateClientAsync(host, "admin");

        var named = await ReadPageAsync(admin, $"/api/admin/audit?actor={known}&take=5");
        Assert.Equal("Sara Adel", Assert.Single(named.Items).ActorName);
        var serviceRow = await ReadPageAsync(admin, $"/api/admin/audit?actor={service.Id}&take=5");
        Assert.Equal("Release Service", Assert.Single(serviceRow.Items).ActorName);
        var unnamed = await ReadPageAsync(admin, $"/api/admin/audit?actor={unknown}&take=5");
        Assert.Null(Assert.Single(unnamed.Items).ActorName);

        // Only the display name crosses the wire: no username, email or directory profile.
        using var raw = await admin.GetAsync($"/api/admin/audit?actor={known}&take=5");
        var row = (await raw.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")[0];
        Assert.Equal(
            new[] { "actor", "actorName", "applicationName", "details", "eventType", "occurredAt", "seq" },
            row.EnumerateObject().Select(property => property.Name).Order());
    }

    [Fact]
    public async Task Non_admin_audit_fails()
    {
        using var host = Host();
        using var reviewer = await AuditActionFixture.CreateClientAsync(host, "reviewer");
        foreach (var path in new[] { "/api/admin/audit", "/api/admin/audit/verify" })
        {
            using var refused = await reviewer.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // Anonymous: the cookie scheme answers 401, never a redirect to the login page.
        using var anonymous = new WebApplicationFactory<Program>();
        using var client = anonymous.CreateClient();
        foreach (var path in new[] { "/api/admin/audit", "/api/admin/audit/verify" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "dev.localhost";
            using var refused = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
    }

    private async Task WriteAsync(string actor, int count, string? application = null)
    {
        var audit = db.Factory.Services.GetRequiredService<IAudit>();
        for (var i = 0; i < count; i++)
            await audit.Record(new AuditEvent("record.updated", actor,
                new Dictionary<string, string?>
                {
                    ["application"] = application ?? Guid.NewGuid().ToString(),
                }));
    }

    // The compromised-DBA case the chain exists for: the superuser edits a row behind the
    // append-only trigger.
    private async Task TamperAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using (var replica = new NpgsqlCommand("SET session_replication_role = replica", conn))
            await replica.ExecuteNonQueryAsync();
        try
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            await using var origin = new NpgsqlCommand("SET session_replication_role = origin", conn);
            await origin.ExecuteNonQueryAsync();
        }
    }

    private static async Task<AuditPageResponse> ReadPageAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuditPageResponse>())!;
    }

    private sealed record AuditPageResponse(
        List<AuditRowResponse> Items, long? NextBeforeSeq, int? Total, bool TotalCapped);

    private sealed record AuditRowResponse(
        long Seq, string OccurredAt, string EventType, string Actor, string? ActorName,
        Dictionary<string, string?> Details);

    private sealed class StubDirectory(Guid knownId, string displayName) : IDirectory
    {
        public Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);
        public Task<string?> FindManagerDistinguishedNameAsync(Guid userId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DirectoryUser?> FindUserByIdAsync(Guid userId,
            CancellationToken cancellationToken = default) => Task.FromResult<DirectoryUser?>(
                userId == knownId ? new DirectoryUser(userId, "sara.adel", displayName) : null);
        public Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
