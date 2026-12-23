using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;

// ADR-0057 (#377): a Detail List is an ordered array of Detail Rows inside the header
// Business Record. Records validates every row, assigns _rowId, and enforces sub-field
// permissions on the same revision as the header.
[Collection("Postgres")]
public sealed class DetailListRecordsTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly string[] NoGroups = [];

    private const string InvoiceModel =
        """
        {"fields": [
          {"name": "title", "type": "string"},
          {"name": "lines", "type": "list", "minRows": 1, "maxRows": 3, "fields": [
            {"name": "sku", "type": "string", "required": true, "maxLength": 10},
            {"name": "amount", "type": "decimal", "precision": 12, "scale": 2, "required": true, "min": 0},
            {"name": "note", "type": "string"}
          ]}
        ]}
        """;

    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;

    public DetailListRecordsTests(SharedTablesFixture db)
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

    private async Task SeedWriterAsync(params string[] subFields)
    {
        await access.GrantMembershipAsync(AppA, UserU, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "clerk");
        await access.GrantPermissionAsync(AppA, "clerk", "create", "Invoice");
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Invoice", "title");
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Invoice", "title");
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Invoice", "lines");
        foreach (var sub in subFields)
        {
            await access.GrantPermissionAsync(AppA, "clerk", "write", "Invoice", $"lines.{sub}");
            await access.GrantPermissionAsync(AppA, "clerk", "read", "Invoice", $"lines.{sub}");
        }
        await access.GrantRoleToUserAsync(AppA, "clerk", UserU);
    }

    private async Task SaveInvoiceModelAsync()
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(AppA, UserU, "Invoice", 1, InvoiceModel, scope);
        await scope.Transaction.CommitAsync();
    }

    [Fact]
    public async Task Create_with_3_rows_reads_back_with_rowIds_in_one_revision()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"title":"INV-1","lines":[{"sku":"A","amount":"10.50"},{"sku":"B","amount":20},{"sku":"C","amount":"0.00"}]}""");

        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var read = await records.GetAsync(AppA, UserU, NoGroups, "Invoice", created.Id!.Value);
        Assert.Equal(1, read.Record!.Revision);
        var rows = Assert.IsType<JsonArray>(read.Record.Data["lines"]);
        Assert.Equal(3, rows.Count);
        var ids = rows.Select(row => row!["_rowId"]!.GetValue<string>()).ToArray();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(Guid.TryParse(id, out _)));
        Assert.Equal("10.50", rows[0]!["amount"]!.GetValue<string>());
        Assert.Equal("20", rows[1]!["amount"]!.GetValue<string>());

        var queried = await records.QueryAsync(AppA, UserU, NoGroups, "Invoice", 1, new RecordQuery());
        Assert.Equal(ids, Assert.Single(queried.Records!).Data["lines"]!.AsArray()
            .Select(row => row!["_rowId"]!.GetValue<string>()).ToArray());
    }

    [Theory]
    [InlineData("""{"lines":"not-an-array"}""", "lines")]
    [InlineData("""{"lines":[]}""", "lines")]
    [InlineData("""{"lines":[{"sku":"A","amount":1},{"sku":"B","amount":2},{"sku":"C","amount":3},{"sku":"D","amount":4}]}""", "lines")]
    [InlineData("""{"lines":[{"sku":"A","amount":1},{"sku":"B","amount":"bad"}]}""", "lines[1].amount")]
    [InlineData("""{"lines":[{"sku":"A","amount":1},{"amount":2}]}""", "lines[1].sku")]
    [InlineData("""{"lines":[{"sku":"A","amount":1,"bogus":true}]}""", "lines[0].bogus")]
    [InlineData("""{"lines":[42]}""", "lines[0]")]
    public async Task Invalid_rows_return_400_with_row_path_and_store_nothing(string payload, string path)
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note", "bogus");

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1, payload);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors!, error => error.Field == path);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE application_id = '{AppA}'"));
    }

    [Fact]
    public async Task Empty_list_is_valid_when_minRows_is_omitted()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount");
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(AppA, UserU, "Other", 1,
            """{"fields":[{"name":"lines","type":"list","maxRows":5,"fields":[{"name":"sku","type":"string"}]}]}""", scope);
        await scope.Transaction.CommitAsync();
        await access.GrantPermissionAsync(AppA, "clerk", "create", "Other");
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Other", "lines");

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Other", 1, """{"lines":[]}""");

        Assert.Equal(RecordOutcome.Ok, created.Outcome);
    }

    [Fact]
    public async Task Forged_rowId_is_rejected_on_create_and_update()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount");
        var forged = Guid.NewGuid().ToString();

        var onCreate = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            $$"""{"lines":[{"_rowId":"{{forged}}","sku":"A","amount":1}]}""");
        Assert.Equal(RecordOutcome.Invalid, onCreate.Outcome);
        Assert.Contains(onCreate.Errors!, error => error.Field == "lines[0]._rowId");

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":1}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        var onUpdate = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", created.Id!.Value, 1,
            $$"""{"lines":[{"_rowId":"{{forged}}","sku":"A","amount":2}]}""", dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Invalid, onUpdate.Outcome);
        Assert.Contains(onUpdate.Errors!, error => error.Field == "lines[0]._rowId");

        var malformedRow = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", created.Id.Value, 1,
            """{"lines":[42]}""", dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Invalid, malformedRow.Outcome);
        Assert.Contains(malformedRow.Errors!, error => error.Field == "lines[0]");

        var malformedList = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", created.Id.Value, 1,
            """{"lines":"bad"}""", dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Invalid, malformedList.Outcome);
        Assert.Contains(malformedList.Errors!, error => error.Field == "lines");
    }

    [Fact]
    public async Task Update_keeps_existing_rowIds_and_assigns_new_ones()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":1},{"sku":"B","amount":2}]}""");
        var before = await records.GetAsync(AppA, UserU, NoGroups, "Invoice", created.Id!.Value);
        var oldIds = before.Record!.Data["lines"]!.AsArray().Select(r => r!["_rowId"]!.GetValue<string>()).ToArray();

        var updated = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", created.Id.Value, 1,
            $$"""{"lines":[{"_rowId":"{{oldIds[1]}}","sku":"B","amount":5},{"sku":"C","amount":3}]}""", dataModelVersion: 1);

        Assert.Equal(RecordOutcome.Ok, updated.Outcome);
        var rows = updated.Record!.Data["lines"]!.AsArray();
        Assert.Equal(oldIds[1], rows[0]!["_rowId"]!.GetValue<string>());
        var newId = rows[1]!["_rowId"]!.GetValue<string>();
        Assert.True(Guid.TryParse(newId, out _));
        Assert.DoesNotContain(newId, oldIds);
        Assert.Equal(2, updated.Record.Revision);
    }

    [Fact]
    public async Task Unreadable_sub_field_is_stripped_from_every_row()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":1,"note":"internal"},{"sku":"B","amount":2,"note":"secret"}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        var partner = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        await access.GrantMembershipAsync(AppA, partner, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "partner");
        await access.GrantPermissionAsync(AppA, "partner", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "partner", "read", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "partner", "read", "Invoice", "lines.sku");
        await access.GrantRoleToUserAsync(AppA, "partner", partner);

        var read = await records.GetAsync(AppA, partner, NoGroups, "Invoice", created.Id!.Value);
        var readRows = read.Record!.Data["lines"]!.AsArray();
        Assert.All(readRows, row =>
        {
            Assert.True(row!.AsObject().ContainsKey("_rowId"));
            Assert.True(row.AsObject().ContainsKey("sku"));
            Assert.False(row.AsObject().ContainsKey("amount"));
            Assert.False(row.AsObject().ContainsKey("note"));
        });

        var queried = await records.QueryAsync(AppA, partner, NoGroups, "Invoice", 1, new RecordQuery());
        Assert.All(Assert.Single(queried.Records!).Data["lines"]!.AsArray(), row =>
        {
            Assert.True(row!.AsObject().ContainsKey("sku"));
            Assert.False(row.AsObject().ContainsKey("amount"));
        });

        // Without read on the list itself, the whole list is hidden.
        var hidden = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await access.GrantMembershipAsync(AppA, hidden, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "no-list");
        await access.GrantPermissionAsync(AppA, "no-list", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "no-list", "read", "Invoice", "lines.sku");
        await access.GrantRoleToUserAsync(AppA, "no-list", hidden);
        var noList = await records.GetAsync(AppA, hidden, NoGroups, "Invoice", created.Id.Value);
        Assert.False(noList.Record!.Data.ContainsKey("lines"));
    }

    [Fact]
    public async Task Changed_unwritable_sub_field_is_denied_naming_list_and_sub()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":"10.00","note":"keep"}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var rowId = created.Id!.Value;
        var storedRowId = (await records.GetAsync(AppA, UserU, NoGroups, "Invoice", rowId))
            .Record!.Data["lines"]![0]!["_rowId"]!.GetValue<string>();

        // A role with write on the list and sku, but not on note.
        var limited = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        await access.GrantMembershipAsync(AppA, limited, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "line-editor");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "line-editor", "write", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "line-editor", "write", "Invoice", "lines.sku");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice", "lines.sku");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice", "lines.amount");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice", "lines.note");
        await access.GrantRoleToUserAsync(AppA, "line-editor", limited);

        // Resending an unchanged readable note alongside a changed sku is not a write to note.
        var unchanged = await records.UpdateAsync(AppA, limited, NoGroups, "Invoice", rowId, 1,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"B","amount":"10.00","note":"keep"}]}""",
            dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Ok, unchanged.Outcome);

        // Changing note without write on lines.note is denied naming lines.note.
        var changedNote = await records.UpdateAsync(AppA, limited, NoGroups, "Invoice", rowId, 2,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"B","amount":"10.00","note":"changed"}]}""",
            dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Denied, changedNote.Outcome);
        Assert.Equal(["lines.note"], changedNote.UnwritableFields);

        // Without write on the list itself, editing a writable sub-field is still denied.
        var listless = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        await access.GrantMembershipAsync(AppA, listless, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "sub-only");
        await access.GrantPermissionAsync(AppA, "sub-only", "write", "Invoice", "lines.sku");
        await access.GrantRoleToUserAsync(AppA, "sub-only", listless);
        var noList = await records.UpdateAsync(AppA, listless, NoGroups, "Invoice", rowId, 2,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"C","amount":"10.00","note":"keep"}]}""",
            dataModelVersion: 1);
        Assert.Equal(RecordOutcome.Denied, noList.Outcome);
        Assert.Equal(["lines"], noList.UnwritableFields);
    }

    [Fact]
    public async Task Right_and_wrong_guesses_for_unreadable_sub_field_are_denied_alike()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":"10.00","note":"secret"}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var recordId = created.Id!.Value;
        var storedRowId = await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'->0->>'_rowId' FROM records.business_records WHERE id = '{recordId}'");

        var limited = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        await access.GrantMembershipAsync(AppA, limited, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "guess-editor");
        await access.GrantPermissionAsync(AppA, "guess-editor", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "guess-editor", "read", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "guess-editor", "read", "Invoice", "lines.sku");
        await access.GrantPermissionAsync(AppA, "guess-editor", "write", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "guess-editor", "write", "Invoice", "lines.sku");
        await access.GrantRoleToUserAsync(AppA, "guess-editor", limited);

        foreach (var guess in new[] { "secret", "wrong" })
        {
            var denied = await records.UpdateAsync(AppA, limited, NoGroups, "Invoice", recordId, 1,
                $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"B","note":"{{guess}}"}]}""",
                dataModelVersion: 1);
            Assert.Equal(RecordOutcome.Denied, denied.Outcome);
            Assert.Equal(["lines.note"], denied.UnwritableFields);
        }
    }

    [Fact]
    public async Task Explicit_null_sub_field_is_stored_as_null_and_an_absent_one_keeps_it()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"A","amount":"10.00","note":"keep"}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var recordId = created.Id!.Value;
        var storedRowId = await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'->0->>'_rowId' FROM records.business_records WHERE id = '{recordId}'");

        var cleared = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", recordId, 1,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"A","amount":"10.00","note":null}]}""", 1);
        Assert.Equal(RecordOutcome.Ok, cleared.Outcome);
        Assert.Equal("null", await db.AdminQuerySingleAsync<string>(
            $"SELECT jsonb_typeof(data->'lines'->0->'note') FROM records.business_records WHERE id = '{recordId}'"));

        var omitted = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", recordId, 2,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"B","amount":"10.00"}]}""", 1);
        Assert.Equal(RecordOutcome.Ok, omitted.Outcome);
        Assert.Equal("null", await db.AdminQuerySingleAsync<string>(
            $"SELECT jsonb_typeof(data->'lines'->0->'note') FROM records.business_records WHERE id = '{recordId}'"));
    }

    [Fact]
    public async Task Update_keeps_absent_sub_fields_and_checks_an_explicit_null()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        const string form = """
            {"entity":"Invoice","components":[{"type":"datagrid","key":"lines","components":[
              {"type":"textfield","key":"sku","validate":{"required":true}},
              {"type":"number","key":"amount"},
              {"type":"textfield","key":"note","validate":{"required":true}}
            ]}]}
            """;
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"title":"INV-1","lines":[{"sku":"A","amount":"10.00","note":"keep"}]}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var recordId = created.Id!.Value;
        var storedRowId = await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'->0->>'_rowId' FROM records.business_records WHERE id = '{recordId}'");

        // A second role may write the list and its sku/amount cells but cannot read or write
        // lines.note, so its save omits note; the stored value survives and the Form's
        // required note still validates on the completed row.
        var limited = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        await access.GrantMembershipAsync(AppA, limited, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "line-editor");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice");
        await access.GrantPermissionAsync(AppA, "line-editor", "read", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "line-editor", "write", "Invoice", "lines");
        await access.GrantPermissionAsync(AppA, "line-editor", "write", "Invoice", "lines.sku");
        await access.GrantPermissionAsync(AppA, "line-editor", "write", "Invoice", "lines.amount");
        await access.GrantRoleToUserAsync(AppA, "line-editor", limited);

        var updated = await records.UpdateAsync(AppA, limited, NoGroups, "Invoice", recordId, 1,
            $$"""
            {"lines":[{"_rowId":"{{storedRowId}}","sku":"B","amount":"20.00"}]}
            """, 1, formContent: form);
        Assert.True(updated.Outcome == RecordOutcome.Ok,
            $"Expected Ok, got {updated.Outcome}: {string.Join(",", updated.UnwritableFields ?? [])} / {string.Join(",", (updated.Errors ?? []).Select(e => e.Field + ":" + e.Message))}");
        var stored = await db.AdminQuerySingleAsync<string>(
            $"SELECT data::text FROM records.business_records WHERE id = '{recordId}'");
        Assert.Contains("\"note\": \"keep\"", stored);
        Assert.Contains("\"sku\": \"B\"", stored);

        // An explicit null is a write, not an absent cell: it is checked against lines.note.
        var cleared = await records.UpdateAsync(AppA, limited, NoGroups, "Invoice", recordId, 2,
            $$"""
            {"lines":[{"_rowId":"{{storedRowId}}","sku":"B","amount":"20.00","note":null}]}
            """, 1);
        Assert.Equal(RecordOutcome.Denied, cleared.Outcome);
        Assert.Equal(["lines.note"], cleared.UnwritableFields);
    }

    [Fact]
    public async Task Day_cells_are_canonicalised_per_row_through_a_form()
    {
        await db.ResetDataAsync();
        await using (var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal))
        {
            await records.SaveDataModelVersionAsync(AppA, UserU, "InvoiceDay", 1,
                """{"fields":[{"name":"lines","type":"list","maxRows":5,"fields":[{"name":"due","type":"date"}]}]}""",
                scope);
            await scope.Transaction.CommitAsync();
        }
        await access.GrantMembershipAsync(AppA, UserU, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "day-writer");
        await access.GrantPermissionAsync(AppA, "day-writer", "create", "InvoiceDay");
        await access.GrantPermissionAsync(AppA, "day-writer", "write", "InvoiceDay", "lines");
        await access.GrantPermissionAsync(AppA, "day-writer", "write", "InvoiceDay", "lines.due");
        await access.GrantPermissionAsync(AppA, "day-writer", "read", "InvoiceDay", "lines");
        await access.GrantPermissionAsync(AppA, "day-writer", "read", "InvoiceDay", "lines.due");
        await access.GrantRoleToUserAsync(AppA, "day-writer", UserU);
        const string form = """
            {"entity":"InvoiceDay","components":[{"type":"datagrid","key":"lines","components":[
              {"type":"day","key":"due","dayFirst":true}
            ]}]}
            """;

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "InvoiceDay", 1,
            """{"lines":[{"due":"14/12/2026"},{"due":"15/12/2026"}]}""", formContent: form);

        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var stored = await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'::text FROM records.business_records WHERE id = '{created.Id}'");
        Assert.Contains("\"due\": \"2026-12-14\"", stored);
        Assert.Contains("\"due\": \"2026-12-15\"", stored);
    }

    [Fact]
    public async Task Form_rule_hidden_cell_is_dropped_per_row_on_create()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku","validate":{"required":true}},
                {"type":"number","key":"amount"},
                {"type":"textfield","key":"note"}
              ]}
            ],"rules":[
              {"key":"show-kept-note","kind":"visibility","target":"lines.note",
               "expression":{"op":"eq","args":[{"field":"lines.sku"},{"lit":{"t":"string","v":"keep"}}]},
               "tests":[{"name":"keep","data":{"lines.sku":{"t":"string","v":"keep"}},
                         "expect":{"value":{"t":"bool","v":true}}}]}
            ]}
            """;
        Assert.Empty(FormRules.Validate(form));

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"free","amount":"10.00","note":"secret"},{"sku":"keep","amount":"20.00","note":"kept"}]}""",
            formContent: form);

        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var rows = JsonNode.Parse(await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'::text FROM records.business_records WHERE id = '{created.Id}'"))!.AsArray();
        Assert.False(rows[0]!.AsObject().ContainsKey("note"));
        Assert.Equal("kept", rows[1]!["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task Form_rule_hidden_cell_keeps_its_stored_value_on_update()
    {
        await db.ResetDataAsync();
        await SaveInvoiceModelAsync();
        await SeedWriterAsync("sku", "amount", "note");
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku","validate":{"required":true}},
                {"type":"number","key":"amount"},
                {"type":"textfield","key":"note"}
              ]}
            ],"rules":[
              {"key":"show-kept-note","kind":"visibility","target":"lines.note",
               "expression":{"op":"eq","args":[{"field":"lines.sku"},{"lit":{"t":"string","v":"keep"}}]},
               "tests":[{"name":"keep","data":{"lines.sku":{"t":"string","v":"keep"}},
                         "expect":{"value":{"t":"bool","v":true}}}]}
            ]}
            """;
        Assert.Empty(FormRules.Validate(form));

        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Invoice", 1,
            """{"lines":[{"sku":"keep","amount":"10.00","note":"stored"}]}""", formContent: form);
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var recordId = created.Id!.Value;
        var storedRowId = await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'->0->>'_rowId' FROM records.business_records WHERE id = '{recordId}'");

        var updated = await records.UpdateAsync(AppA, UserU, NoGroups, "Invoice", recordId, 1,
            $$"""{"lines":[{"_rowId":"{{storedRowId}}","sku":"free","amount":"10.00","note":null}]}""",
            1, formContent: form);

        Assert.True(updated.Outcome == RecordOutcome.Ok,
            $"Expected Ok, got {updated.Outcome}: {string.Join(",", (updated.Errors ?? []).Select(e => e.Field + ":" + e.Message))}");
        Assert.Equal("stored", await db.AdminQuerySingleAsync<string>(
            $"SELECT data->'lines'->0->>'note' FROM records.business_records WHERE id = '{recordId}'"));
    }
}
