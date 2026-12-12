using EgxGenesis.Modules.Access;
using Microsoft.Extensions.DependencyInjection;

// Deny-by-default permissions in Access (ADR-0016, ADR-0047, issue #60): Application
// Roles are defined per Application, granted to directory groups or users, and CanAsync
// allows exactly what a held role explicitly permits — action, Entity and field level.
[Collection("Postgres")]
public sealed class AccessPermissionsTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid UserV = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly string[] NoGroups = [];

    // Both users are Members of both Applications, so these tests isolate the role checks.
    private async Task ResetWithMembersAsync()
    {
        await db.ResetDataAsync();
        foreach (var app in new[] { AppA, AppB })
        foreach (var user in new[] { UserU, UserV })
            await access.GrantMembershipAsync(app, user, creator: false, reviewer: false);
    }

    private readonly IAccess access = new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .BuildServiceProvider()
        .GetRequiredService<IAccess>();

    [Fact]
    public async Task RoleGrantedToGroup_GroupMembersCan_OthersCannot()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");
        await access.GrantRoleToGroupAsync(AppA, "examiner", "egx-examiners");

        Assert.True(await access.CanAsync(AppA, UserU, ["egx-examiners"], "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, ["egx-auditors"], "read", "Disclosure"));
    }

    [Fact]
    public async Task RoleGrantedToUser_OnlyThatUserCan()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);

        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserV, NoGroups, "read", "Disclosure"));
    }

    [Fact]
    public async Task NothingGranted_DeniesEveryActionAndResource()
    {
        await ResetWithMembersAsync();
        // A permission no role holds, and a role nobody holds: neither opens anything.
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");

        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "write", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "create", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure.examinerNotes"));
        Assert.False(await access.CanAsync(AppA, UserU, ["egx-examiners"], "read", "Disclosure"));
    }

    [Fact]
    public async Task GrantedPermission_DoesNotImplyOtherActionsEntitiesOrFields()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure", "examinerNotes");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);

        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure.examinerNotes"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "write", "Disclosure.examinerNotes"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure.amount"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "PurchaseRequest.examinerNotes"));
    }

    // The ADR-0047 example: examinerNotes is readable and writable by Examiners and
    // unreadable by Partner Users, whose entity-level read never opens it.
    [Fact]
    public async Task FieldPermissions_AreEvaluatedPerApplicationRole()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure", "examinerNotes");
        await access.GrantPermissionAsync(AppA, "examiner", "write", "Disclosure", "examinerNotes");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);

        await access.DefineRoleAsync(AppA, "partner-user");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Disclosure");
        await access.GrantPermissionAsync(AppA, "partner-user", "read", "Disclosure", "amount");
        await access.GrantRoleToUserAsync(AppA, "partner-user", UserV);

        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure.examinerNotes"));
        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "write", "Disclosure.examinerNotes"));
        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure.amount"));

        Assert.True(await access.CanAsync(AppA, UserV, NoGroups, "read", "Disclosure"));
        Assert.True(await access.CanAsync(AppA, UserV, NoGroups, "read", "Disclosure.amount"));
        Assert.False(await access.CanAsync(AppA, UserV, NoGroups, "read", "Disclosure.examinerNotes"));
        Assert.False(await access.CanAsync(AppA, UserV, NoGroups, "write", "Disclosure.examinerNotes"));
    }

    [Fact]
    public async Task GrantInAnotherApplication_DoesNotLeak()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);

        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppB, UserU, NoGroups, "read", "Disclosure"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData(".examinerNotes")]
    [InlineData("Disclosure.")]
    [InlineData("Disclosure.examinerNotes.extra")]
    public async Task MalformedResource_IsDenied_NotAnError(string resource)
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure", "examinerNotes");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);

        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", resource));
    }

    // GLOSSARY: Membership is a prerequisite for any role. A role held directly or through a
    // group opens nothing in an Application the user was never admitted to.
    [Fact]
    public async Task RoleWithoutMembership_IsDenied()
    {
        await db.ResetDataAsync();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");
        await access.GrantRoleToUserAsync(AppA, "examiner", UserU);
        await access.GrantRoleToGroupAsync(AppA, "examiner", "egx-examiners");

        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserV, ["egx-examiners"], "read", "Disclosure"));

        await access.GrantMembershipAsync(AppA, UserU, creator: false, reviewer: false);
        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, UserV, ["egx-examiners"], "read", "Disclosure"));
    }

    // Issue #174: an Admin is an ordinary Member here. No role grant means no access; the
    // self-grant is the same grant route any Admin uses.
    [Fact]
    public async Task Admin_without_a_role_reads_no_records()
    {
        await ResetWithMembersAsync();
        await access.DefineRoleAsync(AppA, "auditor");
        await access.GrantPermissionAsync(AppA, "auditor", "read", "Disclosure");

        Assert.False(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));

        await access.GrantRoleToUserAsync(AppA, "auditor", UserU);
        Assert.True(await access.CanAsync(AppA, UserU, NoGroups, "read", "Disclosure"));
    }

    // Issue #174: a group Membership admits its members; a user Membership row is not needed.
    [Fact]
    public async Task GroupMembership_AdmitsWithoutUserMembership()
    {
        await db.ResetDataAsync();
        var outsider = Guid.NewGuid();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure");
        await access.GrantRoleToGroupAsync(AppA, "examiner", "egx-examiners");

        await using (var tx = await access.BeginAsync(AppA))
        {
            await access.GrantGroupMembershipAsync(tx, AppA, "egx-examiners", creator: false, reviewer: false);
            await tx.Transaction.CommitAsync();
        }

        Assert.True(await access.CanAsync(AppA, outsider, ["egx-examiners"], "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, outsider, [], "read", "Disclosure"));
        Assert.False(await access.CanAsync(AppA, outsider, ["egx-auditors"], "read", "Disclosure"));
    }

    // Deny by default (issue #174): every missing precondition denies — no Membership, no
    // grant, the role held through a group the actor is not in, entity vs field, wrong action,
    // unknown Entity and a malformed resource.
    [Theory]
    [InlineData("read", "Disclosure")]
    [InlineData("write", "Disclosure.amount")]
    [InlineData("read", "Disclosure.examinerNotes")]
    [InlineData("create", "Disclosure")]
    [InlineData("read", "PurchaseRequest")]
    [InlineData("read", "")]
    public async Task Denials(string action, string resource)
    {
        await ResetWithMembersAsync();
        var outsider = Guid.NewGuid();
        await access.DefineRoleAsync(AppA, "examiner");
        await access.GrantPermissionAsync(AppA, "examiner", "read", "Disclosure", "amount");
        await access.GrantRoleToGroupAsync(AppA, "examiner", "egx-examiners");
        await access.GrantRoleToUserAsync(AppA, "examiner", outsider);

        Assert.False(await access.CanAsync(AppA, outsider, NoGroups, action, resource));
        Assert.False(await access.CanAsync(AppA, UserU, ["egx-examiners"], action, resource));
        Assert.False(await access.CanAsync(AppA, UserV, ["egx-examiners"], action, resource));

        // Positive control: the one granted field stays allowed.
        Assert.True(await access.CanAsync(AppA, UserU, ["egx-examiners"], "read", "Disclosure.amount"));
    }

    [Fact]
    public async Task GrantingToAnUndefinedRole_IsRejected()
    {
        await ResetWithMembersAsync();
        // Roles are defined per Application before they can be granted or hold permissions.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            access.GrantRoleToUserAsync(AppA, "no-such-role", UserU));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            access.GrantPermissionAsync(AppA, "no-such-role", "read", "Disclosure"));
    }
}
