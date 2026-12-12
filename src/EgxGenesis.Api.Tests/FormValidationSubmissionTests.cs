using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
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

    public FormValidationSubmissionTests(SharedTablesFixture db)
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
    public async Task Crafted_request_skips_no_form_rule()
    {
        await db.ResetDataAsync();
        await SeedClerkAsync(AppA, UserU);
        await records.PublishDataModelAsync(AppA, UserU, "Disclosure", DisclosureModel);
        const string form = """{"entity":"Disclosure","components":[{"type":"textfield","key":"reason","validate":{"maxLength":3}}]}""";

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Disclosure",
            """{"amount": 5, "reason": "abcd"}""", formContent: form);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        var error = Assert.Single(result.Errors!);
        Assert.Equal(("reason", "maxLength"), (error.Field, error.Message));
    }
}
