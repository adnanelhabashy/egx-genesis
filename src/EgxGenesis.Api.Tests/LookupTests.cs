using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>#233: a Lookup Definition binds a Form field to a read-only Data Operation;
/// Publish rejects a write Operation, missing output columns, a missing Lookup and a Form
/// bound to a Lookup the Release does not contain.</summary>
[Collection("Postgres")]
public sealed class LookupTests(SharedTablesFixture _) : IClassFixture<SharedTablesFixture>
{
    private const string LookupKey = "citizenship";
    private const string OperationKey = "citizenships-op";

    private const string ValidOperation =
        """
        {"dataSource":"citizenships-db","kind":"sql",
         "sql":"select code, name_ar, name_en from citizenships",
         "inputs":[],
         "outputs":[{"name":"code","type":"string","column":"code"},
                    {"name":"nameAr","type":"string","column":"name_ar"},
                    {"name":"nameEn","type":"string","column":"name_en"}],
         "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
        """;

    private static string LookupContent(string valueColumn = "code", string labelAr = "nameAr",
        string labelEn = "nameEn") =>
        $$"""
        {"operationKey":"{{OperationKey}}","entity":"Citizenship","valueColumn":"{{valueColumn}}",
         "labelAr":"{{labelAr}}","labelEn":"{{labelEn}}","external":false,"cacheSeconds":60}
        """;

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("select")]
    [InlineData("radio")]
    [InlineData("selectboxes")]
    public void Binding_and_dataSrc(string type)
    {
        var bound = $$"""{"components":[{"type":"{{type}}","key":"nationality","dataSrc":"values","lookup":"citizenships"}]}""";
        Assert.Empty(FormioSchema.UnsupportedFeatures(bound));
        Assert.Equal("citizenships", FormioSchema.Lookups(bound)["nationality"]);

        var url = """{"components":[{"type":"select","key":"nationality","dataSrc":"url"}]}""";
        Assert.Contains(FormioSchema.UnsupportedFeatures(url), error => error.Contains("dataSrc"));
        var otherSource = """{"components":[{"type":"select","key":"nationality","dataSrc":"resource"}]}""";
        Assert.Contains(FormioSchema.UnsupportedFeatures(otherSource), error => error.Contains("dataSrc"));
        var wrongType = """{"components":[{"type":"textfield","key":"nationality","lookup":"citizenships"}]}""";
        Assert.Contains(FormioSchema.UnsupportedFeatures(wrongType), error => error.Contains("lookup"));
        var empty = """{"components":[{"type":"select","key":"nationality","lookup":""}]}""";
        Assert.Contains(FormioSchema.UnsupportedFeatures(empty), error => error.Contains("lookup"));
    }

    [Fact]
    public void Definition_validates()
    {
        const string valid =
            """{"operationKey":"citizenships-op","entity":"Citizenship","valueColumn":"code","labelAr":"nameAr","labelEn":"nameEn"}""";
        Assert.Empty(LookupDefinition.Validate(valid));
        var parsed = LookupDefinition.Parse(valid);
        Assert.Equal("citizenships-op", parsed.OperationKey);
        Assert.Equal("Citizenship", parsed.Entity);
        Assert.Equal("code", parsed.ValueColumn);
        Assert.Equal("nameAr", parsed.LabelAr);
        Assert.Equal("nameEn", parsed.LabelEn);
        Assert.False(parsed.External);
        Assert.Equal(60, parsed.CacheSeconds);
        Assert.Equal(LookupDefinition.DefaultCacheSeconds, parsed.CacheSeconds);
        Assert.Equal(600, LookupDefinition.MaxCacheSeconds);

        foreach (var cacheSeconds in new[] { 0, 600 })
        {
            var bounds = ValidContent();
            bounds["cacheSeconds"] = cacheSeconds;
            Assert.Empty(LookupDefinition.Validate(bounds.ToJsonString()));
        }

        foreach (var field in new[] { "operationKey", "entity", "valueColumn", "labelAr", "labelEn" })
        {
            var missing = ValidContent();
            missing.Remove(field);
            Assert.Contains(LookupDefinition.Validate(missing.ToJsonString()), error => error.Contains(field));
            var blank = ValidContent();
            blank[field] = " ";
            Assert.Contains(LookupDefinition.Validate(blank.ToJsonString()), error => error.Contains(field));
        }

        var nonBool = ValidContent();
        nonBool["external"] = "false";
        Assert.Contains(LookupDefinition.Validate(nonBool.ToJsonString()), error => error.Contains("external"));

        foreach (var cacheSeconds in new[] { -1, 601 })
        {
            var invalid = ValidContent();
            invalid["cacheSeconds"] = cacheSeconds;
            Assert.Contains(LookupDefinition.Validate(invalid.ToJsonString()), error => error.Contains("cacheSeconds"));
        }
        var fractional = ValidContent();
        fractional["cacheSeconds"] = 60.5m;
        Assert.Contains(LookupDefinition.Validate(fractional.ToJsonString()), error => error.Contains("cacheSeconds"));

        Assert.NotEmpty(LookupDefinition.Validate("not json"));
        Assert.Throws<InvalidOperationException>(() => LookupDefinition.Parse("{}"));
    }

    [Fact]
    public async Task Publish_rejects_write_operation()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync("lk-" + Guid.NewGuid().ToString("N")[..12], "Lookups"))!;
        var actor = Guid.NewGuid();

        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation, OperationKey,
            ValidOperation, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Lookup, LookupKey,
            LookupContent(), 0);
        var first = await applications.GetChangedDraftsAsync(application.Id);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(application.Id, first, records,
            applications, dataOperations: new ValidDataOperations()));
        Assert.Equal(1, await applications.PublishAsync(application.Id, actor, "sara", first, []));

        // Only the Operation changes; the unchanged Lookup still binds a write Operation.
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation, OperationKey,
            ValidOperation.Replace("\"readOnly\":true", "\"readOnly\":false", StringComparison.Ordinal), 1);
        var second = await applications.GetChangedDraftsAsync(application.Id);
        Assert.DoesNotContain(second, draft => draft.Kind == DefinitionKind.Lookup);

        var errors = await DefinitionValidator.ValidateAsync(application.Id, second, records, applications,
            dataOperations: new ValidDataOperations());
        var error = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.Lookup, error.Kind);
        Assert.Equal(LookupKey, error.Key);
        Assert.Equal($"lookup \"{LookupKey}\": Data Operation \"{OperationKey}\" is not read-only",
            Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData("missingValue", "nameAr", "nameEn", "missingValue")]
    [InlineData("code", "missingAr", "nameEn", "missingAr")]
    [InlineData("code", "nameAr", "missingEn", "missingEn")]
    [InlineData("code", "name_ar", "nameEn", "name_ar")]
    public async Task Missing_or_bad_columns(string valueColumn, string labelAr, string labelEn, string missing)
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync("lk-" + Guid.NewGuid().ToString("N")[..12], "Lookups"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation, OperationKey,
            ValidOperation, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Lookup, LookupKey,
            LookupContent(valueColumn, labelAr, labelEn), 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        var errors = await DefinitionValidator.ValidateAsync(application.Id, drafts, records, applications,
            dataOperations: new ValidDataOperations());
        var error = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.Lookup, error.Kind);
        Assert.Equal(LookupKey, error.Key);
        Assert.Equal(
            $"lookup \"{LookupKey}\": Data Operation \"{OperationKey}\" has no output \"{missing}\"",
            Assert.Single(error.Errors));
    }

    [Fact]
    public async Task Missing_lookup_fails_publish()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync("lk-" + Guid.NewGuid().ToString("N")[..12], "Lookups"))!;
        var actor = Guid.NewGuid();
        const string form =
            """{"display":"form","components":[{"type":"select","key":"nationality","dataSrc":"values","lookup":"citizenships"}]}""";
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", form, 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        var errors = await DefinitionValidator.ValidateAsync(application.Id, drafts, records, applications,
            dataOperations: new ValidDataOperations());
        var error = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Equal("main", error.Key);
        Assert.Equal("lookup \"citizenships\": no Lookup Definition in the Release",
            Assert.Single(error.Errors));

        // Once the Release carries the Lookup and its read-only Operation, the same Form passes.
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation, OperationKey,
            ValidOperation, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Lookup, "citizenships",
            LookupContent(), 0);
        var ready = await applications.GetChangedDraftsAsync(application.Id);
        Assert.Empty(await DefinitionValidator.ValidateAsync(application.Id, ready, records, applications,
            dataOperations: new ValidDataOperations()));
    }

    private static JsonObject ValidContent() => new()
    {
        ["operationKey"] = OperationKey,
        ["entity"] = "Citizenship",
        ["valueColumn"] = "code",
        ["labelAr"] = "nameAr",
        ["labelEn"] = "nameEn",
        ["external"] = false,
        ["cacheSeconds"] = 60,
    };

    private sealed class ValidDataOperations : IDataOperationValidator
    {
        public Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
