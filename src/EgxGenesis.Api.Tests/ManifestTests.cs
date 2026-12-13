using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class ManifestTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    [Fact]
    public async Task Manifest_v2_shape()
    {
        await db.ResetDataAsync();
        var services = new ServiceCollection();
        var access = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider().GetRequiredService<IAccess>();
        services.AddSingleton(access);
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        await using var provider = services.BuildServiceProvider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();

        var application = (await applications.CreateAsync("m" + Guid.NewGuid().ToString("N")[..12], "Manifest"))!;
        var actor = Guid.NewGuid();
        const string formV1 = """{"display":"form","components":[{"type":"textfield","key":"name"}]}""";
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", formV1, 0);
        var changed = await applications.GetChangedDraftsAsync(application.Id);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(application.Id, changed, records, applications));
        Assert.Equal(1, await applications.PublishAsync(application.Id, actor, "sara", changed, []));

        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", formV1, 1);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","min":0}]}""", 0);
        var secondChanged = await applications.GetChangedDraftsAsync(application.Id);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(application.Id, secondChanged, records, applications));
        Assert.Equal(2, await applications.PublishAsync(application.Id, actor, "sara", secondChanged,
            [new WorkflowReleasePin("intake", 3, "0b5f3c2e-8a4d-4f6e-9c1a-2d7e5b9f0a13")]));

        string manifest;
        await using (var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand(
                "SELECT manifest::text FROM applications.releases WHERE application_id = $1 AND release_no = 2", conn);
            cmd.Parameters.AddWithValue(application.Id);
            manifest = (string)(await cmd.ExecuteScalarAsync())!;
        }
        using var document = JsonDocument.Parse(manifest);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        var definitions = root.GetProperty("definitions").EnumerateArray().ToArray();
        Assert.Equal(2, definitions.Length);
        Assert.Equal("DataModel", definitions[0].GetProperty("kind").GetString());
        Assert.Equal("Disclosure", definitions[0].GetProperty("key").GetString());
        Assert.Equal(1, definitions[0].GetProperty("version").GetInt32());
        Assert.Equal("Form", definitions[1].GetProperty("kind").GetString());
        Assert.Equal("main", definitions[1].GetProperty("key").GetString());
        Assert.Equal(2, definitions[1].GetProperty("version").GetInt32());
        var workflow = Assert.Single(root.GetProperty("workflows").EnumerateArray());
        Assert.Equal("intake", workflow.GetProperty("definitionId").GetString());
        Assert.Equal(3, workflow.GetProperty("version").GetInt32());
        Assert.Equal("0b5f3c2e-8a4d-4f6e-9c1a-2d7e5b9f0a13", workflow.GetProperty("versionId").GetString());

        // The earlier Release keeps its own immutable manifest and pin.
        var firstPin = await applications.GetReleaseDefinitionAsync(application.Id, 1, DefinitionKind.Form, "main");
        Assert.Equal(1, firstPin!.Version);
        Assert.Equal(2, (await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Form, "main"))!.Version);
    }

    [Fact]
    public async Task Active_versions_listed()
    {
        var services = new ServiceCollection();
        var access = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider().GetRequiredService<IAccess>();
        services.AddSingleton(access);
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        await using var provider = services.BuildServiceProvider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();

        var application = (await applications.CreateAsync("a" + Guid.NewGuid().ToString("N")[..12], "Active"))!;
        var actor = Guid.NewGuid();

        // No active Release yet: the Application has no active Definitions.
        Assert.Empty(await applications.GetActiveDefinitionsAsync(application.Id));

        // #212: every kind the active Release pins, ordered by kind then key.
        const string formV1 = """{"display":"form","components":[{"type":"textfield","key":"name"}]}""";
        const string model = """{"fields":[{"name":"name","type":"string"}]}""";
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", formV1, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataModel, "customer", model, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Rule, "intake",
            """{"marker":"v1"}""", 0);
        var changed = await applications.GetChangedDraftsAsync(application.Id);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(application.Id, changed, records, applications));
        Assert.Equal(1, await applications.PublishAsync(application.Id, actor, "sara", changed, []));

        var active = await applications.GetActiveDefinitionsAsync(application.Id);
        Assert.Equal(new[] { "DataModel/customer@1", "Form/main@1", "Rule/intake@1" },
            active.Select(definition => $"{definition.Kind}/{definition.Key}@{definition.Version}"));

        // A newer Form Version moves only its own pin; the other kinds keep theirs.
        const string formV2 = """{"display":"form","components":[{"type":"textfield","key":"name","label":"v2"}]}""";
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", formV2, 1);
        var second = await applications.GetChangedDraftsAsync(application.Id);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(application.Id, second, records, applications));
        Assert.Equal(2, await applications.PublishAsync(application.Id, actor, "sara", second, []));
        active = await applications.GetActiveDefinitionsAsync(application.Id);
        Assert.Equal(new[] { "DataModel/customer@1", "Form/main@2", "Rule/intake@1" },
            active.Select(definition => $"{definition.Kind}/{definition.Key}@{definition.Version}"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(formV2),
            JsonNode.Parse(active.Single(definition => definition.Kind == DefinitionKind.Form).Content)));

        // A Release with no definitions lists nothing, whatever earlier Releases pinned.
        await using (var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using (var release = new Npgsql.NpgsqlCommand(
                """
                INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
                VALUES ($1, 3, '{"schemaVersion":2,"definitions":[],"workflows":[]}'::jsonb, $2)
                """, conn))
            {
                release.Parameters.AddWithValue(application.Id);
                release.Parameters.AddWithValue(actor);
                await release.ExecuteNonQueryAsync();
            }
            await using var activate = new Npgsql.NpgsqlCommand(
                "UPDATE applications.applications SET active_release = 3 WHERE id = $1", conn);
            activate.Parameters.AddWithValue(application.Id);
            await activate.ExecuteNonQueryAsync();
        }
        Assert.Empty(await applications.GetActiveDefinitionsAsync(application.Id));
    }

    [Fact]
    public async Task Conversion_of_existing_release()
    {
        await using var throwaway = await ThrowawayDatabase.CreateAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"egx-migrations-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var source in Directory.GetFiles("migrations", "*.sql").Where(file => !Path.GetFileName(file).StartsWith("007_")))
                File.Copy(source, Path.Combine(directory, Path.GetFileName(source)));
            await MigrationRunner.ApplyAsync(throwaway.DeployConnectionString, directory);

            var applicationId = Guid.NewGuid();
            var actor = Guid.NewGuid();
            const string legacyContent = """{"display":"form","components":[{"type":"textfield","key":"name"}]}""";
            await using (var conn = new Npgsql.NpgsqlConnection(throwaway.AdminConnectionString))
            {
                await conn.OpenAsync();
                await using (var seedApp = new Npgsql.NpgsqlCommand(
                    "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, 'legacy', 'Legacy', 1)",
                    conn))
                {
                    seedApp.Parameters.AddWithValue(applicationId);
                    await seedApp.ExecuteNonQueryAsync();
                }
                await using (var seedRelease = new Npgsql.NpgsqlCommand(
                    """
                    INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
                    VALUES ($1, 1, jsonb_build_object('pinnedVersion', 1, 'content', $2::text, 'workflows', '[]'::jsonb), $3)
                    """, conn))
                {
                    seedRelease.Parameters.AddWithValue(applicationId);
                    seedRelease.Parameters.AddWithValue(legacyContent);
                    seedRelease.Parameters.AddWithValue(actor);
                    await seedRelease.ExecuteNonQueryAsync();
                }
            }

            // Re-running 007 converts the active v1 Release into Form/main Version 1.
            await MigrationRunner.ApplyAsync(throwaway.DeployConnectionString);
            Assert.Equal(1L, await throwaway.ScalarAsync<long>(
                "SELECT count(*) FROM applications.definition_versions WHERE application_id = '" + applicationId +
                "' AND kind = 'Form' AND key = 'main' AND version = 1 AND draft_revision = 0 AND published_by = '" + actor + "'"));
            Assert.Equal(0, await throwaway.ScalarAsync<int>(
                "SELECT applications.backfill_definition_versions()"));

            var access = new ServiceCollection()
                .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
                .BuildServiceProvider().GetRequiredService<IAccess>();
            var services = new ServiceCollection();
            services.AddSingleton(access);
            var dbName = await throwaway.ScalarAsync<string>("SELECT current_database()");
            var appConnection = new Npgsql.NpgsqlConnectionStringBuilder(
                SharedTablesFixture.ConnectionStringFor("applications")) { Database = dbName }.ConnectionString;
            var txConnection = new Npgsql.NpgsqlConnectionStringBuilder(
                SharedTablesFixture.ConnectionStringFor("app")) { Database = dbName }.ConnectionString;
            services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
            services.AddApplicationsModule(_ => appConnection, _ => txConnection);
            await using var provider = services.BuildServiceProvider();
            var applications = provider.GetRequiredService<IApplications>();
            var converted = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main");
            Assert.Equal(1, converted!.Version);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(legacyContent), JsonNode.Parse(converted.Content)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
