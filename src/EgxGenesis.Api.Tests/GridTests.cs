using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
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
        Assert.Equal(1L, result.Total);
        Assert.Equal(10m, record.Data["amount"]!.GetValue<decimal>());
        Assert.False(record.Data.ContainsKey("reason"));
        Assert.False(record.Data.ContainsKey("examinerNotes"));
    }

    [Theory]
    [InlineData("eq", "=")]
    [InlineData("neq", "<>")]
    [InlineData("lt", "<")]
    [InlineData("lte", "<=")]
    [InlineData("gt", ">")]
    [InlineData("gte", ">=")]
    [InlineData("contains", "strpos(lower(records.arabic_normalize((data ->> $3))), lower(records.arabic_normalize($4))) > 0")]
    [InlineData("starts_with", "starts_with(lower(records.arabic_normalize((data ->> $3))), lower(records.arabic_normalize($4)))")]
    public void Query_builder_units(string op, string expected)
    {
        var fields = DataModelDefinition.Parse(DisclosureModel);
        var built = RecordQueryBuilder.Build(fields, ["amount", "reason", "examinerNotes"],
            new RecordQuery(Filters: [new RecordFilter("reason", op, "fees")]),
            ManagedTables.RecordStoreStorage, "records.business_records", AppA, "Disclosure");

        Assert.Null(built.Error);
        var sql = built.Sql!.Sql;
        Assert.Contains("count(*) OVER() AS total", sql);
        Assert.Contains("ORDER BY id ASC", sql);
        Assert.Contains("LIMIT $5 OFFSET $6", sql);
        if (op is "eq" or "neq" or "lt" or "lte" or "gt" or "gte")
            Assert.Contains($"(data ->> $3) {expected} $4", sql);
        else
            Assert.Contains(expected, sql);
        Assert.Equal("reason", built.Sql.Parameters[2].Value);
        Assert.Equal("fees", built.Sql.Parameters[3].Value);
        Assert.Equal(50, built.Sql.Parameters[4].Value);
        Assert.Equal(0, built.Sql.Parameters[5].Value);
    }

    [Theory]
    [InlineData("sort-desc", "ORDER BY records.arabic_normalize((data ->> $3)) DESC NULLS LAST, id ASC LIMIT $4 OFFSET $5")]
    [InlineData("sort-arabic", "records.arabic_normalize(coalesce((data -> $3) ->> 'ar', (data -> $3) ->> 'en')) ASC NULLS LAST")]
    [InlineData("search", "strpos(lower(records.arabic_normalize((data ->> $4))), lower(records.arabic_normalize($3))) > 0")]
    [InlineData("managed-filter", "FROM \"app_alpha\".\"Disclosure\" WHERE application_id = $1 AND (\"amount\" >= $2) ORDER BY \"amount\" DESC NULLS LAST, id ASC LIMIT $3 OFFSET $4")]
    [InlineData("managed-search", "strpos(lower(records.arabic_normalize(\"reason\")), lower(records.arabic_normalize($2))) > 0")]
    public void Query_builder_builds_sort_search_and_managed(string scenario, string expected)
    {
        var fields = DataModelDefinition.Parse(
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "reason", "type": "string"},
              {"name": "title", "type": "localisedText", "requiredLanguages": "either"},
              {"name": "examinerNotes", "type": "string"}
            ]}
            """);
        var readable = new HashSet<string>(["amount", "reason", "title"]);
        var (query, storage, target, entity) = scenario switch
        {
            "sort-desc" => (new RecordQuery(Sort: [new RecordSort("reason", true)], Take: 10, Skip: 5),
                ManagedTables.RecordStoreStorage, "records.business_records", "Disclosure"),
            "sort-arabic" => (new RecordQuery(Sort: [new RecordSort("title")], Take: 10),
                ManagedTables.RecordStoreStorage, "records.business_records", "Disclosure"),
            "search" => (new RecordQuery(Search: "أحمد"),
                ManagedTables.RecordStoreStorage, "records.business_records", "Disclosure"),
            "managed-filter" => (new RecordQuery(
                    Filters: [new RecordFilter("amount", "gte", "10")], Sort: [new RecordSort("amount", true)], Take: 10),
                ManagedTables.ManagedStorage, "\"app_alpha\".\"Disclosure\"", "Disclosure"),
            _ => (new RecordQuery(Search: "فees"),
                ManagedTables.ManagedStorage, "\"app_alpha\".\"Disclosure\"", "Disclosure"),
        };

        var built = RecordQueryBuilder.Build(fields, readable, query, storage, target, AppA, entity);

        Assert.Null(built.Error);
        Assert.Contains(expected, built.Sql!.Sql);
        if (scenario == "search")
        {
            // Both readable text fields are searched; the hidden one is not.
            Assert.Contains("(data ->> $4)", built.Sql.Sql);
            Assert.Contains("(data -> $5) ->> 'ar'", built.Sql.Sql);
            Assert.DoesNotContain("examinerNotes", built.Sql.Sql);
        }
        if (scenario == "managed-search")
        {
            Assert.Contains("strpos(lower(records.arabic_normalize(\"title_ar\"))", built.Sql.Sql);
            Assert.Contains("strpos(lower(records.arabic_normalize(\"title_en\"))", built.Sql.Sql);
            Assert.DoesNotContain("strpos(lower(records.arabic_normalize(\"amount\"))", built.Sql.Sql);
            Assert.DoesNotContain("arabic_normalize(\"examinerNotes\")", built.Sql.Sql);
        }
    }

    [Theory]
    [InlineData("reason", "like", "fees", "invalid_filter")]
    [InlineData("examinerNotes", "eq", "secret", "unreadable_field")]
    [InlineData("bogus", "eq", "x", "invalid_filter")]
    [InlineData("amount", "eq", "not-a-number", "invalid_filter")]
    public void Query_builder_rejects_invalid_filters(string field, string op, string value,
        string expectedError)
    {
        var fields = DataModelDefinition.Parse(DisclosureModel);
        var built = RecordQueryBuilder.Build(fields, ["amount", "reason"],
            new RecordQuery(Filters: [new RecordFilter(field, op, value)]),
            ManagedTables.RecordStoreStorage, "records.business_records", AppA, "Disclosure");

        Assert.Null(built.Sql);
        Assert.Equal(RecordOutcome.Invalid, built.Error!.Outcome);
        Assert.Equal(expectedError, built.Error.Error);
        Assert.Equal(field, built.Error.ErrorField);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(101, null)]
    [InlineData(50, "examinerNotes")]
    public void Query_builder_rejects_take_and_hidden_sort(int take, string? sortField)
    {
        var fields = DataModelDefinition.Parse(DisclosureModel);
        var query = new RecordQuery(
            Sort: sortField is null ? null : [new RecordSort(sortField)],
            Take: take);
        var built = RecordQueryBuilder.Build(fields, ["amount", "reason"], query,
            ManagedTables.RecordStoreStorage, "records.business_records", AppA, "Disclosure");

        Assert.Null(built.Sql);
        if (sortField is null)
            Assert.Equal("take_out_of_range", built.Error!.Error);
        else
        {
            Assert.Equal("unreadable_field", built.Error!.Error);
            Assert.Equal(sortField, built.Error.ErrorField);
        }
    }

    [Fact]
    public async Task Filter_and_search_on_hidden_column_is_400()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 10, "reason": "visible", "examinerNotes": "topsecret"}""");

        var byFilter = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Filters: [new RecordFilter("examinerNotes", "contains", "secret")]));
        Assert.Equal(RecordOutcome.Invalid, byFilter.Outcome);
        Assert.Equal("unreadable_field", byFilter.Error);
        Assert.Equal("examinerNotes", byFilter.ErrorField);

        var bySort = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Sort: [new RecordSort("examinerNotes")]));
        Assert.Equal(RecordOutcome.Invalid, bySort.Outcome);
        Assert.Equal("unreadable_field", bySort.Error);
        Assert.Equal("examinerNotes", bySort.ErrorField);

        // Search never touches a hidden field: the secret matches nothing, while a readable
        // field still matches.
        var hiddenSearch = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Search: "topsecret"));
        Assert.Equal(RecordOutcome.Ok, hiddenSearch.Outcome);
        Assert.Empty(hiddenSearch.Records!);
        var visibleSearch = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Search: "visible"));
        Assert.Single(visibleSearch.Records!);
    }

    // #504: a Page sends a number or true/false filter value as text; the field type reads it.
    [Theory]
    [InlineData("amount", "gte", "1000", 1)]
    [InlineData("amount", "gt", "-5", 2)]
    [InlineData("price", "eq", "10.5", 1)]
    [InlineData("quantity", "lte", "-5", 1)]
    [InlineData("urgent", "eq", "true", 1)]
    [InlineData("urgent", "eq", "false", 2)]
    public async Task Number_and_boolean_filters_are_read_from_text(string field, string op, string value, int expected)
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1,
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "price", "type": "decimal", "precision": 12, "scale": 2},
              {"name": "quantity", "type": "integer"},
              {"name": "urgent", "type": "boolean"}
            ]}
            """);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "price", "quantity", "urgent"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 1000, "price": "10.50", "quantity": 3, "urgent": true}""");
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 250, "price": "9.00", "quantity": 0, "urgent": false}""");
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": -5, "price": "0.00", "quantity": -5, "urgent": false}""");

        var result = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Filters: [new RecordFilter(field, op, value)]));

        Assert.Equal(RecordOutcome.Ok, result.Outcome);
        Assert.Equal(expected, result.Records!.Count);
    }

    [Fact]
    public async Task Second_entity_queries()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SaveModelAsync(AppA, "Complaint", 1,
            """{"fields": [{"name": "amount", "type": "number"}, {"name": "reason", "type": "string"}]}""");
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "reason"],
            entity: "Complaint", writeFields: ["amount", "reason"]);
        var disclosureId = await SeedRecordForPartnerAsync(AppA, PartnerA, """{"amount": 10, "reason": "d"}""");
        var complaintId = await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 20, "reason": "c"}""", entity: "Complaint");

        var disclosures = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Filters: [new RecordFilter("reason", "eq", "d")]));
        var complaints = await records.QueryAsync(AppA, PartnerA, NoGroups, "Complaint", 1,
            new RecordQuery(Filters: [new RecordFilter("reason", "eq", "c")]));

        Assert.Equal(disclosureId, Assert.Single(disclosures.Records!).Id);
        Assert.Equal(complaintId, Assert.Single(complaints.Records!).Id);
        Assert.Equal(1L, disclosures.Total);
        Assert.Equal(1L, complaints.Total);
    }

    [Fact]
    public async Task Managed_storage_applies_the_same_query_contract()
    {
        await db.ResetDataAsync();
        const string managedModel =
            """
            {"storage": "managed", "fields": [
              {"name": "amount", "type": "number", "required": true},
              {"name": "reason", "type": "string", "required": true},
              {"name": "examinerNotes", "type": "string"}
            ]}
            """;
        await SaveModelAsync(AppA, "Disclosure", 1, managedModel);
        await using (var ddl = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString))
        {
            await ddl.OpenAsync();
            await ManagedTables.CreateAsync(ddl, AppA, "alpha", "Disclosure", 1, managedModel);
        }
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 10, "reason": "fees", "examinerNotes": "secret"}""");
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 30, "reason": "fees", "examinerNotes": "secret"}""");
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 20, "reason": "other", "examinerNotes": "secret"}""");

        var result = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(
                Filters: [new RecordFilter("reason", "eq", "fees")],
                Sort: [new RecordSort("amount", true)],
                Take: 1,
                Skip: 1));

        Assert.Equal(RecordOutcome.Ok, result.Outcome);
        Assert.Equal(2L, result.Total);
        Assert.Equal(10m, Assert.Single(result.Records!).Data["amount"]!.GetValue<decimal>());
        Assert.False(result.Records![0].Data.ContainsKey("examinerNotes"));

        var hidden = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Filters: [new RecordFilter("examinerNotes", "eq", "secret")]));
        Assert.Equal(RecordOutcome.Invalid, hidden.Outcome);
        Assert.Equal("unreadable_field", hidden.Error);
        Assert.Equal("examinerNotes", hidden.ErrorField);

        var invalid = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
            new RecordQuery(Filters: [new RecordFilter("amount", "like", "1")]));
        Assert.Equal(RecordOutcome.Invalid, invalid.Outcome);
        Assert.Equal("invalid_filter", invalid.Error);

        var aggregate = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum", ValueField: "amount"));
        Assert.Equal(60m, Assert.Single(aggregate.Rows!).Value);
    }

    [Fact]
    public async Task Aggregate_counts_all_permitted_rows()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedPartnerAsync(AppA, PartnerB, readFields: ["amount", "reason"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA, """{"amount": 10, "reason": "a"}""");
        await SeedRecordForPartnerAsync(AppA, PartnerA, """{"amount": 30, "reason": "b"}""");
        await SeedRecordForPartnerAsync(AppA, PartnerB, """{"amount": 100, "reason": "a"}""");

        var count = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("count"));
        Assert.Equal(RecordOutcome.Ok, count.Outcome);
        var countRow = Assert.Single(count.Rows!);
        Assert.Null(countRow.Group);
        Assert.Equal(2m, countRow.Value);

        var sum = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum", ValueField: "amount"));
        Assert.Equal(40m, Assert.Single(sum.Rows!).Value);
        var avg = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("avg", ValueField: "amount"));
        Assert.Equal(20m, Assert.Single(avg.Rows!).Value);
        var min = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("min", ValueField: "amount"));
        Assert.Equal(10m, Assert.Single(min.Rows!).Value);
        var max = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("max", ValueField: "amount"));
        Assert.Equal(30m, Assert.Single(max.Rows!).Value);

        var grouped = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("count", GroupBy: "reason"));
        Assert.Equal([("a", 1m), ("b", 1m)],
            grouped.Rows!.Select(row => (row.Group!, row.Value!.Value)).ToArray());

        var filtered = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum", ValueField: "amount",
                Filters: [new RecordFilter("reason", "eq", "a")]));
        Assert.Equal(10m, Assert.Single(filtered.Rows!).Value);

        // #538: the search the Grid shows also decides which rows the totals count.
        var searched = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum", GroupBy: "reason", ValueField: "amount", Search: "B"));
        Assert.Equal([("b", 30m)],
            searched.Rows!.Select(row => (row.Group!, row.Value!.Value)).ToArray());

        // count ignores ValueField, even a hidden one; any other function needs a numeric one.
        var countHiddenValue = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("count", ValueField: "examinerNotes"));
        Assert.Equal(2m, Assert.Single(countHiddenValue.Rows!).Value);
        var invalidFunction = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("median", ValueField: "amount"));
        Assert.Equal(RecordOutcome.Invalid, invalidFunction.Outcome);
        Assert.Equal("invalid_aggregate", invalidFunction.Error);
        var missingValue = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum"));
        Assert.Equal(RecordOutcome.Invalid, missingValue.Outcome);
        Assert.Equal("invalid_aggregate", missingValue.Error);
    }

    [Fact]
    public async Task Aggregate_hidden_field_is_400()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 10, "reason": "ok", "examinerNotes": "secret"}""");

        var hiddenValue = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("sum", ValueField: "examinerNotes"));
        Assert.Equal(RecordOutcome.Invalid, hiddenValue.Outcome);
        Assert.Equal("unreadable_field", hiddenValue.Error);
        Assert.Equal("examinerNotes", hiddenValue.ErrorField);

        var hiddenGroup = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("count", GroupBy: "examinerNotes"));
        Assert.Equal(RecordOutcome.Invalid, hiddenGroup.Outcome);
        Assert.Equal("unreadable_field", hiddenGroup.Error);
        Assert.Equal("examinerNotes", hiddenGroup.ErrorField);

        var hiddenFilter = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
            new RecordAggregate("count", Filters: [new RecordFilter("examinerNotes", "eq", "secret")]));
        Assert.Equal(RecordOutcome.Invalid, hiddenFilter.Outcome);
        Assert.Equal("unreadable_field", hiddenFilter.Error);
        Assert.Equal("examinerNotes", hiddenFilter.ErrorField);
    }

    // #538: a caller who may read no text field finds nothing; dropping the search would show every row.
    [Fact]
    public async Task Search_without_a_readable_text_field_matches_nothing()
    {
        await db.ResetDataAsync();
        await SaveModelAsync(AppA, "Disclosure", 1, DisclosureModel);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["amount"],
            writeFields: ["amount", "reason", "examinerNotes"]);
        await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"amount": 10, "reason": "ok", "examinerNotes": "secret"}""");

        foreach (var search in new[] { "secret", "zzz" })
        {
            var found = await records.QueryAsync(AppA, PartnerA, NoGroups, "Disclosure", 1,
                new RecordQuery(Search: search));
            Assert.Equal(RecordOutcome.Ok, found.Outcome);
            Assert.Empty(found.Records!);
            Assert.Equal(0L, found.Total);
            var count = await records.AggregateAsync(AppA, PartnerA, NoGroups, "Disclosure",
                new RecordAggregate("count", Search: search));
            Assert.Equal(0m, Assert.Single(count.Rows!).Value);
        }
    }

    [Theory]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"Amount"},{"field":"bogus","header":"Bogus"}]}""", "bogus")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"},{"field":"amount","header":"B"}]}""", "defined twice")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}],"sort":[{"field":"examinerNotesX"}]}""", "examinerNotesX")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}],"filters":[{"field":"examinerNotesX","op":"eq","value":"x"}]}""", "examinerNotesX")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}],"filters":[{"field":"amount","op":"like","value":"1"}]}""", "like")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}],"pageSize":0}""", "pageSize")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}],"pageSize":101}""", "pageSize")]
    [InlineData("""{"entity":"Disclosure","columns":[]}""", "at least one column")]
    [InlineData("""{"entity":"Disclosure","columns":[{"field":"amount"}]}""", "header")]
    [InlineData("not json", "JSON")]
    public void Grid_definition_rejects_unknown_field(string content, string expected)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            GridDefinitions.Parse(content, ["amount", "reason", "examinerNotes"]));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Grid_definition_parses_defaults_and_filters()
    {
        var grid = GridDefinitions.Parse(
            """
            {"entity":"Disclosure",
             "columns":[{"field":"amount","header":"المبلغ"},{"field":"reason","header":"السبب"}],
             "sort":[{"field":"amount","descending":true}],
             "filters":[{"field":"reason","op":"eq","value":"fees"}],
             "pageSize":25}
            """, ["amount", "reason", "examinerNotes"]);

        Assert.Equal("Disclosure", grid.Entity);
        Assert.Equal(["amount", "reason"], grid.Columns.Select(column => column.Field));
        Assert.Equal("المبلغ", grid.Columns[0].Header);
        Assert.True(Assert.Single(grid.Sort).Descending);
        Assert.Equal("fees", Assert.Single(grid.Filters!).Value);
        Assert.Equal(25, grid.PageSize);
        var defaults = GridDefinitions.Parse(
            """{"entity":"Disclosure","columns":[{"field":"amount","header":"A"}]}""", ["amount"]);
        Assert.Equal(50, defaults.PageSize);
        Assert.Empty(defaults.Sort);
        Assert.Null(defaults.Filters);
    }

    [Fact]
    public async Task Arabic_search()
    {
        await db.ResetDataAsync();
        const string model =
            """
            {"fields": [
              {"name": "title", "type": "localisedText", "requiredLanguages": "either"},
              {"name": "description", "type": "string"}
            ]}
            """;
        await SaveModelAsync(AppA, "Announcement", 1, model);
        await SeedPartnerAsync(AppA, PartnerA, readFields: ["title", "description"],
            entity: "Announcement", writeFields: ["title", "description"]);
        var ahmed = await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"title": {"ar": "أحمدٌ", "en": "Ahmed"}, "description": "إجراء"}""",
            entity: "Announcement");
        var company = await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"title": {"ar": "شركة"}, "description": "اختبار"}""",
            entity: "Announcement");
        var companyVariant = await SeedRecordForPartnerAsync(AppA, PartnerA,
            """{"title": {"ar": "شركت"}, "description": "آخر"}""",
            entity: "Announcement");

        // Alef forms and diacritics fold: أحمدٌ matches احمد; إجراء matches اجراء.
        var byTitle = await records.QueryAsync(AppA, PartnerA, NoGroups, "Announcement", 1,
            new RecordQuery(Search: "احمد"));
        Assert.Equal(ahmed, Assert.Single(byTitle.Records!).Id);
        var byDescription = await records.QueryAsync(AppA, PartnerA, NoGroups, "Announcement", 1,
            new RecordQuery(Search: "اجراء"));
        Assert.Equal(ahmed, Assert.Single(byDescription.Records!).Id);
        // The English language of a Localised Text field is searchable too.
        var byEnglish = await records.QueryAsync(AppA, PartnerA, NoGroups, "Announcement", 1,
            new RecordQuery(Search: "ahmed"));
        Assert.Equal(ahmed, Assert.Single(byEnglish.Records!).Id);

        // Arabic-normalised sort: ة folds to ه, so شركت sorts before شركة (raw Unicode
        // order would put شركة first).
        var sorted = await records.QueryAsync(AppA, PartnerA, NoGroups, "Announcement", 1,
            new RecordQuery(Sort: [new RecordSort("title")]));
        Assert.Equal([ahmed, companyVariant, company],
            sorted.Records!.Select(record => record.Id).ToArray());
    }

    [Fact]
    public async Task Grid_definition_validates_against_the_release_model()
    {
        await db.ResetDataAsync();
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        await using var provider = services.BuildServiceProvider();
        var applications = provider.GetRequiredService<IApplications>();
        var recordsModule = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync(
            "grid" + Guid.NewGuid().ToString("N")[..10], "Grids"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataModel, "Disclosure",
            DisclosureModel, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Grid, "list",
            """{"entity":"Disclosure","columns":[{"field":"amount","header":"Amount"},{"field":"bogus","header":"Bogus"}]}""", 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        var errors = await DefinitionValidator.ValidateAsync(application.Id, drafts, recordsModule, applications);

        Assert.Contains(errors, error => error.Kind == DefinitionKind.Grid && error.Key == "list"
            && error.Message.Contains("bogus"));
    }
}
