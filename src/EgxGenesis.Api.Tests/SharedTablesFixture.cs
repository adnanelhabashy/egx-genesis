using EgxGenesis.Api.Tests;
using Npgsql;

// Applies the versioned migrations (ADR-0005, issue #56, #221) to the real PostgreSQL from
// compose.yml. The migration runner is idempotent, so re-runs are safe.
public sealed class SharedTablesFixture : IAsyncLifetime
{
    public static readonly string[] Modules =
        ["applications", "access", "records", "workflows", "rules", "integrations", "endpoints", "audit"];

    public static string ConnectionStringFor(string module) => ModuleSchemaFixture.ConnectionStringFor(module);

    public Task InitializeAsync() => EgxGenesis.Worker.MigrationRunner.ApplyAsync(PostgresTestSettings.DeployConnectionString);

    public Task DisposeAsync() => Task.CompletedTask;

    // Tests share one database and xunit does not guarantee their order; each test
    // starts from empty tables and seeds exactly what it asserts on.
    public async Task ResetDataAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            DO $$
            DECLARE managed_schema text;
            BEGIN
              IF to_regclass('records.managed_tables') IS NOT NULL THEN
                FOR managed_schema IN SELECT DISTINCT schema_name FROM records.managed_tables LOOP
                  EXECUTE format('DROP SCHEMA IF EXISTS %I CASCADE', managed_schema);
                END LOOP;
              END IF;
            END $$;
            TRUNCATE records.form_submissions, records.submission_counters, records.managed_tables,
                records.migration_journal, records.migration_quarantine,
                records.storage_switch_journal, records.storage_switches,
                records.reporting_views, records.attachment_document_operations, records.mayan_document_types,
                records.attachments, records.business_records, records.data_model_versions,
                records.saved_signature_images, records.signature_intents, records.signature_operations,
                applications.outage_notices, workflows.deadline_extensions,
                workflows.human_task_timers, workflows.human_task_events, workflows.resume_outbox, workflows.human_tasks,
                workflows.workflow_starts, workflows.workflow_instances, workflows.instance_cancel_requests,
                workflows.instance_restarts, workflows.record_write_outcomes, access.application_memberships,
                access.group_memberships, access.role_grants, access.role_permissions, access.application_roles,
                access.delegations, access.service_grants, access.service_identities, access.partner_users, access.partners, access.personal_tokens, access.user_status_cache,
                applications.drafts, applications.releases, applications.enabled_plugins, applications.definitions, applications.definition_versions,
                applications.review_notes, applications.review_submissions,
                audit.notifications, audit.outbox_messages,
                email.approval_tickets, email.approval_tokens, email.approver_totp_credentials,
                email.email_designs, email.email_deliveries,
                integrations.incidents, integrations.incident_actions, integrations.data_sources,
                endpoints.executions, endpoints.idempotency CASCADE
            """, conn);
        await cmd.ExecuteNonQueryAsync();
        // The reserved platform-internal Service Identity (#89) is a migration seed, not test
        // data: restoring it keeps host-to-host tests independent of reset order.
        await using var seed = new NpgsqlCommand(
            """
            INSERT INTO access.service_identities (key, name, client_id, internal)
            VALUES ('platform-internal', 'Platform internal', 'platform-internal', true)
            ON CONFLICT (key) DO NOTHING
            """, conn);
        await seed.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<T>> AdminQueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read,
        params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    public async Task<int> AdminExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> AdminQuerySingleAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync();
        return result is null ? default! : (T)result;
    }
}
