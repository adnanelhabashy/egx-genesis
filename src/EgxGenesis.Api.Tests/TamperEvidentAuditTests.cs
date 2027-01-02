using System.Net;
using System.Text.Json;
using EgxGenesis.Api.Tests;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Applies the tamper-evident audit schema (ADR-0023, issue #58) to the real PostgreSQL
// from compose.yml. Idempotent, so re-runs are safe.
public sealed class AuditFixture : IAsyncLifetime
{
    public static string WriterConnectionString => ModuleSchemaFixture.ConnectionStringFor("audit");

    public static string ReaderConnectionString =>
        "Host=127.0.0.1;Port=5432;Username=egx_audit_reader;Password=egx-audit-reader-dev-only;Database=egx_genesis"
        + PostgresTestSettings.ShortIdle;

    public Task InitializeAsync() =>
        EgxGenesis.Worker.MigrationRunner.ApplyAsync(PostgresTestSettings.DeployConnectionString);

    public Task DisposeAsync() => Task.CompletedTask;
}

/// <summary>
/// Issue #58 / AC-17: the audit trail is insert-only for the runtime role, hash-chained,
/// verified by a job that detects edits and deletions, and forwarded to an external store.
/// Tampering is done as the admin superuser — the compromised-DBA case the chain exists for.
/// </summary>
[Collection("Postgres")]
public sealed class TamperEvidentAuditTests(AuditFixture db) : IClassFixture<AuditFixture>
{
    private static IAudit Audit() => new ServiceCollection()
        .AddAuditModule(_ => AuditFixture.WriterConnectionString)
        .BuildServiceProvider()
        .GetRequiredService<IAudit>();

    [Fact]
    public async Task Runtime_role_inserts_but_cannot_read_update_or_delete()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
        Assert.Equal(1L, await AdminScalarAsync<long>("SELECT count(*) FROM audit.audit_records"));

        await using var conn = new NpgsqlConnection(AuditFixture.WriterConnectionString);
        await conn.OpenAsync();
        foreach (var sql in new[]
        {
            "SELECT count(*) FROM audit.audit_records",
            "UPDATE audit.audit_records SET actor = 'mallory'",
            "DELETE FROM audit.audit_records",
        })
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.True(denied.SqlState == "42501", $"{sql}: expected 42501, got {denied.SqlState}");
        }
    }

    [Fact]
    public async Task Audit_writer_cannot_drop_the_audit_table()
    {
        await using var conn = new NpgsqlConnection(AuditFixture.WriterConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("DROP TABLE audit.audit_records", conn, transaction);

        var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());

        Assert.Equal("42501", denied.SqlState);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Deploy_identity_cannot_edit_audit_rows_undetected()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
        await using var conn = new NpgsqlConnection(PostgresTestSettings.DeployConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using (var role = new NpgsqlCommand("SET ROLE egx_migrator", conn, transaction))
            await role.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE audit.audit_records SET actor = 'mallory'", conn, transaction);

        var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());

        Assert.Equal("42501", denied.SqlState);
        await transaction.RollbackAsync();
        Assert.Empty(await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString));
    }

    [Fact]
    public async Task Audit_table_is_migrator_owned_with_exactly_insert_and_select_grants()
    {
        // The audit schema is privilege-isolated, not application-scoped, so the
        // SharedTableIsolationTests catalog guard excludes it; this is its guard.
        Assert.Equal("egx_migrator", await AdminScalarAsync<string>(
            """
            SELECT pg_get_userbyid(c.relowner) FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'audit' AND c.relname = 'audit_records'
            """));

        var grants = await AdminQueryAsync(
            """
            SELECT grantee, privilege_type FROM information_schema.role_table_grants
            WHERE table_schema = 'audit' AND table_name = 'audit_records'
              AND grantee IN ('egx_audit', 'egx_audit_reader')
            """,
            reader => $"{reader.GetString(0)}:{reader.GetString(1)}");
        Assert.Equal(
            new[] { "egx_audit:INSERT", "egx_audit_reader:SELECT" }.Order(),
            grants.Order());
    }

    [Fact]
    public async Task Verification_passes_on_an_untampered_chain()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("publish", "user-2", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("logout", "user-1", Details(("application", "hr"))));

        Assert.Empty(await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString));
    }

    // Issue #181: Publish, Rollback, Membership grant and Data Model publish now append their
    // audit rows inside the action's own transaction; the hash chain must still verify.
    [Fact]
    public async Task Chain_verifies_after_actions()
    {
        await ResetAsync();
        await using var host = AuditActionFixture.CreateFactory("egx_genesis");
        var applications = host.Services.GetRequiredService<IApplications>();
        var slug = "c" + Guid.NewGuid().ToString("N")[..12];
        var app = (await applications.CreateAsync(slug, "Chain Check"))!;
        using var admin = await AuditActionFixture.CreateClientAsync(host, "admin");
        using var granted = await AuditActionFixture.SendActionAsync(
            admin, "membership", slug, AuditActionFixture.ReviewerUserId);
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        using var reviewer = await AuditActionFixture.CreateClientAsync(host, "reviewer");

        for (var i = 1; i <= 2; i++)
        {
            await applications.SaveDraftAsync(app.Id, AuditActionFixture.AdminUserId, DefinitionKind.Form, "main",
                AuditActionFixture.FormSchema($"v{i}"), i - 1);
            using var published = await AuditActionFixture.SendActionAsync(reviewer, "publish", slug, Guid.Empty);
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        }
        using (var rolledBack = await AuditActionFixture.SendActionAsync(reviewer, "rollback", slug, Guid.Empty))
            Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        await applications.SaveDraftAsync(app.Id, AuditActionFixture.AdminUserId, DefinitionKind.DataModel,
            "Disclosure", """{"fields":[{"name":"amount","type":"number"}]}""", 0);
        using (var modelPublished = await AuditActionFixture.SendActionAsync(reviewer, "data-model", slug, Guid.Empty))
            Assert.Equal(HttpStatusCode.OK, modelPublished.StatusCode);

        Assert.Equal(5L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE details->>'application' = $1
              AND event_type IN ('release.published', 'release.rolled_back', 'membership.granted')
            """, app.Id.ToString()));
        Assert.Empty(await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString));
    }

    [Fact]
    public async Task Concurrent_logins_keep_the_chain_intact()
    {
        await ResetAsync();
        var audit = Audit();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            audit.Record(new AuditEvent("login", $"user-{i}", Details(("application", "hr"))))));

        Assert.Empty(await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString));
    }

    [Fact]
    public async Task Hash_input_is_unambiguous_across_field_boundaries()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user|1", Details(("application", "hr"))));

        // Moving text across the event_type/actor boundary must break the hash.
        await AdminExecuteAsync("ALTER TABLE audit.audit_records DISABLE TRIGGER USER");
        try
        {
            await AdminExecuteAsync("UPDATE audit.audit_records SET event_type = 'login|user', actor = '1'");
        }
        finally
        {
            await AdminExecuteAsync("ALTER TABLE audit.audit_records ENABLE TRIGGER USER");
        }
        Assert.NotEmpty(await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString));
    }

    [Fact]
    public async Task Verification_detects_an_edited_row()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("publish", "user-2", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("logout", "user-1", Details(("application", "hr"))));
        var edited = await AdminScalarAsync<long>(
            "SELECT seq FROM audit.audit_records WHERE event_type = 'publish'");

        // The compromised DBA rewrites history; the INSERT trigger never fires on UPDATE.
        await AdminTamperAsync($"UPDATE audit.audit_records SET actor = 'mallory' WHERE seq = {edited}");

        var breaks = await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString);
        Assert.Contains(breaks, b => b.Seq == edited && b.Reason == "hash-mismatch");
    }

    [Fact]
    public async Task Verification_detects_a_deleted_row()
    {
        await ResetAsync();
        await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("publish", "user-2", Details(("application", "hr"))));
        await Audit().Record(new AuditEvent("logout", "user-1", Details(("application", "hr"))));
        var deleted = await AdminScalarAsync<long>(
            "SELECT seq FROM audit.audit_records WHERE event_type = 'publish'");
        var next = await AdminScalarAsync<long>(
            "SELECT seq FROM audit.audit_records WHERE event_type = 'logout'");

        await AdminTamperAsync($"DELETE FROM audit.audit_records WHERE seq = {deleted}");

        var breaks = await AuditChainVerifier.VerifyAsync(AuditFixture.ReaderConnectionString);
        Assert.Contains(breaks, b => b.Seq == next && b.Reason == "chain-link");
    }

    [Fact]
    public async Task Forwarder_copies_new_records_to_the_external_store_without_duplicates()
    {
        await ResetAsync();
        var forwardPath = Path.Combine(Path.GetTempPath(), $"egx-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
            await Audit().Record(new AuditEvent("logout", "user-1", Details(("application", "hr"))));

            Assert.Equal(2, await AuditForwarder.ForwardAsync(AuditFixture.ReaderConnectionString, forwardPath));
            // A continuous job re-runs: nothing new, nothing forwarded twice.
            Assert.Equal(0, await AuditForwarder.ForwardAsync(AuditFixture.ReaderConnectionString, forwardPath));

            await Audit().Record(new AuditEvent("login", "user-2", Details(("application", "procurement"))));
            Assert.Equal(1, await AuditForwarder.ForwardAsync(AuditFixture.ReaderConnectionString, forwardPath));

            var lines = await File.ReadAllLinesAsync(forwardPath);
            Assert.Equal(3, lines.Length);
            var forwarded = lines.Select(line => JsonDocument.Parse(line).RootElement).ToList();
            var stored = await AdminQueryAsync(
                "SELECT seq, encode(hash, 'hex') FROM audit.audit_records ORDER BY seq",
                reader => (Seq: reader.GetInt64(0), Hash: reader.GetString(1)));
            Assert.Equal(stored.Select(r => r.Hash), forwarded.Select(f => f.GetProperty("Hash").GetString()));
        }
        finally
        {
            File.Delete(forwardPath);
        }
    }

    [Fact]
    public async Task External_copy_survives_a_database_tail_deletion()
    {
        // The chain alone cannot reveal a deleted TAIL (no broken link remains); the
        // forwarded copy is what preserves that history (ADR-0023).
        await ResetAsync();
        var forwardPath = Path.Combine(Path.GetTempPath(), $"egx-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            await Audit().Record(new AuditEvent("login", "user-1", Details(("application", "hr"))));
            await Audit().Record(new AuditEvent("logout", "user-1", Details(("application", "hr"))));
            await AuditForwarder.ForwardAsync(AuditFixture.ReaderConnectionString, forwardPath);
            var externalHead = await AdminScalarAsync<string>(
                "SELECT encode(hash, 'hex') FROM audit.audit_records ORDER BY seq DESC LIMIT 1");

            await AdminTamperAsync(
                "DELETE FROM audit.audit_records WHERE seq = (SELECT max(seq) FROM audit.audit_records)");

            Assert.Equal(0, await AuditForwarder.ForwardAsync(AuditFixture.ReaderConnectionString, forwardPath));
            var lines = await File.ReadAllLinesAsync(forwardPath);
            Assert.Equal(2, lines.Length);
            Assert.Contains(lines, line => line.Contains("\"EventType\":\"logout\""));
            var truncation = Assert.Single(await AdminQueryAsync(
                $"SELECT broken_seq, reason FROM audit.verify_chain(decode('{externalHead}', 'hex'))",
                reader => (Seq: reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0), Reason: reader.GetString(1))));
            Assert.Null(truncation.Seq);
            Assert.Equal("external-head", truncation.Reason);
        }
        finally
        {
            File.Delete(forwardPath);
        }
    }

    private static IReadOnlyDictionary<string, string?> Details(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);

    private static async Task ResetAsync() =>
        await AdminTamperAsync("TRUNCATE audit.audit_records");

    private static async Task AdminTamperAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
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

    private static async Task AdminExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<List<T>> AdminQueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }
}
