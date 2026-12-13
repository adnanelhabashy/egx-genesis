using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Record Store Entities through Records (ADR-0009, ADR-0017, ADR-0047, issue #63): a
// published Entity is an immutable Data Model Version; Records validates every write
// against it, strips unreadable fields, rejects unwritable ones, and denies by default.
[Collection("Postgres")]
public sealed class RecordsModuleTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly string[] NoGroups = [];

    private const string DisclosureModel =
        """
        {
          "fields": [
            {"name": "amount", "type": "number", "required": true, "min": 0, "max": 1000000},
            {"name": "reason", "type": "string", "required": true, "maxLength": 10},
            {"name": "examinerNotes", "type": "string"},
            {"name": "copies", "type": "integer", "min": 1},
            {"name": "urgent", "type": "boolean"}
          ]
        }
        """;

    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;

    public RecordsModuleTests(SharedTablesFixture db)
    {
        this.db = db;
        access = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider()
            .GetRequiredService<IAccess>();
        var services = new ServiceCollection();
        services.AddSingleton(access);
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        records = services.BuildServiceProvider().GetRequiredService<IRecords>();
    }

    // #211: Release Publish writes each pinned Data Model at its Definition version; the
    // module-level tests seed exactly those rows.
    private async Task SaveModelAsync(Guid app, string entity, int version, string definition)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", app, null);
        await records.SaveDataModelVersionAsync(app, UserU, entity, version, definition, scope);
        await scope.Transaction.CommitAsync();
    }

    // A clerk who may create Disclosures and write every field except examinerNotes —
    // the ADR-0047 example: entity-level create never opens a field.
    private async Task SeedClerkAsync(Guid app, Guid user)
    {
        await access.GrantMembershipAsync(app, user, creator: false, reviewer: false);
        await access.DefineRoleAsync(app, "clerk");
        await access.GrantPermissionAsync(app, "clerk", "create", "Disclosure");
        foreach (var field in new[] { "amount", "reason", "copies", "urgent" })
            await access.GrantPermissionAsync(app, "clerk", "write", "Disclosure", field);
        await access.GrantRoleToUserAsync(app, "clerk", user);
    }

    private async Task SeedReaderAsync(Guid app, Guid user, params string[] readableFields)
        => await SeedReaderWithRoleAsync(app, user, "partner-user", readableFields);

    private async Task SeedReaderWithRoleAsync(Guid app, Guid user, string role, params string[] readableFields)
    {
        await access.GrantMembershipAsync(app, user, creator: false, reviewer: false);
        await access.DefineRoleAsync(app, role);
        await access.GrantPermissionAsync(app, role, "read", "Disclosure");
        foreach (var field in readableFields)
            await access.GrantPermissionAsync(app, role, "read", "Disclosure", field);
        await access.GrantRoleToUserAsync(app, role, user);
    }

    private async Task<long> StoredCountAsync(Guid app) => await db.AdminQuerySingleAsync<long>(
        $"SELECT count(*) FROM records.business_records WHERE application_id = '{app}'");

    [Fact]
    public async Task SaveDataModelVersion_writes_immutable_versions_and_rejects_invalid_definitions()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SaveModelAsync(AppA, "Disclosure", 2, DisclosureModel.Replace(
            """{"name": "urgent", "type": "boolean"}""",
            """{"name": "urgent", "type": "boolean"}, {"name": "note", "type": "string"}""",
            StringComparison.Ordinal));

        // A newer Version never rewrites an older one (ADR-0009); the grant-level proof
        // that no UPDATE/DELETE can touch a Version lives in SharedTableIsolationTests.
        var stored = await db.AdminQueryAsync(
            $"SELECT version, definition->'fields'->0->>'maxLength' FROM records.data_model_versions " +
            $"WHERE application_id = '{AppA}' ORDER BY version",
            reader => (Version: reader.GetInt32(0), ReasonMaxLength: reader.IsDBNull(1) ? null : reader.GetString(1)));
        Assert.Equal(2, stored.Count);
        Assert.Equal(1, stored[0].Version);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            SaveModelAsync(AppA, "Disclosure", 3, "not json"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SaveModelAsync(AppA, "Disclosure", 3, """{"fields": [{"name": "x"}]}"""));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SaveModelAsync(AppA, "Disclosure", 3,
                """{"fields": [{"name": "x", "type": "string"}, {"name": "x", "type": "number"}]}"""));
        // Any constraint that would be stored but not enforced is rejected too.
        foreach (var unenforced in new[]
        {
            """{"fields": [{"name": "x", "type": "string", "pattern": "^a"}]}""",
            """{"fields": [{"name": "x", "type": "string", "maxLength": "10"}]}""",
            """{"fields": [{"name": "x", "type": "string", "maxLength": 2.5}]}""",
            """{"fields": [{"name": "x", "type": "number", "min": "0"}]}""",
            """{"fields": [{"name": "x", "type": "string", "format": "uuid"}]}""",
            """{"fields": [{"name": "x", "type": "number", "format": "email"}]}""",
        })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                SaveModelAsync(AppA, "Disclosure", 3, unenforced));
        await Assert.ThrowsAsync<InvalidDataModelChangeException>(() =>
            SaveModelAsync(AppA, "Disclosure", 3, """{"fields":[]}"""));
    }

    [Fact]
    public async Task Unpublished_entity_is_unknown_for_create_and_query()
    {
        await db.ResetDataAsync();
        await SeedClerkAsync(AppA, UserU);
        // The permission gates come first (deny by default); these grants open them so the
        // missing Data Model Version is what answers.
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Disclosure");

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1, """{"amount": 5}""");
        Assert.Equal(RecordOutcome.UnknownEntity, created.Outcome);
        var queried = await records.QueryAsync(AppA, UserU, NoGroups, "Disclosure", 1);
        Assert.Equal(RecordOutcome.UnknownEntity, queried.Outcome);
    }

    [Theory]
    [InlineData("""{"reason": "ok"}""", "amount")] // required
    [InlineData("""{"amount": null, "reason": "ok"}""", "amount")] // null is missing
    [InlineData("""{"amount": "abc", "reason": "ok"}""", "amount")] // type
    [InlineData("""{"amount": -5, "reason": "ok"}""", "amount")] // min
    [InlineData("""{"amount": 2000000, "reason": "ok"}""", "amount")] // max
    [InlineData("""{"amount": 5, "reason": "far too long"}""", "reason")] // maxLength
    [InlineData("""{"amount": 5, "reason": "ok", "copies": 1.5}""", "copies")] // integer
    [InlineData("""{"amount": 5, "reason": "ok", "copies": 0}""", "copies")] // min
    [InlineData("""{"amount": 5, "reason": "ok", "urgent": "yes"}""", "urgent")] // boolean
    [InlineData("""{"amount": 5, "reason": "ok", "bogus": 1}""", "bogus")] // unknown field
    [InlineData("""{"amount": 1e400, "reason": "ok"}""", "amount")] // out of decimal range: 400, not 500
    public async Task Create_violating_the_version_is_invalid_and_stores_nothing(string payload, string field)
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1, payload);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors!, error => error.Field == field);
        Assert.Equal(0L, await StoredCountAsync(AppA));
    }

    [Fact]
    public async Task Create_without_entity_create_permission_is_denied()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedReaderAsync(AppA, UserU, "amount"); // read only, no create

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "ok"}""");

        Assert.Equal(RecordOutcome.Denied, result.Outcome);
        Assert.Equal(0L, await StoredCountAsync(AppA));
    }

    [Fact]
    public async Task Create_writing_an_unwritable_field_is_rejected_whole()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "ok", "examinerNotes": "sneaky"}""");

        Assert.Equal(RecordOutcome.Denied, result.Outcome);
        Assert.Equal(["examinerNotes"], result.UnwritableFields);
        Assert.Equal(0L, await StoredCountAsync(AppA));
    }

    [Fact]
    public async Task Create_stamps_the_version_it_validated_against()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        Assert.NotNull(created.Id);
        Assert.Equal(1, created.DataModelVersion);
        Assert.Equal(1, await db.AdminQuerySingleAsync<int>(
            $"SELECT data_model_version FROM records.business_records WHERE id = '{created.Id}'"));

        // Version 2 adds a required field; a write that omits it is invalid, and the stored
        // record keeps the Version it was created under.
        await SaveModelAsync(AppA, "Disclosure", 2, DisclosureModel.Replace(
            """{"name": "urgent", "type": "boolean"}""",
            """{"name": "urgent", "type": "boolean"}, {"name": "ticket", "type": "string", "required": true, "default": "n/a"}""",
            StringComparison.Ordinal));
        var tooBig = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 2, """{"amount": 500}""");
        Assert.Equal(RecordOutcome.Invalid, tooBig.Outcome);
        Assert.Equal(1, await db.AdminQuerySingleAsync<int>(
            $"SELECT data_model_version FROM records.business_records WHERE id = '{created.Id}'"));
    }

    [Fact]
    public async Task Form_rules_filter_the_bound_entity_only()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, """
            {"fields": [
              {"name": "kind", "type": "string"},
              {"name": "amount", "type": "number"}
            ]}
            """);
        await SaveModelAsync(AppA, "Other", 1, """
            {"fields": [{"name": "amount", "type": "number"}]}
            """);
        await SeedClerkAsync(AppA, UserU);
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", "kind");
        await access.GrantPermissionAsync(AppA, "clerk", "create", "Other");
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Other", "amount");

        const string form = """
            {
              "display": "form",
              "entity": "Disclosure",
              "components": [
                {"type": "textfield", "key": "kind"},
                {"type": "number", "key": "amount"}
              ],
              "rules": [
                {"key": "show-amount", "kind": "visibility", "target": "amount",
                 "expression": {"op": "eq", "args": [
                   {"field": "kind"}, {"lit": {"t": "string", "v": "senior"}}]},
                 "tests": [{"name": "clerk", "data": {"kind": {"t": "string", "v": "clerk"}},
                            "expect": {"value": {"t": "bool", "v": false}}}]}
              ]
            }
            """;

        var disclosure = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"kind": "clerk", "amount": 5}""", form);
        Assert.Equal(RecordOutcome.Ok, disclosure.Outcome);
        var disclosureData = await db.AdminQuerySingleAsync<string>(
            $"SELECT data::text FROM records.business_records WHERE id = '{disclosure.Id}'");
        Assert.DoesNotContain("amount", disclosureData);

        // The same active Form must never filter another Entity's payload.
        var other = await records.CreateAsync(AppA, UserU, NoGroups, "Other", 1,
            """{"amount": 5}""", form);
        Assert.Equal(RecordOutcome.Ok, other.Outcome);
        var otherData = await db.AdminQuerySingleAsync<string>(
            $"SELECT data::text FROM records.business_records WHERE id = '{other.Id}'");
        Assert.Contains("\"amount\": 5", otherData);
    }

    [Fact]
    public async Task Query_strips_fields_the_actor_cannot_read()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        var clerk = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        await SeedClerkAsync(AppA, clerk);
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", "examinerNotes");
        var created = await records.CreateAsync(AppA, clerk, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "fees", "examinerNotes": "check twice"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        // The ADR-0047 example: the partner reads amount only; examinerNotes cannot leak.
        var partner = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        await SeedReaderAsync(AppA, partner, "amount");
        var forPartner = await records.QueryAsync(AppA, partner, NoGroups, "Disclosure", 1);
        var record = Assert.Single(forPartner.Records!);
        Assert.Equal(created.Id, record.Id);
        Assert.Equal(1, record.DataModelVersion);
        Assert.Equal(500m, record.Data["amount"]!.GetValue<decimal>());
        Assert.False(record.Data.ContainsKey("reason"));
        Assert.False(record.Data.ContainsKey("examinerNotes"));

        // Entity-level read alone opens no field at all (its own role: roles are
        // per-Application, so reusing "partner-user" would inherit amount).
        var bare = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        await SeedReaderWithRoleAsync(AppA, bare, "auditor");
        var forBare = await records.QueryAsync(AppA, bare, NoGroups, "Disclosure", 1);
        Assert.Empty(Assert.Single(forBare.Records!).Data);
    }

    [Fact]
    public async Task Query_without_entity_read_is_denied()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU); // create and write, but no read

        var result = await records.QueryAsync(AppA, UserU, NoGroups, "Disclosure", 1);

        Assert.Equal(RecordOutcome.Denied, result.Outcome);
        Assert.Null(result.Records);
    }

    [Fact]
    public async Task V1_step_on_v2_record_keeps_v2_fields()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SaveModelAsync(AppA, "Disclosure", 2, DisclosureModel.Replace(
            """{"name": "reason", "type": "string", "required": true, "maxLength": 10}""",
            """{"name": "reason", "type": "string", "required": true, "maxLength": 50}, {"name": "category", "type": "string", "required": true, "default": "tax"}""",
            StringComparison.Ordinal));
        await SeedClerkAsync(AppA, UserU);
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", "category");

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 2,
            """{"amount": 500, "reason": "twenty characters!", "category": "tax"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        Assert.Equal(2, created.DataModelVersion);

        // A step pinned to v1 updates amount only: v1 does not know "category" or the 20-char
        // reason, so neither may fail validation, and the stored Version must not regress.
        var updated = await records.UpdateAsync(AppA, UserU, NoGroups, "Disclosure", created.Id!.Value,
            revision: 1, """{"amount": 750}""", dataModelVersion: 1);

        Assert.Equal(RecordOutcome.Ok, updated.Outcome);
        var record = updated.Record!;
        Assert.Equal(2, record.Revision);
        Assert.Equal(2, record.DataModelVersion);
        Assert.Equal(750m, record.Data["amount"]!.GetValue<decimal>());
        Assert.Equal("twenty characters!", record.Data["reason"]!.GetValue<string>());
        Assert.Equal("tax", record.Data["category"]!.GetValue<string>());
        Assert.Equal(2, await db.AdminQuerySingleAsync<int>(
            $"SELECT data_model_version FROM records.business_records WHERE id = '{created.Id}'"));
    }

    [Fact]
    public async Task V2_step_adds_a_v2_field()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", "category");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "fees"}""");
        Assert.Equal(1, created.DataModelVersion);

        await SaveModelAsync(AppA, "Disclosure", 2, DisclosureModel.Replace(
            """{"name": "urgent", "type": "boolean"}""",
            """{"name": "urgent", "type": "boolean"}, {"name": "category", "type": "string", "required": true, "default": "n/a"}""",
            StringComparison.Ordinal));

        // Under v2 the merged result is missing the newly required "category": rejected.
        var missing = await records.UpdateAsync(AppA, UserU, NoGroups, "Disclosure", created.Id!.Value,
            revision: 1, """{"amount": 600}""", dataModelVersion: 2);
        Assert.Equal(RecordOutcome.Invalid, missing.Outcome);
        Assert.Contains(missing.Errors!, error => error.Field == "category");

        var updated = await records.UpdateAsync(AppA, UserU, NoGroups, "Disclosure", created.Id!.Value,
            revision: 1, """{"category": "tax"}""", dataModelVersion: 2);

        Assert.Equal(RecordOutcome.Ok, updated.Outcome);
        var record = updated.Record!;
        Assert.Equal(2, record.Revision);
        Assert.Equal(2, record.DataModelVersion);
        Assert.Equal(500m, record.Data["amount"]!.GetValue<decimal>());
        Assert.Equal("fees", record.Data["reason"]!.GetValue<string>());
        Assert.Equal("tax", record.Data["category"]!.GetValue<string>());
    }

    [Fact]
    public async Task Foreign_application_record_is_404()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SaveModelAsync(AppB, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);
        await SeedReaderAsync(AppB, UserU, "amount");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        var foreign = await records.GetAsync(AppB, UserU, NoGroups, "Disclosure", created.Id!.Value);
        Assert.Equal(RecordOutcome.NotFound, foreign.Outcome);
        Assert.Null(foreign.Record);

        // Reading a Disclosure record through an Other route the caller holds read on is also 404.
        await SaveModelAsync(AppA, "Other", 1, """{"fields": [{"name": "amount", "type": "number"}]}""");
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Other");
        var wrongEntity = await records.GetAsync(AppA, UserU, NoGroups, "Other", created.Id.Value);
        Assert.Equal(RecordOutcome.NotFound, wrongEntity.Outcome);
    }

    [Fact]
    public async Task Get_without_entity_read_is_denied()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU); // create and write, but no read
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "ok"}""");

        var result = await records.GetAsync(AppA, UserU, NoGroups, "Disclosure", created.Id!.Value);

        Assert.Equal(RecordOutcome.Denied, result.Outcome);
        Assert.Null(result.Record);
    }

    [Fact]
    public async Task Records_never_leak_across_applications()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SaveModelAsync(AppB, "Disclosure", 1, DisclosureModel);
        await SeedClerkAsync(AppA, UserU);
        await SeedReaderAsync(AppB, UserU, "amount");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 500, "reason": "ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        // Same Entity name, same user, published model in B — and still nothing to see.
        var inB = await records.QueryAsync(AppB, UserU, NoGroups, "Disclosure", 1);
        Assert.Equal(RecordOutcome.Ok, inB.Outcome);
        Assert.Empty(inB.Records!);
    }
}
