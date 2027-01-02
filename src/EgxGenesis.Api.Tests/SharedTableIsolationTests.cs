using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Npgsql;

// The permanent isolation negative suite (ADR-0005, issue #56): every shared table is
// proven unreachable across Applications, even with a forgotten filter, and the catalog
// guard fails if a shared table is ever added without RLS or without an entry here.
[Collection("Postgres")]
public sealed class SharedTableIsolationTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string BusinessRecordSeed =
        "INSERT INTO records.business_records (id, application_id, data) VALUES (gen_random_uuid(), $1, '{}'::jsonb)";

    private const string ReleaseSeed =
        "INSERT INTO applications.releases (application_id, release_no, manifest, published_by) VALUES ($1, 1, '{}'::jsonb, gen_random_uuid())";

    private const string DefinitionSeed =
        "INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by) VALUES ($1, 'Form', 'disclosure.submit', '{}'::jsonb, gen_random_uuid())";

    private const string DefinitionVersionSeed =
        "INSERT INTO applications.definition_versions (application_id, kind, key, version, draft_revision, content, published_by) VALUES ($1, 'Form', 'disclosure.submit', 1, 0, '{}'::jsonb, gen_random_uuid())";

    private const string DataModelVersionSeed =
        "INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by) VALUES ($1, 'Disclosure', 1, '{}'::jsonb, gen_random_uuid())";

    // Every shared table: name, owning module role, a one-row seed for $1 = application_id.
    // The catalog guard below fails when a shared table is missing from this registry.
    public static IEnumerable<object[]> Tables =>
    [
        ["records.business_records", "records", BusinessRecordSeed],
        ["records.data_model_versions", "records", DataModelVersionSeed],
        ["records.managed_tables", "records",
            "INSERT INTO records.managed_tables (application_id, entity, schema_name, table_name) VALUES ($1, 'Disclosure', 'app_alpha', 'Disclosure')"],
        ["records.attachments", "records",
            "INSERT INTO records.attachments (id, application_id, field, file_name, stored_content_type, size_bytes, sha256, storage_key, uploaded_by) VALUES (gen_random_uuid(), $1, 'disclosure', 'a.pdf', 'application/pdf', 1, repeat('a', 64), gen_random_uuid()::text, gen_random_uuid())"],
        ["records.attachment_document_operations", "records",
            """
            WITH attachment AS (
                INSERT INTO records.attachments (id, application_id, field, file_name, stored_content_type, size_bytes, sha256, storage_key, uploaded_by)
                VALUES (gen_random_uuid(), $1, 'disclosure', 'a.pdf', 'application/pdf', 1, repeat('a', 64), gen_random_uuid()::text, gen_random_uuid())
                RETURNING id)
            INSERT INTO records.attachment_document_operations (attachment_id, application_id, correlation_id)
            SELECT id, $1, gen_random_uuid() FROM attachment
            """],
        ["records.mayan_document_types", "records",
            "INSERT INTO records.mayan_document_types (application_id, document_type_id) VALUES ($1, abs(('x' || substr(md5($1::text), 1, 7))::bit(24)::int)::bigint)"],
        ["records.form_submissions", "records",
            """
            INSERT INTO records.form_submissions
                (id, application_id, submission_no, record_id, human_task_id, form_key, form_version,
                 data, content_sha256, submitted_by, receipt_ref)
            VALUES (gen_random_uuid(), $1, 1, gen_random_uuid(), md5($1::text)::uuid, 'review', 1,
                    '{}'::jsonb, repeat('a', 64), gen_random_uuid()::text,
                    'EGX-' || substr(replace($1::text, '-', ''), 1, 8) || '-2026-000001')
            """],
        ["records.submission_counters", "records",
            "INSERT INTO records.submission_counters (application_id, last_no) VALUES ($1, 0)"],
        ["records.reporting_views", "records",
            "INSERT INTO records.reporting_views (application_id, release_no, definition_key, entity, role_name, view_name, columns) VALUES ($1, 1, 'clerk-report', 'Disclosure', 'clerk', 'v_11111111111111111111111111111111_1_ab12cd34ef56', ARRAY['amount'])"],
        ["records.migration_journal", "records",
            "INSERT INTO records.migration_journal (application_id, entity, version, step, state) VALUES ($1, 'Disclosure', 1, 0, 'done')"],
        ["records.migration_quarantine", "records",
            "INSERT INTO records.migration_quarantine (application_id, entity, field, record_id, raw_value, reason) VALUES ($1, 'Disclosure', 'amount', gen_random_uuid(), '1'::jsonb, 'test')"],
        ["records.storage_switches", "records",
            "INSERT INTO records.storage_switches (application_id, entity, state, requested_by) VALUES ($1, 'Disclosure', 'Requested', gen_random_uuid())"],
        ["records.storage_switch_journal", "records",
            """
            WITH sw AS (INSERT INTO records.storage_switches (application_id, entity, state, requested_by) VALUES ($1, 'Disclosure', 'Requested', gen_random_uuid()) RETURNING application_id)
            INSERT INTO records.storage_switch_journal (application_id, entity, step, state) SELECT application_id, 'Disclosure', 'request', 'Requested' FROM sw
            """],
        // T8: Saved Signature Images, signing intents and durable operation claims are Application data.
        ["records.saved_signature_images", "records",
            "INSERT INTO records.saved_signature_images (id, application_id, owner_id, content_type, width, height, size_bytes, sha256, nonce, ciphertext) VALUES (gen_random_uuid(), $1, gen_random_uuid(), 'image/png', 1, 1, 1, repeat('a', 64), decode('00', 'hex'), decode('00', 'hex'))"],
        ["records.signature_intents", "records",
            "INSERT INTO records.signature_intents (application_id, human_task_id, actor_id, assignment_revision, record_id, field, attachment_id, original_sha256, document_id, document_file_id, document_version_id) VALUES ($1, gen_random_uuid(), gen_random_uuid(), 0, gen_random_uuid(), 'document', gen_random_uuid(), repeat('a', 64), 1, 2, 3)"],
        ["records.signature_operations", "records",
            "INSERT INTO records.signature_operations (application_id, human_task_id, action, actor_id, method, attachment_id, field, placement, original_sha256) VALUES ($1, gen_random_uuid(), 'Accept', gen_random_uuid(), 'draw', gen_random_uuid(), 'document', '{}'::jsonb, repeat('a', 64))"],
        ["workflows.human_tasks", "workflows",
            "INSERT INTO workflows.human_tasks (id, application_id, assignee_id) VALUES (gen_random_uuid(), $1, NULL)"],
        ["workflows.human_task_events", "workflows",
            """
            WITH task AS (INSERT INTO workflows.human_tasks (id, application_id) VALUES (gen_random_uuid(), $1) RETURNING id)
            INSERT INTO workflows.human_task_events (application_id, human_task_id, event)
            SELECT $1, id, 'created' FROM task
            """],
        ["workflows.resume_outbox", "workflows",
            """
            WITH task AS (INSERT INTO workflows.human_tasks (id, application_id) VALUES (gen_random_uuid(), $1) RETURNING id)
            INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome) SELECT $1, id, 'Accept' FROM task
            """],
        ["workflows.workflow_starts", "workflows",
            "INSERT INTO workflows.workflow_starts (application_id, requester_id, start_id, entry_point, release_no) VALUES ($1, gen_random_uuid(), gen_random_uuid(), 'disclosure', 1)"],
        ["workflows.workflow_instances", "workflows",
            "INSERT INTO workflows.workflow_instances (application_id, instance_id, definition_key, release_no, started_by, state, record_id) VALUES ($1, 'aa1446ddc16d0776', 'disclosure', 1, 'test', 'Executing', gen_random_uuid())"],
        ["workflows.instance_cancel_requests", "workflows",
            "INSERT INTO workflows.instance_cancel_requests (application_id, instance_id, requested_by, reason) VALUES ($1, 'aa1446ddc16d0776', gen_random_uuid(), 'test')"],
        ["workflows.instance_restarts", "workflows",
            "INSERT INTO workflows.instance_restarts (application_id, idempotency_key, source_instance_id, start_id, requested_by, reason) VALUES ($1, 'key-1', 'aa1446ddc16d0776', gen_random_uuid(), gen_random_uuid(), 'test')"],
        ["workflows.record_write_outcomes", "workflows",
            "INSERT INTO workflows.record_write_outcomes (application_id, instance_id, activity_id, record_id, revision) VALUES ($1, 'aa1446ddc16d0776', 'activity-1', gen_random_uuid(), 1)"],
        ["access.application_memberships", "access",
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, gen_random_uuid())"],
        ["access.group_memberships", "access",
            "INSERT INTO access.group_memberships (application_id, group_name) VALUES ($1, 'egx-examiners')"],
        ["access.application_roles", "access",
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'examiner')"],
        ["access.role_grants", "access",
            """
            WITH r AS (INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'examiner'))
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'examiner', 'user', gen_random_uuid()::text)
            """],
        ["access.role_permissions", "access",
            """
            WITH r AS (INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'examiner'))
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'examiner', 'read', 'Disclosure', 'examinerNotes')
            """],
        ["access.delegations", "access",
            """
            INSERT INTO access.delegations
                (id, application_id, delegator_id, delegate_id, role_name, from_date, to_date)
            VALUES (gen_random_uuid(), $1, gen_random_uuid(), gen_random_uuid(), 'examiner',
                    '2026-01-05', '2026-01-09')
            """],
        ["access.service_grants", "access",
            """
            WITH s AS (
                INSERT INTO access.service_identities (key, name, client_id)
                VALUES ('isolation-seed', 'Isolation seed', 'isolation-seed')
                ON CONFLICT (key) DO UPDATE SET name = EXCLUDED.name
                RETURNING id)
            INSERT INTO access.service_grants (service_id, application_id, endpoint_key)
            SELECT id, $1, 'get-order' FROM s
            """],
        ["applications.drafts", "applications",
            "INSERT INTO applications.drafts (application_id, content, updated_by) VALUES ($1, 'draft', gen_random_uuid())"],
        ["applications.releases", "applications", ReleaseSeed],
        ["applications.enabled_plugins", "applications",
            "INSERT INTO applications.enabled_plugins (application_id, plugin_id, plugin_version, enabled_by) VALUES ($1, 'egx.audit-note', '1.0.0', gen_random_uuid())"],
        ["applications.definitions", "applications", DefinitionSeed],
        ["applications.definition_versions", "applications", DefinitionVersionSeed],
        ["applications.review_notes", "applications",
            "INSERT INTO applications.review_notes (application_id, kind, key, note, returned_by) VALUES ($1, 'Form', 'main', 'note', gen_random_uuid())"],
        ["applications.review_submissions", "applications",
            "INSERT INTO applications.review_submissions (application_id, submitted_by) VALUES ($1, gen_random_uuid())"],
        // #83: timers carry their Application and are read only in its scope or by the worker.
        ["workflows.human_task_timers", "workflows",
            """
            WITH task AS (INSERT INTO workflows.human_tasks (id, application_id) VALUES (gen_random_uuid(), $1) RETURNING id)
            INSERT INTO workflows.human_task_timers (id, application_id, human_task_id, kind, fire_at)
            SELECT gen_random_uuid(), $1, id, 'reminder', now() FROM task
            """],
        ["integrations.data_sources", "integrations",
            "INSERT INTO integrations.data_sources (application_id, key, name, kind, mode, is_production, secret_reference, allowed_hosts, settings, created_by) VALUES ($1, 'erp', 'ERP', 'postgres', 'read_only', false, 'bao://secret/data/applications/' || $1::text || '/erp', '{}', '{}'::jsonb, gen_random_uuid())"],
        // #95: Incidents are Application-scoped; actions are append-only (SELECT, INSERT only).
        ["integrations.incidents", "integrations",
            "INSERT INTO integrations.incidents (application_id, kind, source_key) VALUES ($1, 'data_operation', 'data_operation:' || $1::text || ':activity-1:orders.create')"],
        ["integrations.incident_actions", "integrations",
            """
            WITH incident AS (
                INSERT INTO integrations.incidents (id, application_id, kind, source_key)
                VALUES (gen_random_uuid(), $1, 'data_operation', 'data_operation:' || $1::text || ':activity-2:orders.cancel')
                RETURNING id)
            INSERT INTO integrations.incident_actions (application_id, incident_id, action, reason, actor_id)
            SELECT $1, id, 'retry', 'test', gen_random_uuid() FROM incident
            """],
        ["endpoints.idempotency", "endpoints",
            "INSERT INTO endpoints.idempotency (application_id, caller_kind, caller_id, endpoint_key, idempotency_key, payload_hash) VALUES ($1, 'user', gen_random_uuid()::text, 'disclosures/approve', 'key-1', decode('00', 'hex'))"],
        ["endpoints.executions", "endpoints",
            "INSERT INTO endpoints.executions (id, application_id, endpoint_key, caller_kind, caller_id, state, status_url) VALUES (gen_random_uuid(), $1, 'leave-request', 'user', gen_random_uuid()::text, 'Accepted', '/api/runtime/executions/' || gen_random_uuid()::text)"],
        ["workflows.deadline_extensions", "workflows",
            """
            INSERT INTO workflows.deadline_extensions
                (notice_id, application_id, human_task_id, old_due_at, new_due_at)
            VALUES (gen_random_uuid(), $1, gen_random_uuid(), now(), now() + interval '1 hour')
            """],
    ];

    // applications.releases, applications.definition_versions, records.data_model_versions and
    // workflows.human_task_events are immutable by grant (SELECT, INSERT only — ADR-0006,
    // ADR-0009, #67, #209), so the write theories would hit a 42501 grant error instead of
    // "0 rows changed". access.delegations has no DELETE grant either: revocation is an
    // UPDATE (revoked_at, #84). The Entry Point start ledger is SELECT, INSERT, UPDATE (#178):
    // a start is never deleted. A Record Activity's write outcome is append-only (SELECT,
    // INSERT — #249): the stored outcome is the one truth a replay returns. records.reporting_views
    // has no UPDATE grant (SELECT, INSERT, DELETE — #117). records.storage_switches has no
    // DELETE grant (a switch is one-way and never deleted — #100). They run over the
    // mutable tables; the *_AreImmutable tests (and DefinitionsTests.Versions_are_insert_only)
    // prove the grant denial explicitly.
    public static IEnumerable<object[]> MutableTables =>
        Tables.Where(t => (string)t[0] is not
            ("applications.releases" or "applications.definition_versions"
                or "records.data_model_versions" or "records.form_submissions" or "records.reporting_views"
                or "records.storage_switches"
                or "records.migration_journal" or "records.migration_quarantine" or "records.storage_switch_journal"
                or "records.submission_counters" or "workflows.human_task_events"
                or "access.delegations" or "workflows.workflow_starts"
                or "workflows.workflow_instances" or "workflows.instance_cancel_requests"
                or "workflows.instance_restarts" or "workflows.record_write_outcomes"
                or "integrations.incidents" or "integrations.incident_actions"
                or "workflows.deadline_extensions"));

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task ForgottenFilter_CrossApplicationRead_ReturnsNothing(string table, string role, string seed)
    {
        await db.ResetDataAsync();
        await SeedAsync(role, seed, AppA);
        await SeedAsync(role, seed, AppB);

        var visible = await ScopedAsync<long>(role, AppA, $"SELECT count(*) FROM {table}");
        Assert.Equal(1L, visible);
    }

    // The Entry Point start ledger (#178) is SELECT, INSERT, UPDATE: a start is never deleted,
    // so its cross-Application isolation is proven here without the delete half.
    [Theory]
    [InlineData("workflows.workflow_starts",
        "INSERT INTO workflows.workflow_starts (application_id, requester_id, start_id, entry_point, release_no) VALUES ($1, gen_random_uuid(), gen_random_uuid(), 'disclosure', 1)")]
    [InlineData("workflows.workflow_instances",
        "INSERT INTO workflows.workflow_instances (application_id, instance_id, definition_key, release_no, started_by, state, record_id) VALUES ($1, 'aa1446ddc16d0776', 'disclosure', 1, 'test', 'Executing', gen_random_uuid())")]
    [InlineData("workflows.instance_cancel_requests",
        "INSERT INTO workflows.instance_cancel_requests (application_id, instance_id, requested_by, reason) VALUES ($1, 'aa1446ddc16d0776', gen_random_uuid(), 'test')")]
    [InlineData("workflows.instance_restarts",
        "INSERT INTO workflows.instance_restarts (application_id, idempotency_key, source_instance_id, start_id, requested_by, reason) VALUES ($1, 'key-1', 'aa1446ddc16d0776', gen_random_uuid(), gen_random_uuid(), 'test')")]
    public async Task Start_ledger_is_cross_application_isolated_and_never_deleted(string table, string seed)
    {
        await db.ResetDataAsync();
        await SeedAsync("workflows", seed, AppB);

        var updated = await ScopedExecuteAsync("workflows", AppA, $"UPDATE {table} SET application_id = application_id");
        Assert.Equal(0, updated);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ScopedExecuteAsync("workflows", AppA, $"DELETE FROM {table}"));
        Assert.Equal("42501", delete.SqlState);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>($"SELECT count(*) FROM {table}"));
    }

    [Theory]
    [MemberData(nameof(MutableTables))]
    public async Task ForgottenFilter_CrossApplicationWrite_ChangesNothing(string table, string role, string seed)
    {
        await db.ResetDataAsync();
        await SeedAsync(role, seed, AppB);

        var updated = await ScopedExecuteAsync(role, AppA, $"UPDATE {table} SET application_id = application_id");
        var deleted = await ScopedExecuteAsync(role, AppA, $"DELETE FROM {table}");

        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);
        var untouched = await ScopedAsync<long>(role, AppB, $"SELECT count(*) FROM {table}");
        Assert.Equal(1L, untouched);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task CrossApplicationInsert_IsRejected(string table, string role, string seed)
    {
        await db.ResetDataAsync();
        // A write carrying another Application's application_id violates WITH CHECK.
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor(role), AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, seed, AppB)));
        // 42501 = row-level security policy violation
        Assert.True(ex.SqlState == "42501", $"{table}: expected 42501, got {ex.SqlState}");
    }

    [Theory]
    [MemberData(nameof(MutableTables))]
    public async Task MissingApplicationSetting_DeniesEverything(string table, string role, string seed)
    {
        await db.ResetDataAsync();
        await SeedAsync(role, seed, AppA);

        var connStr = SharedTablesFixture.ConnectionStringFor(role);
        var visible = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal,
            conn => ScalarAsync<long>(conn, $"SELECT count(*) FROM {table}"));
        var updated = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, $"UPDATE {table} SET application_id = application_id"));
        var deleted = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, $"DELETE FROM {table}"));

        Assert.Equal(0L, visible);
        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);
        await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal, conn => ExecuteAsync(conn, seed, AppA)));
    }

    [Fact]
    public async Task Releases_AreImmutable_EvenToTheirOwningModule()
    {
        // ADR-0006, issue #61: a published Release is never changed. egx_applications holds
        // SELECT and INSERT only, so even a module bug cannot rewrite or remove a Release.
        await db.ResetDataAsync();
        await SeedAsync("applications", ReleaseSeed, AppA);

        var connStr = SharedTablesFixture.ConnectionStringFor("applications");
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "UPDATE applications.releases SET manifest = '{\"tampered\": true}'::jsonb")));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "DELETE FROM applications.releases")));
        Assert.Equal("42501", delete.SqlState);

        // Without an Application scope even the read is denied (RLS fails closed).
        var visible = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal,
            conn => ScalarAsync<long>(conn, "SELECT count(*) FROM applications.releases"));
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task DataModelVersions_AreImmutable_EvenToTheirOwningModule()
    {
        // ADR-0009, issue #63: a published Data Model Version is never changed — Records
        // pinned to it must keep validating the same way. egx_records holds SELECT and
        // INSERT only, so even a module bug cannot rewrite or remove a Version.
        await db.ResetDataAsync();
        await SeedAsync("records", DataModelVersionSeed, AppA);

        var connStr = SharedTablesFixture.ConnectionStringFor("records");
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "UPDATE records.data_model_versions SET definition = '{\"tampered\": true}'::jsonb")));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "DELETE FROM records.data_model_versions")));
        Assert.Equal("42501", delete.SqlState);

        // Without an Application scope even the read is denied (RLS fails closed).
        var visible = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal,
            conn => ScalarAsync<long>(conn, "SELECT count(*) FROM records.data_model_versions"));
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task RecordWriteOutcomes_AreImmutable_EvenToTheirOwningModule()
    {
        // #249: a replayed Activity reads the stored outcome; it never rewrites it.
        await db.ResetDataAsync();
        await SeedAsync("workflows",
            "INSERT INTO workflows.record_write_outcomes (application_id, instance_id, activity_id, record_id, revision) VALUES ($1, 'aa1446ddc16d0776', 'activity-1', gen_random_uuid(), 1)",
            AppA);

        var connStr = SharedTablesFixture.ConnectionStringFor("workflows");
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "UPDATE workflows.record_write_outcomes SET revision = 2")));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, AppA, null, PartnerScope.Internal,
                conn => ExecuteAsync(conn, "DELETE FROM workflows.record_write_outcomes")));
        Assert.Equal("42501", delete.SqlState);
    }

    [Fact]
    public async Task EverySharedTable_IsMigratorOwned_ForcedRls_AndCoveredByThisSuite()
    {
        // The audit schema is excluded: audit records are platform-level (not
        // application-scoped), isolated by insert-only/SELECT-only grants instead of
        // RLS (ADR-0023). TamperEvidentAuditTests guards that table's ownership and grants.
        // applications.applications (the registry) is excluded for the same reason: it is
        // consulted before any Application scope exists (ADR-0020, issue #59) and is
        // grant-isolated; ApplicationsAdminTests guards it. The schema's other tables
        // (drafts and releases, issue #61) are ordinary Application data and must carry RLS.
        // access.user_status_cache is excluded for the same reason (#245): Keycloak account
        // status is platform data with no application_id and is grant-isolated to egx_access.
        var schemas = string.Join(", ",
            SharedTablesFixture.Modules.Where(m => m is not ("audit" or "applications")).Select(m => $"'{m}'"));
        var rows = await db.AdminQueryAsync(
            $"""
            SELECT n.nspname || '.' || c.relname,
                   pg_get_userbyid(c.relowner),
                   c.relrowsecurity,
                   c.relforcerowsecurity,
                   (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE (n.nspname IN ({schemas})
                   OR (n.nspname = 'applications' AND c.relname NOT IN ('applications', 'outage_notices')))
              AND NOT (n.nspname = 'access' AND c.relname = 'user_status_cache')
              AND c.relkind = 'r'
            """,
            reader => (Table: reader.GetString(0), Owner: reader.GetString(1),
                       Rls: reader.GetBoolean(2), Forced: reader.GetBoolean(3), Policies: reader.GetInt64(4)));

        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            Assert.Equal("egx_migrator", row.Owner);
            Assert.True(row.Rls, $"{row.Table} has RLS disabled");
            Assert.True(row.Forced, $"{row.Table} does not force RLS on its owner");
            Assert.True(row.Policies > 0, $"{row.Table} has no policy");
        }

        var covered = Tables.Select(t => (string)t[0]).ToHashSet();
        covered.Add("access.bff_sessions");
        covered.Add("access.user_preferences");
        covered.Add("access.partners");
        covered.Add("access.partner_users");
        covered.Add("access.partner_administrators");
        covered.Add("access.access_reviews");
        // Owner-scoped (and Admin via app.token_admin); covered by PersonalTokenTests (#244).
        covered.Add("access.personal_tokens");
        covered.Add("access.service_identities");
        Assert.Equal(covered.Order(), rows.Select(r => r.Table).Order());
    }

    [Fact]
    public async Task UserPreferences_RequireAUserScope()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var source = NpgsqlDataSource.Create(SharedTablesFixture.ConnectionStringFor("access"));
        var preferences = new PostgresUserPreferencesStore(source);
        try
        {
            await preferences.SetLanguageAsync(first, "ar");
            await preferences.SetLanguageAsync(second, "en");

            await using var connection = await source.OpenConnectionAsync();
            Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT count(*) FROM access.user_preferences"));
            Assert.Equal(0, await ExecuteAsync(connection, "DELETE FROM access.user_preferences"));

            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, "SELECT set_config('app.user_id', $1, true)", second.ToString());
            Assert.Equal("en", await ScalarAsync<string>(connection, "SELECT language FROM access.user_preferences"));
            Assert.Equal(0, await ExecuteAsync(connection, "UPDATE access.user_preferences SET language = 'en' WHERE user_id = $1", first));
            await transaction.CommitAsync();
            Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT count(*) FROM access.user_preferences"));
        }
        finally
        {
            await preferences.SetLanguageAsync(first, "en");
            await preferences.SetLanguageAsync(second, "en");
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, "SELECT set_config('app.user_id', $1, true)", first.ToString());
            await ExecuteAsync(connection, "DELETE FROM access.user_preferences WHERE user_id = $1", first);
            await transaction.CommitAsync();
            await using var secondTx = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, "SELECT set_config('app.user_id', $1, true)", second.ToString());
            await ExecuteAsync(connection, "DELETE FROM access.user_preferences WHERE user_id = $1", second);
            await secondTx.CommitAsync();
        }
    }

    [Fact]
    public async Task BffSessions_RequireAnOpaqueKeyScope()
    {
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(SharedTablesFixture.ConnectionStringFor("access"));
        var sessions = new PostgresBffSessionStore(source, TimeProvider.System);
        try
        {
            await sessions.StoreAsync(first, [1], DateTimeOffset.UtcNow.AddMinutes(1), "user-1", null);
            await sessions.StoreAsync(second, [2], DateTimeOffset.UtcNow.AddMinutes(1), "user-2", null);
            Assert.Equal(new byte[] { 1 }, (await sessions.GetAsync(first, DateTimeOffset.UtcNow))?.Ticket);

            await using var connection = await source.OpenConnectionAsync();
            Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT count(*) FROM access.bff_sessions"));
            Assert.Equal(0, await ExecuteAsync(connection, "DELETE FROM access.bff_sessions"));

            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, "SELECT set_config('app.bff_session_key', $1, true)", second);
            Assert.Equal(new byte[] { 2 }, await ScalarAsync<byte[]>(connection, "SELECT ticket FROM access.bff_sessions"));
            await transaction.CommitAsync();
            Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT count(*) FROM access.bff_sessions"));
        }
        finally
        {
            await sessions.RemoveAsync(first);
            await sessions.RemoveAsync(second);
        }
    }

    [Fact]
    public async Task RuntimeRoles_HaveNoBypassRls_AndOwnNothing()
    {
        var bypass = await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'egx\\_%' AND rolbypassrls");
        Assert.Equal(0L, bypass);

        var migratorCanLogin = await db.AdminQuerySingleAsync<bool>(
            "SELECT rolcanlogin FROM pg_roles WHERE rolname = 'egx_migrator'");
        Assert.False(migratorCanLogin);

        var moduleRoles = string.Join(", ", SharedTablesFixture.Modules.Select(m => $"'egx_{m}'"));
        var runtimeOwnedTables = await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM pg_tables WHERE tableowner IN ({moduleRoles})");
        Assert.Equal(0L, runtimeOwnedTables);
    }

    [Fact]
    public async Task Wrapper_ScopedRead_OnlyWorksInsideItsTransaction()
    {
        await db.ResetDataAsync();
        await SeedAsync("records", BusinessRecordSeed, AppA);
        await SeedAsync("records", BusinessRecordSeed, AppB);

        // A positive scoped read proves the SET LOCAL took effect: outside a transaction
        // it is a silent no-op and the policy would deny every row.
        var visible = await ScopedAsync<long>("records", AppA, "SELECT count(*) FROM records.business_records");
        Assert.Equal(1L, visible);
    }

    [Fact]
    public async Task PooledConnectionResidue_StillDenies_InsteadOfThrowing()
    {
        await db.ResetDataAsync();
        await SeedAsync("records", BusinessRecordSeed, AppA);

        // The first call leaves the '' residue on the pooled session after commit; the
        // NULLIF in every policy must turn the next unscoped call into "no rows", not a
        // 22P02 error (docs/research/rls-isolation.md §3).
        var scoped = await ScopedAsync<long>("records", AppA, "SELECT count(*) FROM records.business_records");
        Assert.Equal(1L, scoped);

        var unscoped = await ApplicationScope.RunAsync(
            SharedTablesFixture.ConnectionStringFor("records"), null, null, PartnerScope.Internal,
            conn => ScalarAsync<long>(conn, "SELECT count(*) FROM records.business_records"));
        Assert.Equal(0L, unscoped);
    }

    [Fact]
    public async Task Incidents_tables_enforce_rls()
    {
        await db.ResetDataAsync();
        var incidentSeed = (string)Tables.Single(row => (string)row[0] == "integrations.incidents")[2];
        var actionSeed = (string)Tables.Single(row => (string)row[0] == "integrations.incident_actions")[2];
        await SeedAsync("integrations", incidentSeed, AppA);
        await SeedAsync("integrations", incidentSeed, AppB);
        await SeedAsync("integrations", actionSeed, AppA);
        await SeedAsync("integrations", actionSeed, AppB);

        // Each Application sees only its own Incidents and action log, even with a forgotten filter.
        Assert.Equal(2L, await ScopedAsync<long>("integrations", AppA,
            "SELECT count(*) FROM integrations.incidents"));
        Assert.Equal(1L, await ScopedAsync<long>("integrations", AppA,
            "SELECT count(*) FROM integrations.incident_actions"));
        Assert.Equal(0L, await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("integrations"),
            null, null, PartnerScope.Internal, conn => ScalarAsync<long>(conn,
                "SELECT count(*) FROM integrations.incidents")));

        // No Application scope fails closed on writes.
        await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("integrations"), null, null,
                PartnerScope.Internal, conn => ExecuteAsync(conn,
                    "INSERT INTO integrations.incidents (application_id, kind, source_key) VALUES ($1, 'start_failed', 'start:x')",
                    AppA)));

        // The runtime role may UPDATE an Incident but never DELETE it.
        Assert.Equal(2, await ScopedExecuteAsync("integrations", AppA,
            "UPDATE integrations.incidents SET attempt = 2"));
        var deleteIncident = await Assert.ThrowsAsync<PostgresException>(() =>
            ScopedExecuteAsync("integrations", AppA, "DELETE FROM integrations.incidents"));
        Assert.Equal("42501", deleteIncident.SqlState);

        // Incident actions are append-only: no UPDATE or DELETE grant for the runtime role.
        var updateAction = await Assert.ThrowsAsync<PostgresException>(() =>
            ScopedExecuteAsync("integrations", AppA,
                "UPDATE integrations.incident_actions SET reason = 'tampered'"));
        Assert.Equal("42501", updateAction.SqlState);
        var deleteAction = await Assert.ThrowsAsync<PostgresException>(() =>
            ScopedExecuteAsync("integrations", AppA, "DELETE FROM integrations.incident_actions"));
        Assert.Equal("42501", deleteAction.SqlState);
    }

    private async Task SeedAsync(string role, string seed, Guid applicationId)
    {
        // records.form_submissions has a foreign key to workflows.human_tasks; the seed
        // references the deterministic task created here for each Application.
        if (role == "records" && seed.Contains("records.form_submissions", StringComparison.Ordinal))
            await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId,
                null, PartnerScope.Internal, conn => ExecuteAsync(conn,
                    "INSERT INTO workflows.human_tasks (id, application_id) VALUES (md5($1::text)::uuid, $1)",
                    applicationId));
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor(role), applicationId, null,
            PartnerScope.Internal, conn => ExecuteAsync(conn, seed, applicationId));
    }

    private async Task<T> ScopedAsync<T>(string role, Guid applicationId, string sql) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor(role), applicationId, null, PartnerScope.Internal,
            conn => ScalarAsync<T>(conn, sql));

    private async Task<int> ScopedExecuteAsync(string role, Guid applicationId, string sql) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor(role), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, sql));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
