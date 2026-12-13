using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

// Out-of-office delegation (ADR-0048, issue #84): a person hands their named Human Tasks
// to a colleague for a date range, only while the colleague holds the same Application
// Role; completion is audited "done by X on behalf of Y" and the Distinct-Actor Rule
// (ADR-0049) counts both people.
[Collection("Postgres")]
public sealed class DelegationTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("84848484-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("84848484-0000-0000-0000-00000000000b");
    private static readonly Guid UserU = Guid.Parse("84848484-0000-0000-0000-0000000000a0");
    private static readonly Guid UserV = Guid.Parse("84848484-0000-0000-0000-0000000000a1");
    private static readonly Guid PartnerA = Guid.Parse("84848484-0000-0000-0000-0000000000b0");
    private static readonly Guid PartnerB = Guid.Parse("84848484-0000-0000-0000-0000000000b1");
    private static readonly Guid RecordId = Guid.Parse("84848484-0000-0000-0000-0000000000c0");

    // Every test runs as 2026-01-07 UTC so the fixed delegation dates mean the same thing.
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 7, 12, 0, 0, TimeSpan.Zero));

    private readonly IAccess access = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IAccess>();

    [Fact]
    public async Task Create_stores_the_row()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();

        var result = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(201, result.StatusCode);
        Assert.Null(result.Error);
        Assert.NotNull(result.Id);
        Assert.Equal($"{UserV}:examiner:2026-01-05:2026-01-09:",
            await db.AdminQuerySingleAsync<string>(
                $"""
                 SELECT delegate_id || ':' || role_name || ':' || from_date || ':' || to_date || ':' ||
                        coalesce(revoked_at::text, '')
                 FROM access.delegations WHERE id = '{result.Id}'
                 """));
        Assert.Equal("none", await db.AdminQuerySingleAsync<string>(
            $"SELECT coalesce(partner_owner_id::text, 'none') FROM access.delegations WHERE id = '{result.Id}'"));
    }

    [Fact]
    public async Task Delegate_without_the_role_is_rejected()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(UserU);
        await AddMemberAsync(UserV);
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU); // only the delegator holds it

        var result = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("delegate_without_role", result.Error);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM access.delegations"));
    }

    [Fact]
    public async Task Cross_partner_rejected()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        await SeedPartnerAsync(PartnerA, UserU);
        await SeedPartnerAsync(PartnerB, UserV);

        var rejected = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        Assert.Equal(400, rejected.StatusCode);
        Assert.Equal("cross_partner", rejected.Error);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM access.delegations"));

        // The same Partner is allowed, and the delegator's Partner is stored for scoping.
        await db.AdminExecuteAsync(
            $"UPDATE access.partner_users SET partner_id = '{PartnerA}' WHERE user_id = '{UserV}'");
        var allowed = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        Assert.Equal(201, allowed.StatusCode);
        Assert.Equal(PartnerA, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT partner_owner_id FROM access.delegations WHERE id = '{allowed.Id}'"));
    }

    [Fact]
    public async Task Another_application_cannot_reach_it_and_only_the_delegator_revokes()
    {
        await db.ResetDataAsync();
        await SeedExaminersAsync();
        var created = await Delegations().CreateAsync(AppA, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        var id = created.Id!.Value;

        Assert.Empty(await Delegations().ListAsync(AppB, UserU));
        Assert.False(await Delegations().RevokeAsync(AppB, UserU, id));

        // Both are Members of Application A only, so Application B refuses the delegation.
        var other = await Delegations().CreateAsync(AppB, UserU, UserV, "examiner",
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        Assert.Equal(403, other.StatusCode);
        Assert.Equal("not_a_member", other.Error);

        // Someone else's delegation is a 404-shaped refusal, even for a Member holding the role.
        Assert.False(await Delegations().RevokeAsync(AppA, UserV, id));
        Assert.Null(Assert.Single(await Delegations().ListAsync(AppA, UserU)).RevokedAt);

        Assert.True(await Delegations().RevokeAsync(AppA, UserU, id));
        Assert.NotNull(Assert.Single(await Delegations().ListAsync(AppA, UserU)).RevokedAt);
        Assert.False(await Delegations().RevokeAsync(AppA, UserU, id)); // already revoked
    }

    private IDelegations Delegations() => new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IDelegations>();

    private IWorkflows Workflows()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        services.AddSingleton<TimeProvider>(clock);
        return services.BuildServiceProvider().GetRequiredService<IWorkflows>();
    }

    // Both people are Members and both hold 'examiner' directly: the positive baseline.
    private async Task SeedExaminersAsync()
    {
        await AddMemberAsync(UserU);
        await AddMemberAsync(UserV);
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);
        await access.GrantRoleToUserAsync(AppA, "examiner", UserV);
    }

    private Task AddMemberAsync(Guid userId) =>
        access.GrantMembershipAsync(AppA, userId, creator: false, reviewer: false);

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
    }
}
