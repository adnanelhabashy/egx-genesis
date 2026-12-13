using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

// Localised Text (ADR-0038, issue #81): one field holding Arabic and English as one value,
// the per-field required-languages rule enforced by Records, and the Arabic-aware SQL
// normalisation that search and the Record Store expression index use.
[Collection("Postgres")]
public sealed class LocalisedTextTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly string[] NoGroups = [];

    private const string LocalisedModel =
        """
        {"fields": [
          {"name": "title", "type": "localisedText", "requiredLanguages": "both", "minLength": 1, "maxLength": 200},
          {"name": "summary", "type": "localisedText", "requiredLanguages": "ar"}
        ]}
        """;

    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;
    private readonly IApplications applications;

    public LocalisedTextTests(SharedTablesFixture db)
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

    private async Task SeedWriterAsync(Guid app, Guid user)
    {
        await access.GrantMembershipAsync(app, user, creator: false, reviewer: false);
        await access.DefineRoleAsync(app, "clerk");
        await access.GrantPermissionAsync(app, "clerk", "create", "Announcement");
        foreach (var field in new[] { "title", "summary" })
            await access.GrantPermissionAsync(app, "clerk", "write", "Announcement", field);
        await access.GrantRoleToUserAsync(app, "clerk", user);
    }

    [Theory]
    [InlineData("""{"title":{"ar":"قرار جديد"}}""", "title.en")]
    [InlineData("""{"title":{"ar":"قرار جديد","en":""}}""", "title.en")]
    [InlineData("""{"title":"نص"}""", "title")]
    public async Task Required_languages_enforced_on_server(string payload, string errorField)
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Announcement", 1, LocalisedModel);
        await SeedWriterAsync(AppA, UserU);

        var result = await records.CreateAsync(AppA, UserU, NoGroups, "Announcement", 1, payload);

        Assert.Equal(RecordOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors!, error => error.Field == errorField);
    }

    [Fact]
    public async Task Arabic_normalisation()
    {
        // Alef forms, diacritics and tatweel fold to one searchable form (ADR-0038) ...
        var normalized = await db.AdminQuerySingleAsync<string>(
            "SELECT records.arabic_normalize('أحمدٌ')");
        Assert.Equal("احمد", normalized);

        // ... and the Record Store carries the expression index that uses it.
        var indexes = await db.AdminQueryAsync(
            "SELECT indexname FROM pg_indexes WHERE schemaname = 'records' " +
            "AND indexname = 'business_records_arabic_normalize'",
            reader => reader.GetString(0));
        Assert.Single(indexes);
    }

    [Fact]
    public async Task Binding_mismatch()
    {
        await db.ResetDataAsync();
        await SaveModelAsync("Announcement", 1, LocalisedModel);
        var actor = Guid.NewGuid();

        // A text field cannot carry the two languages; Publish names the key and releases nothing.
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main", """
            {"entity": "Announcement", "components": [{"type": "textfield", "key": "title"}]}
            """, 0);
        var error = await Assert.ThrowsAsync<DefinitionValidationException>(
            () => PublishAsync(applications, AppA, actor));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Equal("main", error.Key);
        Assert.Contains(error.Errors, e => e
            == "component key \"title\" is a \"textfield\" component but field \"title\" is \"localisedText\"");
        Assert.Null(await applications.GetActiveReleaseNoAsync(AppA));

        // The Localised Text component binds to the Localised Text field.
        await applications.SaveDraftAsync(AppA, actor, DefinitionKind.Form, "main", """
            {"entity": "Announcement", "components": [
              {"type": "localisedText", "key": "title", "requiredLanguages": "both"}
            ]}
            """, 1);
        Assert.Equal(1, await PublishAsync(applications, AppA, actor));
    }

    private async Task<int?> PublishAsync(IApplications applications, Guid applicationId, Guid actor)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var seed = new NpgsqlCommand(
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, 'app-a', 'App A', NULL) ON CONFLICT (id) DO UPDATE SET active_release = NULL",
            conn);
        seed.Parameters.AddWithValue(applicationId);
        await seed.ExecuteNonQueryAsync();

        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        DefinitionValidator.ThrowIfInvalid(
            await DefinitionValidator.ValidateAsync(applicationId, drafts, records, applications));
        return await applications.PublishAsync(applicationId, actor, "test", drafts, []);
    }
}
