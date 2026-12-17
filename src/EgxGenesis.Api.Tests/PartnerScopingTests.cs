using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

[Collection("Postgres")]
public sealed class PartnerScopingTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid UserV = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid PartnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PartnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private const string DisclosureModel =
        """
        {"fields": [
          {"name": "amount", "type": "number", "required": true, "min": 0},
          {"name": "reason", "type": "string", "required": true}
        ]}
        """;

    private readonly IAccess access = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IAccess>();
    private readonly IPartnerScope partnerScope = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IPartnerScope>();

    [Fact]
    public async Task Record_of_another_partner_is_404()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);

        var owner = RecordsForAsync(UserU);
        var created = await owner.CreateAsync(AppA, UserU, [], "Disclosure", 1,
            """{"amount": 10, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        Assert.Equal(PartnerA, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT partner_owner_id FROM records.business_records WHERE id = '{created.Id}'"));

        var stranger = RecordsForAsync(UserV);
        var read = await stranger.GetAsync(AppA, UserV, [], "Disclosure", created.Id!.Value);
        Assert.Equal(RecordOutcome.NotFound, read.Outcome);
        Assert.Null(read.Record);

        var update = await stranger.UpdateAsync(AppA, UserV, [], "Disclosure", created.Id.Value,
            revision: 1, """{"amount": 20}""", dataModelVersion: 1);
        Assert.Equal(RecordOutcome.NotFound, update.Outcome);
    }

    [Fact]
    public async Task List_shows_only_own_partner()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);
        await RecordsForAsync(UserU).CreateAsync(AppA, UserU, [], "Disclosure", 1,
            """{"amount": 10, "reason": "a"}""");
        await RecordsForAsync(UserV).CreateAsync(AppA, UserV, [], "Disclosure", 1,
            """{"amount": 20, "reason": "b"}""");

        var forA = await RecordsForAsync(UserU).QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery());
        Assert.Equal(RecordOutcome.Ok, forA.Outcome);
        Assert.Equal(10m, Assert.Single(forA.Records!).Data["amount"]!.GetValue<decimal>());

        var forB = await RecordsForAsync(UserV).QueryAsync(AppA, UserV, [], "Disclosure", 1, new RecordQuery());
        Assert.Equal(20m, Assert.Single(forB.Records!).Data["amount"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task Create_rejects_a_sent_partner_owner()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);

        var result = await RecordsForAsync(UserU).CreateAsync(AppA, UserU, [], "Disclosure", 1,
            $$"""{"amount": 10, "reason": "ok", "partner_owner_id": "{{PartnerB}}"}""");

        Assert.Equal(RecordOutcome.PartnerOwnerNotSettable, result.Outcome);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM records.business_records"));
    }

    [Fact]
    public async Task Partner_user_without_scope_is_denied_by_rls()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        var created = await RecordsForAsync(UserU).CreateAsync(AppA, UserU, [], "Disclosure", 1,
            """{"amount": 10, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        // A raw egx_records transaction declaring only app.application_id: the missing
        // app.partner_mode fails closed on both SELECT and INSERT.
        await using var conn = new NpgsqlConnection(SharedTablesFixture.ConnectionStringFor("records"));
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var declare = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true)", conn, tx))
        {
            declare.Parameters.AddWithValue(AppA.ToString());
            await declare.ExecuteNonQueryAsync();
        }
        await using (var select = new NpgsqlCommand(
            "SELECT count(*) FROM records.business_records", conn, tx))
            Assert.Equal(0L, await select.ExecuteScalarAsync());
        var insert = await Assert.ThrowsAsync<PostgresException>(() =>
        {
            using var cmd = new NpgsqlCommand(
                "INSERT INTO records.business_records (id, application_id, data) VALUES (gen_random_uuid(), $1, '{}'::jsonb)",
                conn, tx);
            cmd.Parameters.AddWithValue(AppA);
            return cmd.ExecuteNonQueryAsync();
        });
        Assert.Equal("42501", insert.SqlState);
    }

    [Fact]
    public async Task Partner_cannot_self_assign_partner_id()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);

        // A forged group or claim never changes the server-resolved Partner.
        var created = await RecordsForAsync(UserU).CreateAsync(AppA, UserU, [$"partner:{PartnerB:N}"],
            "Disclosure", 1, """{"amount": 10, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        Assert.Equal(PartnerA, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT partner_owner_id FROM records.business_records WHERE id = '{created.Id}'"));

        // Nor can the partner role write access.partner_users for another Partner.
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, UserU,
                PartnerScope.ForPartner(PartnerA), async conn =>
                {
                    await using var cmd = new NpgsqlCommand(
                        "UPDATE access.partner_users SET partner_id = $1 WHERE user_id = $2", conn);
                    cmd.Parameters.AddWithValue(PartnerB);
                    cmd.Parameters.AddWithValue(UserU);
                    var changed = await cmd.ExecuteNonQueryAsync();
                    if (changed != 1)
                        throw new InvalidOperationException("The partner_users row must be visible to its owner.");
                    return changed;
                }));
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task Cross_partner_role_reads_and_audits()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);
        var created = await RecordsForAsync(UserV).CreateAsync(AppA, UserV, [], "Disclosure", 1,
            """{"amount": 10, "reason": "ok"}""");

        var withoutFlag = await RecordsForAsync(UserU).GetAsync(AppA, UserU, [], "Disclosure", created.Id!.Value);
        Assert.Equal(RecordOutcome.NotFound, withoutFlag.Outcome);

        await access.DefineRoleAsync(AppA, "regulator");
        await db.AdminExecuteAsync(
            $"UPDATE access.application_roles SET cross_partner = true WHERE application_id = '{AppA}' AND role_name = 'regulator'");
        await access.GrantRoleToUserAsync(AppA, "regulator", UserU);

        var before = await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM audit.audit_records WHERE event_type = 'partner.cross_access' AND actor = '{UserU}'");
        var cross = await RecordsForAsync(UserU).GetAsync(AppA, UserU, [], "Disclosure", created.Id.Value);
        Assert.Equal(RecordOutcome.Ok, cross.Outcome);
        Assert.Equal(before + 1, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM audit.audit_records WHERE event_type = 'partner.cross_access' AND actor = '{UserU}'"));

        await db.AdminExecuteAsync(
            $"DELETE FROM access.role_grants WHERE application_id = '{AppA}' AND role_name = 'regulator' AND grantee = '{UserU}'");
        var revoked = await RecordsForAsync(UserU).GetAsync(AppA, UserU, [], "Disclosure", created.Id.Value);
        Assert.Equal(RecordOutcome.NotFound, revoked.Outcome);
    }

    [Fact]
    public async Task New_entity_is_scoped_without_route_change()
    {
        await db.ResetDataAsync();
        await PublishDisclosureAsync("Disclosure");
        await PublishDisclosureAsync("Complaint");
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);
        await access.GrantPermissionAsync(AppA, "partner-user", "create", "Complaint");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Complaint");
        foreach (var field in new[] { "amount", "reason" })
        {
            await access.GrantPermissionAsync(AppA, "partner-user", "read", "Complaint", field);
            await access.GrantPermissionAsync(AppA, "partner-user", "write", "Complaint", field);
        }

        var created = await RecordsForAsync(UserU).CreateAsync(AppA, UserU, [], "Complaint", 1,
            """{"amount": 10, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        var read = await RecordsForAsync(UserV).GetAsync(AppA, UserV, [], "Complaint", created.Id!.Value);
        Assert.Equal(RecordOutcome.NotFound, read.Outcome);
        var list = await RecordsForAsync(UserV).QueryAsync(AppA, UserV, [], "Complaint", 1, new RecordQuery());
        Assert.Empty(list.Records!);
    }

    [Fact]
    public async Task Every_partner_scoped_table_has_the_policy()
    {
        var tables = await db.AdminQueryAsync(
            """
            SELECT n.nspname || '.' || c.relname,
                   bool_or(a.attname = 'partner_owner_id'),
                   bool_or(p.polname = 'partner_scope' AND NOT p.polpermissive)
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname IN ('data', 'partner_owner_id')
            LEFT JOIN pg_policy p ON p.polrelid = c.oid AND p.polname = 'partner_scope'
            WHERE n.nspname IN ('records', 'workflows') AND c.relkind = 'r'
              AND EXISTS (SELECT 1 FROM pg_attribute d WHERE d.attrelid = c.oid AND d.attname = 'data')
            GROUP BY c.oid, n.nspname, c.relname
            ORDER BY 1
            """,
            reader => (Table: reader.GetString(0), OwnerColumn: reader.GetBoolean(1), Policy: reader.GetBoolean(2)));

        Assert.Contains(tables, t => t.Table == "records.business_records");
        foreach (var table in tables)
        {
            Assert.True(table.OwnerColumn, $"{table.Table} is missing partner_owner_id");
            Assert.True(table.Policy, $"{table.Table} is missing the RESTRICTIVE partner_scope policy");
        }
    }

    private IRecords RecordsForAsync(Guid userId)
    {
        var services = new ServiceCollection();
        services.AddSingleton(access);
        services.AddSingleton(partnerScope);
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        return services.BuildServiceProvider().GetRequiredService<IRecords>();
    }

    private async Task PublishDisclosureAsync(string entity)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null,
            PartnerScope.Internal);
        await RecordsForAsync(UserU).SaveDataModelVersionAsync(AppA, UserU, entity, 1,
            DisclosureModel, scope);
        await scope.Transaction.CommitAsync();
    }

    private async Task SeedPartnerAsync(Guid partnerId, Guid userId)
    {
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, userId,
            PartnerScope.ForPartner(partnerId), async conn =>
            {
                await using var partner = new NpgsqlCommand(
                    "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3) ON CONFLICT (id) DO NOTHING",
                    conn);
                partner.Parameters.AddWithValue(partnerId);
                partner.Parameters.AddWithValue($"partner-{partnerId:N}");
                partner.Parameters.AddWithValue("Partner");
                await partner.ExecuteNonQueryAsync();
                await using var member = new NpgsqlCommand(
                    "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2) ON CONFLICT (user_id) DO NOTHING",
                    conn);
                member.Parameters.AddWithValue(userId);
                member.Parameters.AddWithValue(partnerId);
                await member.ExecuteNonQueryAsync();
                return 0;
            });

        await access.GrantMembershipAsync(AppA, userId, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "partner-user");
        await access.GrantPermissionAsync(AppA, "partner-user", "create", "Disclosure");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Disclosure");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Disclosure", "amount");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Disclosure", "reason");
        await access.GrantPermissionAsync(AppA, "partner-user", "write", "Disclosure", "amount");
        await access.GrantPermissionAsync(AppA, "partner-user", "write", "Disclosure", "reason");
        await access.GrantRoleToUserAsync(AppA, "partner-user", userId);
    }
}
