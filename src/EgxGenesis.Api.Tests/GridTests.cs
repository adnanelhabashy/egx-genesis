using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Grids (#101): the Records query contract (filters, sort, paging, search and aggregates)
// through Records only, with field permissions and Partner scope applied on the server.
[Collection("Postgres")]
public sealed class GridTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid PartnerA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PartnerB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly string[] NoGroups = [];

    private const string DisclosureModel =
        """
        {"fields": [
          {"name": "amount", "type": "number", "required": true},
          {"name": "reason", "type": "string", "required": true},
          {"name": "examinerNotes", "type": "string"}
        ]}
        """;

    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;

    public GridTests(SharedTablesFixture db)
    {
        this.db = db;
        var accessProvider = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider();
        access = accessProvider.GetRequiredService<IAccess>();
        var services = new ServiceCollection();
        services.AddSingleton(access);
        services.AddSingleton(accessProvider.GetRequiredService<IPartnerScope>());
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        records = services.BuildServiceProvider().GetRequiredService<IRecords>();
    }

    private async Task SaveModelAsync(Guid app, string entity, int version, string definition)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", app, null, PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(app, UserU, entity, version, definition, scope);
        await scope.Transaction.CommitAsync();
    }

    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    // A Partner User whose Partner is the actor id, with create/write so records can be
    // seeded through #77's Partner scope, and read only on the named fields.
    private async Task SeedPartnerAsync(Guid app, Guid partnerUserId, string[] readFields,
        string entity = "Disclosure", string[]? writeFields = null)
    {
        writeFields ??= readFields;
        await using (var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using (var partner = new NpgsqlCommand(
                "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner') " +
                "ON CONFLICT (id) DO NOTHING", conn))
            {
                partner.Parameters.AddWithValue(partnerUserId);
                partner.Parameters.AddWithValue($"partner-{partnerUserId:N}");
                await partner.ExecuteNonQueryAsync();
            }
            await using (var member = new NpgsqlCommand(
                "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2) " +
                "ON CONFLICT (user_id) DO NOTHING", conn))
            {
                member.Parameters.AddWithValue(partnerUserId);
                member.Parameters.AddWithValue(partnerUserId);
                await member.ExecuteNonQueryAsync();
            }
        }
        await access.GrantMembershipAsync(app, partnerUserId, creator: false, reviewer: false);
        var role = $"partner-{partnerUserId:N}";
        await access.DefineRoleAsync(app, role);
        await access.GrantPermissionAsync(app, role, "create", entity);
        await access.GrantPermissionAsync(app, role, "read", entity);
        foreach (var field in writeFields)
            await access.GrantPermissionAsync(app, role, "write", entity, field);
        foreach (var field in readFields)
            await access.GrantPermissionAsync(app, role, "read", entity, field);
        await access.GrantRoleToUserAsync(app, role, partnerUserId);
    }

    private async Task<Guid> SeedRecordForPartnerAsync(Guid app, Guid partnerUserId, string payload,
        string entity = "Disclosure", int version = 1)
    {
        var created = await records.CreateAsync(app, partnerUserId, NoGroups, entity, version, payload);
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        return created.Id!.Value;
    }

    [Fact]
    public async Task Query_applies_field_and_partner_filters()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedPartnerAsync(AppA, PartnerB, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        var mine = await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 10, "reason": "ok", "examinerNotes": "secret"}""");
        await SeedRecordForPartnerAsync(AppA, PartnerB, """{"amount": 20, "reason": "ok"}""");

        var result = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1, new RecordQuery());

        Assert.Equal(RecordOutcome.Ok, result.Outcome);
        var record = Assert.Single(result.Records!);
        Assert.Equal(mine, record.Id);
        Assert.Equal(10m, record.Data["amount"]!.GetValue<decimal>());
        Assert.False(record.Data.ContainsKey("reason"));
        Assert.False(record.Data.ContainsKey("examinerNotes"));
    }
}
