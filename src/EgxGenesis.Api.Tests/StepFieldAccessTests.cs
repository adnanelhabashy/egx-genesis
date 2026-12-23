using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public class StepFieldAccessTests
{
    [Theory]
    // Role has neither read nor write.
    [InlineData(false, false, null, false, false)]
    [InlineData(false, false, "read", false, false)]
    [InlineData(false, false, "write", false, false)]
    [InlineData(false, false, "hidden", false, false)]
    // Role reads only.
    [InlineData(true, false, null, true, false)]
    [InlineData(true, false, "read", true, false)]
    [InlineData(true, false, "write", true, false)]
    [InlineData(true, false, "hidden", false, false)]
    // Role reads and writes.
    [InlineData(true, true, null, true, true)]
    [InlineData(true, true, "read", true, false)]
    [InlineData(true, true, "write", true, true)]
    [InlineData(true, true, "hidden", false, false)]
    public void Effective_combines_role_and_step(bool roleRead, bool roleWrite, string? step,
        bool expectedRead, bool expectedWrite)
    {
        Assert.Equal((expectedRead, expectedWrite), StepFieldAccess.Effective(roleRead, roleWrite, step));
    }

    [Fact]
    public async Task Field_access_check_constraint()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);

        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        var appId = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand(
            "INSERT INTO applications.applications (id, slug, name) VALUES ($1, 'sfa', 'Step Field Access')", conn))
        {
            seed.Parameters.AddWithValue(appId);
            await seed.ExecuteNonQueryAsync();
        }

        async Task<int> InsertTaskAsync(string id, string fieldAccess)
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO workflows.human_tasks (id, application_id, name, field_access, workflow_instance_id, activity_id) VALUES ($1, $2, $3, $4::jsonb, $3, $3)",
                conn);
            insert.Parameters.AddWithValue(Guid.NewGuid());
            insert.Parameters.AddWithValue(appId);
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(fieldAccess);
            return await insert.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await InsertTaskAsync("defaults", "{}"));
        Assert.Equal("{}", await db.ScalarAsync<string>(
            $"SELECT field_access::text FROM workflows.human_tasks WHERE application_id = '{appId}'"));
        Assert.Equal(1, await InsertTaskAsync("valid", """{"amount":"read","note":"write","salary":"hidden"}"""));

        foreach (var invalid in new[] { """{"amount":"owner"}""", """{"amount":"READ"}""", """["read"]""", """{"amount":5}""" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => InsertTaskAsync("invalid", invalid));
            Assert.Equal("23514", error.SqlState);
            Assert.Equal("human_tasks_field_access_values", error.ConstraintName);
        }

        var policies = await db.ScalarAsync<string[]>(
            "SELECT array_agg(policyname::text ORDER BY policyname) FROM pg_policies WHERE tablename = 'human_tasks'");
        Assert.Equal(["isolation", "partner_scope", "resume_worker", "task_inbox", "timer_worker"], policies);
    }

    [Fact]
    public void Grid_child_paths_are_nameable_and_hidden_cells_are_removed()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku","label":"SKU"},
                {"type":"textfield","key":"note","label":"Note"}
              ]}
            ]}
            """;
        var paths = EgxGenesis.Forms.FormioSchema.FieldPaths(form);
        Assert.Equal(["lines", "lines.sku", "lines.note"], paths.Select(path => path.Path));
        Assert.Equal("lines", paths[1].Parent);

        var withoutNote = EgxGenesis.Forms.FormioSchema.WithoutFields(form,
            new HashSet<string>(StringComparer.Ordinal) { "lines.note" });
        Assert.Equal(["lines", "lines.sku"],
            EgxGenesis.Forms.FormioSchema.FieldPaths(withoutNote).Select(path => path.Path));

        var data = System.Text.Json.Nodes.JsonNode.Parse(
            """{"lines":[{"_rowId":"a1f4a4a4-1111-4444-8444-000000000001","sku":"A","note":"secret"}]}""")!.AsObject();
        EgxGenesis.Forms.FormioSchema.RemoveHiddenFields(data,
            new HashSet<string>(StringComparer.Ordinal) { "lines.note" });
        var row = data["lines"]!.AsArray()[0]!.AsObject();
        Assert.True(row.ContainsKey("sku"));
        Assert.True(row.ContainsKey("_rowId"));
        Assert.False(row.ContainsKey("note"));
    }
}
