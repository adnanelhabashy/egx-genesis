using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using EgxGenesis.Rules;
using Microsoft.Extensions.DependencyInjection;

// ADR-0057 (#380): Rules compute over Detail Rows. Records tags a Detail List as a list of
// row objects, and a Form's calculation Rule re-computes the header value on save.
public class RuleAggregateMappingTests
{
    [Fact]
    public void Per_row_visibility_drops_the_hidden_cell_and_required_uses_the_row_path()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku"},
                {"type":"number","key":"amount"}
              ]}
            ],"rules":[
              {"key":"visible-paid","kind":"visibility","target":"lines.amount",
               "expression":{"op":"eq","args":[{"field":"lines.sku"},{"lit":{"t":"string","v":"paid"}}]},
               "tests":[{"name":"paid","data":{"lines.sku":{"t":"string","v":"paid"}},
                         "expect":{"value":{"t":"bool","v":true}}}]},
              {"key":"require-paid","kind":"required","target":"lines.amount",
               "expression":{"op":"eq","args":[{"field":"lines.sku"},{"lit":{"t":"string","v":"paid"}}]},
               "tests":[{"name":"paid","data":{"lines.sku":{"t":"string","v":"paid"}},
                         "expect":{"value":{"t":"bool","v":true}}}]}
            ]}
            """;
        Assert.Empty(FormRules.Validate(form));

        var hidden = FormRules.Apply(form, JsonNode.Parse(
            """{"lines":[{"sku":"paid","amount":10},{"sku":"free","amount":20}]}""")!.AsObject());
        Assert.Empty(hidden.Errors);
        var rows = hidden.Data["lines"]!.AsArray();
        Assert.Equal(10, rows[0]!["amount"]!.GetValue<int>());
        Assert.False(rows[1]!.AsObject().ContainsKey("amount"));

        var missing = FormRules.Apply(form, JsonNode.Parse(
            """{"lines":[{"sku":"paid","amount":10},{"sku":"paid"},{"sku":"free","amount":20}]}""")!.AsObject());
        var error = Assert.Single(missing.Errors);
        Assert.Equal("lines[1].amount", error.Field);
        Assert.Equal("Required.", error.Message);
    }

    [Fact]
    public void Per_row_rules_keep_header_aggregates_working()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku"},
                {"type":"number","key":"amount"}
              ]},
              {"type":"number","key":"total"}
            ],"rules":[
              {"key":"visible-paid","kind":"visibility","target":"lines.amount",
               "expression":{"op":"eq","args":[{"field":"lines.sku"},{"lit":{"t":"string","v":"paid"}}]},
               "tests":[{"name":"paid","data":{"lines.sku":{"t":"string","v":"paid"}},
                         "expect":{"value":{"t":"bool","v":true}}}]},
              {"key":"total","kind":"calculation","target":"total",
               "expression":{"op":"sum","args":[{"field":"lines.amount"}]},
               "tests":[{"name":"rows","data":{"lines.amount":{"t":"list","v":[]}},
                         "expect":{"value":{"t":"decimal","v":"0"}}}]}
            ]}
            """;
        Assert.Empty(FormRules.Validate(form));

        var result = FormRules.Apply(form, JsonNode.Parse(
            """{"lines":[{"sku":"paid","amount":"10.25"},{"sku":"free","amount":"20.25"}],"total":"99"}""")!.AsObject());

        Assert.Empty(result.Errors);
        Assert.Equal(10.25m, result.Data["total"]!.GetValue<decimal>());
    }

    [Fact]
    public void Calculations_may_not_target_a_grid_child()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"number","key":"amount"}
              ]}
            ],"rules":[
              {"key":"line-amount","kind":"calculation","target":"lines.amount",
               "expression":{"op":"add","args":[{"field":"lines.amount"},{"lit":{"t":"decimal","v":"1"}}]},
               "tests":[{"name":"x","data":{"lines.amount":{"t":"decimal","v":"1"}},
                         "expect":{"value":{"t":"decimal","v":"2"}}}]}
            ]}
            """;

        Assert.Contains(FormRules.Validate(form),
            error => error.Contains("must be a header field, not a datagrid child"));
    }

    [Fact]
    public void Detail_list_maps_to_row_objects_and_projects_subfields()
    {
        var field = new DataModelField("lines", "list", false, null, null, null, null, null,
            MinRows: 0, MaxRows: 5,
            Fields:
            [
                new DataModelField("amount", "decimal", false, null, null, null, null, null,
                    Precision: 12, Scale: 2),
                new DataModelField("flagged", "boolean", false, null, null, null, null, null),
            ]);
        var stored = JsonNode.Parse("""
            [{"_rowId":"6a1f4a4a-1111-4a4a-8a4a-000000000001","amount":"10.25","flagged":true},
             {"_rowId":"6a1f4a4a-1111-4a4a-8a4a-000000000002","amount":"20.25"},
             {"_rowId":"6a1f4a4a-1111-4a4a-8a4a-000000000003","amount":"5.00","flagged":false}]
            """);

        var tagged = RecordRuleValues.ToTagged(field, stored)!;

        Assert.Equal("list", tagged["t"]!.GetValue<string>());
        var first = tagged["v"]![0]!;
        Assert.Equal("row", first["t"]!.GetValue<string>());
        Assert.Equal("decimal", first["v"]!["amount"]!["t"]!.GetValue<string>());
        var data = new JsonObject { ["lines"] = tagged };

        var sum = RuleEvaluator.Evaluate(
            JsonNode.Parse("""{"op":"sum","args":[{"field":"lines.amount"}]}""")!, data);
        Assert.True(sum.Ok, sum.Message);
        Assert.Equal("""{"t":"decimal","v":"35.5"}""", RuleValues.Canonical(sum.Value!));

        var count = RuleEvaluator.Evaluate(
            JsonNode.Parse("""{"op":"count","args":[{"field":"lines"}]}""")!, data);
        Assert.Equal("""{"t":"decimal","v":"3"}""", RuleValues.Canonical(count.Value!));

        var any = RuleEvaluator.Evaluate(
            JsonNode.Parse("""{"op":"any","args":[{"field":"lines"},{"lit":{"t":"string","v":"flagged"}}]}""")!, data);
        Assert.Equal("""{"t":"bool","v":true}""", RuleValues.Canonical(any.Value!));

        var all = RuleEvaluator.Evaluate(
            JsonNode.Parse("""{"op":"all","args":[{"field":"lines"},{"lit":{"t":"string","v":"flagged"}}]}""")!, data);
        Assert.Equal("""{"t":"bool","v":false}""", RuleValues.Canonical(all.Value!));
    }

    // The JSON the Studio's Rule editor writes for a total over rows (#540).
    private const string TotalForm = """
        {
          "display": "form",
          "components": [
            {"type": "datagrid", "key": "lines", "components": [
              {"type": "textfield", "key": "item"},
              {"type": "number", "key": "amount"}
            ]},
            {"type": "number", "key": "total"}
          ],
          "rules": [{
            "key": "total", "kind": "calculation", "target": "total",
            "expression": {"op": "if", "args": [
              {"op": "is_null", "args": [{"field": "lines"}]},
              {"lit": {"t": "decimal", "v": "0"}},
              {"op": "sum", "args": [{"field": "lines.amount"}]}
            ]},
            "tests": [
              {"name": "rows", "data": {"lines": {"t": "list", "v": [
                {"t": "row", "v": {"item": {"t": "string", "v": "a"}, "amount": {"t": "decimal", "v": "10.5"}}},
                {"t": "row", "v": {}},
                {"t": "row", "v": {"amount": {"t": "decimal", "v": "2"}}}
              ]}}, "expect": {"value": {"t": "decimal", "v": "12.5"}}},
              {"name": "blank", "data": {}, "expect": {"value": {"t": "decimal", "v": "0"}}}
            ]
          }]
        }
        """;

    [Fact]
    public void Publish_re_runs_test_cases_that_hold_rows()
    {
        Assert.Empty(FormRules.Validate(TotalForm));

        var stale = TotalForm.Replace("\"12.5\"", "\"13\"");
        Assert.Contains(FormRules.Validate(stale), error => error.Contains("evaluator disagreement") && error.Contains("rows"));
    }

    [Fact]
    public void A_total_over_rows_is_recomputed_and_an_unfilled_list_totals_zero()
    {
        var filled = FormRules.Apply(TotalForm, (JsonObject)JsonNode.Parse(
            """{"lines": [{"item": "a", "amount": 10.5}, {"item": "b", "amount": 2}], "total": 999}""")!);
        Assert.Empty(filled.Errors);
        Assert.Equal(12.5m, filled.Data["total"]!.GetValue<decimal>());

        var unfilled = FormRules.Apply(TotalForm, new JsonObject());
        Assert.Empty(unfilled.Errors);
        Assert.Equal(0m, unfilled.Data["total"]!.GetValue<decimal>());
    }

    [Fact]
    public void Publish_refuses_a_total_over_a_column_that_is_gone()
    {
        var renamed = TotalForm.Replace("{\"type\": \"number\", \"key\": \"amount\"}", "{\"type\": \"number\", \"key\": \"price\"}");

        Assert.Equal("rule \"total\": \"amount\" is not a column of \"lines\" on this Form",
            Assert.Single(FormRules.Validate(renamed)));
        // A live Release is not affected: submissions keep working.
        Assert.Empty(FormRules.Apply(renamed, new JsonObject()).Errors);
    }
}

[Collection("Postgres")]
public sealed class RuleAggregateSaveTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("38383838-0000-0000-0000-000000000001");
    private static readonly Guid User = Guid.Parse("38383838-0000-0000-0000-0000000000a0");
    private static readonly string[] NoGroups = [];

    private const string InvoiceModel =
        """
        {"fields":[
          {"name":"title","type":"string"},
          {"name":"lines","type":"list","minRows":1,"maxRows":10,"fields":[
            {"name":"sku","type":"string","required":true},
            {"name":"amount","type":"decimal","precision":12,"scale":2,"required":true}
          ]},
          {"name":"total","type":"decimal","precision":12,"scale":2}
        ]}
        """;

    private const string Form =
        """
        {
          "entity": "Invoice",
          "components": [
            {"type": "datagrid", "key": "lines", "components": [
              {"type": "textfield", "key": "sku"},
              {"type": "number", "key": "amount"}
            ]},
            {"type": "number", "key": "total"}
          ],
          "rules": [
            {"key": "total", "kind": "calculation", "target": "total",
             "expression": {"op": "sum", "args": [{"field": "lines.amount"}]},
             "tests": [{"name": "3 rows", "data": {"lines": {"t": "list", "v": [
               {"t": "row", "v": {"amount": {"t": "decimal", "v": "10.25"}}},
               {"t": "row", "v": {"amount": {"t": "decimal", "v": "20.25"}}},
               {"t": "row", "v": {"amount": {"t": "decimal", "v": "5.00"}}}
             ]}}, "expect": {"value": {"t": "decimal", "v": "35.5"}}}]}
          ]
        }
        """;

    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;

    public RuleAggregateSaveTests(SharedTablesFixture db)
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

    [Fact]
    public async Task Computed_header_total_is_recomputed_from_rows_on_create_and_update()
    {
        await db.ResetDataAsync();
        Assert.Empty(FormRules.Validate(Form));
        await using (var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", App, null, PartnerScope.Internal))
        {
            await records.SaveDataModelVersionAsync(App, User, "Invoice", 1, InvoiceModel, scope);
            await scope.Transaction.CommitAsync();
        }
        await access.GrantMembershipAsync(App, User, creator: false, reviewer: false);
        await access.DefineRoleAsync(App, "clerk");
        await access.GrantPermissionAsync(App, "clerk", "create", "Invoice");
        await access.GrantPermissionAsync(App, "clerk", "read", "Invoice");
        foreach (var field in new[] { "title", "lines", "lines.sku", "lines.amount", "total" })
        {
            await access.GrantPermissionAsync(App, "clerk", "write", "Invoice", field);
            await access.GrantPermissionAsync(App, "clerk", "read", "Invoice", field);
        }
        await access.GrantRoleToUserAsync(App, "clerk", User);

        var created = await records.CreateAsync(App, User, NoGroups, "Invoice", 1,
            """
            {"title":"INV-1","lines":[{"sku":"A","amount":"10.25"},{"sku":"B","amount":"20.25"},{"sku":"C","amount":"5.00"}],"total":"999"}
            """, formContent: Form);

        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var read = await records.GetAsync(App, User, NoGroups, "Invoice", created.Id!.Value);
        Assert.Equal("35.5", read.Record!.Data["total"]!.GetValue<string>());

        var updated = await records.UpdateAsync(App, User, NoGroups, "Invoice", created.Id.Value, 1,
            """{"title":"INV-1","lines":[{"sku":"A","amount":"1.5"},{"sku":"B","amount":"2.5"}],"total":"1"}""",
            1, formContent: Form);

        Assert.Equal(RecordOutcome.Ok, updated.Outcome);
        var after = await records.GetAsync(App, User, NoGroups, "Invoice", created.Id.Value);
        Assert.Equal("4", after.Record!.Data["total"]!.GetValue<string>());
    }
}
