using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using MigrationRunner = EgxGenesis.Worker.MigrationRunner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#176: a step's record write, its completion and its resume request are one
/// transaction. A failing audit write leaves none of them applied, on its own database.</summary>
[Collection("Postgres")]
public sealed class HumanTaskCompletionTests
{
    [Fact]
    public async Task Completion_rolls_back_on_audit_failure()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);
        var applicationId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await SeedAsync(db, applicationId, actor, recordId, taskId);

        using var services = new ServiceCollection()
            .AddAccessModule(_ => RoleConnection(db, "access"))
            .AddRecordsModule(_ => RoleConnection(db, "records"))
            .AddApplicationsModule(_ => RoleConnection(db, "applications"), _ => RoleConnection(db, "app"))
            .AddWorkflowsModule(_ => RoleConnection(db, "workflows"), _ => RoleConnection(db, "app"))
            .BuildServiceProvider();
        var workflows = services.GetRequiredService<IWorkflows>();

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        await using (var reject = new NpgsqlCommand(
            "ALTER TABLE audit.audit_records ADD CONSTRAINT reject_audit_for_test CHECK (false)", admin))
            await reject.ExecuteNonQueryAsync();
        try
        {
            using var data = JsonDocument.Parse("""{"note":"Filed by the step"}""");
            await Assert.ThrowsAsync<PostgresException>(() => workflows.CompleteTask(applicationId, taskId, actor,
                [], 1, HumanTaskOutcomes.Accept, data.RootElement));
        }
        finally
        {
            await using var allow = new NpgsqlCommand(
                "ALTER TABLE audit.audit_records DROP CONSTRAINT reject_audit_for_test", admin);
            await allow.ExecuteNonQueryAsync();
        }

        // The record, the task and the outbox row all rolled back.
        Assert.Equal("Filed:1", await ScalarAsync<string>(admin,
            "SELECT data->>'note' || ':' || revision FROM records.business_records WHERE id = $1", recordId));
        Assert.Equal("Pending:1", await ScalarAsync<string>(admin,
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(0L, await ScalarAsync<long>(admin,
            "SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = $1", taskId));
    }

    private static async Task SeedAsync(ThrowawayDatabase db, Guid applicationId, Guid actor, Guid recordId,
        Guid taskId)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        const string form =
            """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note"}]}""";
        const string model = """{"fields":[{"name":"note","type":"string"}]}""";
        await ExecuteAsync(admin,
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES ($1, 'completion-rollback', 'Completion Rollback', 1)",
            applicationId);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'review', 1, 0, $2::jsonb, $3)
            """, applicationId, form, actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1,
                    '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"review","version":1}],"workflows":[]}'::jsonb,
                    $2)
            """, applicationId, actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
            VALUES ($1, 'Disclosure', 1, $2::jsonb, $3)
            """, applicationId, model, actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO records.business_records (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, 'Disclosure', '{"note":"Filed"}'::jsonb, 1, 1)
            """, recordId, applicationId);
        await ExecuteAsync(admin,
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
            applicationId, actor);
        await ExecuteAsync(admin,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, 'clerk')",
            applicationId);
        await ExecuteAsync(admin,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, 'clerk', 'read', 'Disclosure', ''),
                   ($1, 'clerk', 'read', 'Disclosure', 'note'),
                   ($1, 'clerk', 'write', 'Disclosure', 'note')
            """, applicationId);
        await ExecuteAsync(admin,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, 'clerk', 'user', $2::text)
            """, applicationId, actor.ToString());
        await ExecuteAsync(admin,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes)
            VALUES ($1, $2, $3, 'Review disclosure', 'Pending', 'instance-1', 'activity-1',
                    'execution-1', 'review', 1, $4, '{Accept}')
            """, taskId, applicationId, actor, recordId);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string RoleConnection(ThrowawayDatabase db, string module) =>
        new NpgsqlConnectionStringBuilder(db.AdminConnectionString)
        {
            Username = $"egx_{module}",
            Password = $"egx-{module}-dev-only",
        }.ConnectionString;

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
