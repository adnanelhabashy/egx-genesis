using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class FormValidationSubmissionTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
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
    private readonly IApplications applications;

    public FormValidationSubmissionTests(SharedTablesFixture db)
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
        // Publish materialises RolePermissions as egx_access inside the egx_app transaction (ADR-0053).
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        var provider = services.BuildServiceProvider();
        records = provider.GetRequiredService<IRecords>();
        applications = provider.GetRequiredService<IApplications>();
    }

    // #211: Release Publish writes each pinned Data Model at its Definition version.
    private async Task SaveModelAsync(string entity, int version, string definition)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(AppA, UserU, entity, version, definition, scope);
        await scope.Transaction.CommitAsync();
    }

    private async Task SeedClerkAsync(Guid app, Guid user)
    {
        await access.GrantMembershipAsync(app, user, creator: false, reviewer: false);
        await access.DefineRoleAsync(app, "clerk");
        await access.GrantPermissionAsync(app, "clerk", "create", "Disclosure");
        foreach (var field in new[] { "amount", "reason", "copies", "urgent" })
            await access.GrantPermissionAsync(app, "clerk", "write", "Disclosure", field);
        await access.GrantRoleToUserAsync(app, "clerk", user);
    }

    [Fact]
    public async Task Submission_validator_keys_errors_by_component()
    {
        const string form = """
            {"display":"form","entity":"Disclosure","components":[
              {"type":"columns","key":"layout","columns":[{"components":[
                {"type":"textfield","key":"reason","validate":{"required":true,"maxLength":3}}
              ]}]},
              {"type":"panel","key":"details","components":[
                {"type":"email","key":"contact","validate":{"required":false}},
                {"type":"textfield","key":"missing","validate":{"required":true}},
                {"type":"textfield","validate":{"required":true}}
              ]},
              {"type":"button","key":"submit","action":"submit","validate":{"required":true}}
            ]}
            """;
        var data = new JsonObject
        {
            ["reason"] = "abcd",
            ["contact"] = "not-an-email",
        };

        var errors = FormioValidation.ValidateSubmission(form, data);

        Assert.Equal(
        [
            ("reason", "maxLength"),
            ("contact", "invalid_email"),
            ("missing", "required"),
        ], errors.Select(error => (error.Key, error.Rule)));
    }

    [Fact]
    public void Builder_saved_empty_settings_are_unset_and_maxLength_still_applies()
    {
        // What the Studio's Form.io builder saves after setting Title's Maximum Length
        // to 3: unset numeric settings are empty strings, not absent (#70).
        const string form = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title",
               "validate":{"required":true,"maxLength":3,"minLength":"","pattern":"","custom":""}}
            ]}
            """;

        var tooLong = FormioValidation.ValidateSubmission(form, new JsonObject { ["title"] = "Gift" });
        var atLimit = FormioValidation.ValidateSubmission(form, new JsonObject { ["title"] = "Gif" });

        Assert.Equal([("title", "maxLength")], tooLong.Select(error => (error.Key, error.Rule)));
        Assert.Empty(atLimit);
    }

    [Fact]
    public void Builder_saved_string_limit_is_still_enforced()
    {
        const string form = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title","validate":{"maxLength":"3"}}
            ]}
            """;

        var tooLong = FormioValidation.ValidateSubmission(form, new JsonObject { ["title"] = "Gift" });
        var atLimit = FormioValidation.ValidateSubmission(form, new JsonObject { ["title"] = "Gif" });

        Assert.Equal(["maxLength"], tooLong.Select(error => error.Rule));
        Assert.Empty(atLimit);
    }

    [Fact]
    public void Builder_saved_empty_required_is_not_required()
    {
        const string empty = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title","validate":{"required":"","minLength":""}}
            ]}
            """;
        const string required = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title","validate":{"required":"true"}}
            ]}
            """;

        Assert.Empty(FormioValidation.ValidateSubmission(empty, new JsonObject()));
        Assert.Equal(["required"], FormioValidation.ValidateSubmission(required, new JsonObject())
            .Select(error => error.Rule));
    }

    [Fact]
    public async Task Crafted_request_skips_no_form_rule()
    {
        await db.ResetDataAsync();
        await SeedClerkAsync(AppA, UserU);
        await SaveModelAsync("Disclosure", 1, DisclosureModel);
        const string form = """{"entity":"Disclosure","components":[{"type":"textfield","key":"reason","validate":{"maxLength":3}}]}""";

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "abcd"}""", formContent: form);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        var error = Assert.Single(result.Errors!);
        Assert.Equal(("reason", "maxLength"), (error.Field, error.Message));
    }

    [Fact]
    public async Task Button_values_are_not_record_data_on_create_and_update()
    {
        await db.ResetDataAsync();
        await SeedClerkAsync(AppA, UserU);
        await SaveModelAsync("Disclosure", 1, DisclosureModel);
        const string form = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"reason"},
              {"type":"button","key":"submit","action":"submit"}
            ]}
            """;

        // The Studio's Form.io builder adds this button, and Form.io submits its value.
        var created = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "ok", "submit": true}""", formContent: form);
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        var id = created.Id!.Value;
        Assert.DoesNotContain("submit", await StoredDataAsync(id));

        var updated = await records.UpdateAsync(AppA, UserU, NoGroups, "Disclosure", id, 1,
            """{"reason": "ok again", "submit": false}""", 1, formContent: form);
        Assert.Equal(RecordOutcome.Ok, updated.Outcome);
        var stored = await StoredDataAsync(id);
        Assert.DoesNotContain("submit", stored);
        Assert.Contains("\"reason\": \"ok again\"", stored);
    }

    [Fact]
    public async Task Unknown_key_is_still_refused_through_a_form_with_a_button()
    {
        await db.ResetDataAsync();
        await SeedClerkAsync(AppA, UserU);
        await SaveModelAsync("Disclosure", 1, DisclosureModel);
        const string form = """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"reason"},
              {"type":"button","key":"submit","action":"submit"}
            ]}
            """;

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "ok", "submit": true, "bogus": 1}""", formContent: form);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        var error = Assert.Single(result.Errors!);
        Assert.Equal(("bogus", "Unknown field."), (error.Field, error.Message));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE application_id = '{AppA}'"));
    }

    private Task<string> StoredDataAsync(Guid id) => db.AdminQuerySingleAsync<string>(
        $"SELECT data::text FROM records.business_records WHERE id = '{id}'");

    [Fact]
    public async Task Crafted_request_without_create_permission_is_denied_before_form_validation()
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Disclosure", 1, DisclosureModel);
        await access.GrantMembershipAsync(AppA, UserU, creator: false, reviewer: false);
        const string form = """{"entity":"Disclosure","components":[{"type":"textfield","key":"reason","validate":{"maxLength":3}}]}""";

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1,
            """{"amount": 5, "reason": "abcd"}""", formContent: form);

        Assert.Equal(RecordOutcome.Denied, result.Outcome);
        Assert.Null(result.Errors);
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE application_id = '{AppA}'"));
    }

    [Theory]
    [InlineData(
        """{"name":"reason","type":"string","required":true}""",
        """{"type":"textfield","key":"reason","validate":{"required":false}}""",
        """component "reason": required false is looser than Entity "Disclosure" field "reason" required true""")]
    [InlineData(
        """{"name":"reason","type":"string","minLength":3}""",
        """{"type":"textfield","key":"reason","validate":{"minLength":2}}""",
        """component "reason": minLength 2 is looser than Entity "Disclosure" field "reason" minLength 3""")]
    [InlineData(
        """{"name":"reason","type":"string","maxLength":10}""",
        """{"type":"textfield","key":"reason","validate":{"maxLength":20}}""",
        """component "reason": maxLength 20 is looser than Entity "Disclosure" field "reason" maxLength 10""")]
    [InlineData(
        """{"name":"reason","type":"string","maxLength":10}""",
        """{"type":"textfield","key":"reason"}""",
        """component "reason": maxLength absent is looser than Entity "Disclosure" field "reason" maxLength 10""")]
    [InlineData(
        """{"name":"amount","type":"number","min":10}""",
        """{"type":"number","key":"amount","validate":{"min":5}}""",
        """component "amount": min 5 is looser than Entity "Disclosure" field "amount" min 10""")]
    [InlineData(
        """{"name":"amount","type":"number","max":100}""",
        """{"type":"number","key":"amount","validate":{"max":200}}""",
        """component "amount": max 200 is looser than Entity "Disclosure" field "amount" max 100""")]
    [InlineData(
        """{"name":"copies","type":"integer"}""",
        """{"type":"number","key":"copies"}""",
        "component key \"copies\" is a \"number\" component but field \"copies\" is \"integer\"")]
    [InlineData(
        """{"name":"reason","type":"string"}""",
        """{"type":"selectboxes","key":"reason"}""",
        """component "reason": type selectboxes has no Data Model equivalent for field "reason" type string""")]
    public async Task Looser_form_fails_publish(string fieldDefinition, string component, string expectedError)
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Disclosure", 1, $$"""{"fields":[{{fieldDefinition}}]}""");
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main",
            $$"""{"entity":"Disclosure","components":[{{component}}]}""", 0);

        var error = await Assert.ThrowsAsync<DefinitionValidationException>(
            () => PublishAsync(applications, AppA, actor));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Equal("main", error.Key);
        Assert.Contains(error.Errors, e => e == expectedError);
        Assert.Null(await applications.GetActiveReleaseNoAsync(AppA));
    }

    [Fact]
    public async Task Mismatched_component_type_fails_publish()
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Disclosure", 1, """
            {"fields": [
              {"name": "eventDate", "type": "date", "required": true},
              {"name": "amount", "type": "decimal", "precision": 12, "scale": 2, "required": true}
            ]}
            """);
        var actor = Guid.NewGuid();

        // A text field cannot carry an exact decimal; Publish names both types and releases nothing.
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main", """
            {"entity": "Disclosure", "components": [
              {"type": "day", "key": "eventDate", "validate": {"required": true}},
              {"type": "textfield", "key": "amount", "validate": {"required": true}}
            ]}
            """, 0);
        var error = await Assert.ThrowsAsync<DefinitionValidationException>(
            () => PublishAsync(applications, AppA, actor));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Contains(error.Errors, e => e
            == "component key \"amount\" is a \"textfield\" component but field \"amount\" is \"decimal\"");
        Assert.Null(await applications.GetActiveReleaseNoAsync(AppA));

        // A day component is a date and a number component is an exact decimal: both publish.
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main", """
            {"entity": "Disclosure", "components": [
              {"type": "day", "key": "eventDate", "validate": {"required": true}},
              {"type": "number", "key": "amount", "validate": {"required": true}}
            ]}
            """, 1);
        Assert.Equal(1, await PublishAsync(applications, AppA, actor));
    }

    [Fact]
    public async Task Stricter_form_publishes()
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Disclosure", 1, """
            {"fields":[
              {"name":"reason","type":"string","required":true,"minLength":2,"maxLength":10},
              {"name":"amount","type":"number","min":0,"max":1000},
              {"name":"copies","type":"integer"}
            ]}
            """);
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main", """
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"reason","validate":{"required":true,"minLength":3,"maxLength":5}},
              {"type":"number","key":"amount","validate":{"min":1,"max":100}},
              {"type":"number","key":"copies","validate":{"integer":true}}
            ]}
            """, 0);

        Assert.Equal(1, await PublishAsync(applications, AppA, actor));
    }

    private async Task<int?> PublishAsync(IApplications applications, Guid applicationId, Guid actor)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var seed = new Npgsql.NpgsqlCommand(
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, 'app-a', 'App A', NULL) ON CONFLICT (id) DO UPDATE SET active_release = NULL",
            conn);
        seed.Parameters.AddWithValue(applicationId);
        await seed.ExecuteNonQueryAsync();

        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(applicationId, drafts, records, applications));
        return await applications.PublishAsync(applicationId, actor, "test", drafts, []);
    }

    [Theory]
    [InlineData("""{"email":"clerk@egx.test","website":"https://example.test/doc","meeting":"2026-03-15"}""", null, null)]
    [InlineData("""{"email":"not-an-email"}""", "email", "invalid_email")]
    [InlineData("""{"email":"clerk@egx.test","website":"ftp://example.test/doc"}""", "website", "invalid_url")]
    [InlineData("""{"email":"clerk@egx.test","meeting":"15/03/2026"}""", "meeting", "invalid_date")]
    [InlineData("""{"email":"clerk@egx.test","meeting":"2026-3-5"}""", "meeting", "invalid_date")]
    [InlineData("""{"email":"clerk@egx.test","meeting":"2026-02-31"}""", "meeting", "invalid_date")]
    public async Task Format_is_enforced(string payload, string? field, string? rule)
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Disclosure", 1, """
            {"fields":[
              {"name":"email","type":"string","required":true,"format":"email"},
              {"name":"website","type":"string","format":"url"},
              {"name":"meeting","type":"string","format":"date"}
            ]}
            """);
        await SeedClerkAsync(AppA, UserU);
        foreach (var name in new[] { "email", "website", "meeting" })
            await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", name);

        // A permissive Form cannot remove the Data Model's format check.
        const string form = """{"entity":"Disclosure","components":[{"type":"textfield","key":"email"}]}""";
        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure", 1, payload, formContent: form);

        if (field is null)
        {
            Assert.Equal(RecordOutcome.Ok, result.Outcome);
        }
        else
        {
            Assert.Equal(RecordOutcome.Invalid, result.Outcome);
            Assert.Contains((field, rule!), result.Errors!.Select(error => (error.Field, error.Message)));
        }
    }

    [Theory]
    [InlineData("""{"name":"x","type":"string","format":"uuid"}""")]
    [InlineData("""{"name":"x","type":"number","format":"email"}""")]
    [InlineData("""{"name":"x","type":"string","format":42}""")]
    public async Task Invalid_format_definitions_are_rejected(string fieldDefinition)
    {
        await db.ResetDataAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => SaveModelAsync(
            "Disclosure", 1, $$"""{"fields":[{{fieldDefinition}}]}"""));
    }

    [Fact]
    public void Grid_rows_report_zero_based_row_paths_and_row_counts()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","validate":{"minLength":1,"maxLength":2},"components":[
                {"type":"textfield","key":"sku","validate":{"required":true}},
                {"type":"number","key":"amount","validate":{"max":100}}
              ]}
            ]}
            """;
        var data = new JsonObject
        {
            ["lines"] = JsonNode.Parse("""[{"sku":"A","amount":"10"},{"amount":"200"},{"sku":"C","amount":"50"}]"""),
        };

        var errors = FormioValidation.ValidateSubmission(form, data);

        Assert.Contains(("lines[1].sku", "required"), errors.Select(error => (error.Key, error.Rule)));
        Assert.Contains(("lines[1].amount", "max"), errors.Select(error => (error.Key, error.Rule)));
        Assert.Contains(("lines", "maxLength"), errors.Select(error => (error.Key, error.Rule)));
        Assert.DoesNotContain(errors, error => error.Key == "lines[2].amount");

        var empty = FormioValidation.ValidateSubmission(form, new JsonObject { ["lines"] = new JsonArray() });
        Assert.Contains(("lines", "minLength"), empty.Select(error => (error.Key, error.Rule)));
    }

    [Fact]
    public void Grid_day_cells_are_canonicalised_per_row_and_as_a_header()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"day","key":"filedOn","dayFirst":true},
              {"type":"datagrid","key":"lines","components":[
                {"type":"day","key":"due","dayFirst":true}
              ]}
            ]}
            """;
        var data = new JsonObject
        {
            ["filedOn"] = "15/12/2026",
            ["lines"] = JsonNode.Parse("""[{"due":"14/12/2026"},{"due":"15/12/2026"}]"""),
        };

        FormioValidation.CanonicalizeDayValues(form, data);

        Assert.Equal("2026-12-15", data["filedOn"]!.GetValue<string>());
        var rows = data["lines"]!.AsArray();
        Assert.Equal("2026-12-14", rows[0]!["due"]!.GetValue<string>());
        Assert.Equal("2026-12-15", rows[1]!["due"]!.GetValue<string>());
    }

}
