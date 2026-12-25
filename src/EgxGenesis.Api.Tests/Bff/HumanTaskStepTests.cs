using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#176 over HTTP: a Human Task step owns its pinned Form Version, its Business
/// Record and its allowed outcomes. The step never returns the active Release's newer
/// Form, refuses an outcome or a field outside it, saves progress without completing, and
/// a record a Workflow owns is not writable through the Records API.</summary>
[Collection("Postgres")]
public sealed class HumanTaskStepTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri HrOrigin = BffLoginFixture.HrOrigin;

    private const string Note = "note";

    [Fact]
    public async Task Get_task_returns_the_pinned_form()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(publishSecondForm: true);

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var task = body.GetProperty("task");
        Assert.Equal(1, task.GetProperty("formVersion").GetInt32());
        Assert.Equal(seed.FormKey, task.GetProperty("formKey").GetString());
        Assert.Equal(seed.RecordId, task.GetProperty("recordId").GetGuid());
        Assert.Equal("v1", body.GetProperty("formSchema").GetProperty("title").GetString());
        Assert.Equal(["Accept", "Return"], task.GetProperty("allowedOutcomes").EnumerateArray()
            .Select(outcome => outcome.GetString()!).ToArray());
        // The record is the step's, with the caller's unreadable fields stripped.
        var record = body.GetProperty("record");
        Assert.Equal(seed.RecordId, record.GetProperty("id").GetGuid());
        Assert.Equal(seed.Entity, record.GetProperty("entity").GetString());
        Assert.False(record.GetProperty("data").TryGetProperty("secret", out _));
    }

    [Fact]
    public async Task Read_only_fields_listed()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        // Write is granted on the note only; amount and the unreadable secret are read-only.
        Assert.Equal([Note], body.GetProperty("writableFields").EnumerateArray()
            .Select(field => field.GetString()!).ToArray());
        Assert.False(body.GetProperty("record").GetProperty("data").TryGetProperty("secret", out _));
        Assert.Equal(1200, body.GetProperty("record").GetProperty("data").GetProperty("amount").GetInt32());
    }

    [Fact]
    public async Task Hidden_step_field_is_not_in_the_task()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"amount":"hidden","salary":"hidden"}""");

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(body.GetProperty("record").GetProperty("data").TryGetProperty("amount", out _));
        Assert.False(body.GetProperty("record").GetProperty("data").TryGetProperty("salary", out _));
        Assert.DoesNotContain("\"amount\"", body.GetProperty("formSchema").GetRawText());
        Assert.DoesNotContain("\"salary\"", body.GetProperty("formSchema").GetRawText());
        Assert.Equal("Filed", body.GetProperty("record").GetProperty("data").GetProperty(Note).GetString());
        Assert.Equal([Note], body.GetProperty("writableFields").EnumerateArray()
            .Select(field => field.GetString()!).ToArray());
    }

    [Fact]
    public async Task Read_step_field_is_not_writable()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"note":"read"}""");

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Filed", body.GetProperty("record").GetProperty("data").GetProperty(Note).GetString());
        Assert.Empty(body.GetProperty("writableFields").EnumerateArray());
    }

    [Fact]
    public async Task Write_to_read_only_step_field_is_refused()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"note":"read"}""");

        using var completed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Refused" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, completed.StatusCode);
        var body = JsonDocument.Parse(await completed.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_writable_on_step", body.GetProperty("error").GetString());
        Assert.Equal(Note, body.GetProperty("field").GetString());

        using var saved = await SendAsync(browser, seed.TaskId, "save", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            data = new { note = "Draft refused" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, saved.StatusCode);
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Filed:1", await LoadRecordStateAsync(seed.RecordId));
    }

    [Fact]
    public async Task Write_to_hidden_step_field_is_refused()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"note":"hidden"}""");

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Must never land" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_writable_on_step", body.GetProperty("error").GetString());
        Assert.Equal(Note, body.GetProperty("field").GetString());
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Filed:1", await LoadRecordStateAsync(seed.RecordId));
    }

    [Fact]
    public async Task Step_write_cannot_widen_role_read_only()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"amount":"write"}""");

        using var step = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, step.StatusCode);
        var body = JsonDocument.Parse(await step.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal([Note], body.GetProperty("writableFields").EnumerateArray()
            .Select(field => field.GetString()!).ToArray());

        using var refused = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { amount = 5000, note = "ok" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_writable_on_step", error.GetProperty("error").GetString());
        Assert.Equal("amount", error.GetProperty("field").GetString());
        Assert.Equal(1200, await ScalarAsync<int>(
            "SELECT (data->>'amount')::int FROM records.business_records WHERE id = $1", seed.RecordId));
    }

    [Fact]
    public async Task Hidden_step_field_not_in_history_or_receipt()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync(fieldAccess: """{"salary":"hidden"}""", submissionPoint: true);

        using var completed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Approved" },
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var submissionNo = JsonDocument.Parse(await completed.Content.ReadAsStringAsync()).RootElement
            .GetProperty("receipt").GetProperty("submissionNo").GetInt32();

        using var taskView = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, taskView.StatusCode);
        var taskBody = JsonDocument.Parse(await taskView.Content.ReadAsStringAsync()).RootElement;
        Assert.False(taskBody.GetProperty("record").GetProperty("data").TryGetProperty("salary", out _));
        Assert.DoesNotContain("\"salary\"", taskBody.GetProperty("formSchema").GetRawText());

        using var history = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/history"));
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        Assert.Single(JsonDocument.Parse(await history.Content.ReadAsStringAsync()).RootElement
            .GetProperty("entries").EnumerateArray());

        using var receipt = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/records/{seed.Entity}/{seed.RecordId}/submissions/{submissionNo}"));
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        var receiptData = JsonDocument.Parse(await receipt.Content.ReadAsStringAsync()).RootElement
            .GetProperty("data");
        Assert.Equal("Approved", receiptData.GetProperty(Note).GetString());
        Assert.False(receiptData.TryGetProperty("salary", out _));
    }

    [Fact]
    public async Task Disallowed_outcome_is_400()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Approve",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("outcome_not_allowed", body.GetProperty("error").GetString());
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Complete_with_field_not_on_form_is_400()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { ssn = "123-45-6789" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_on_step_form", body.GetProperty("error").GetString());
        Assert.Equal("ssn", body.GetProperty("field").GetString());
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Invalid_completion_keeps_task_open()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = 12 },
        });

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, text);
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Filed:1", await LoadRecordStateAsync(seed.RecordId));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Completion_commits_together()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Filed by step" },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, body.GetProperty("revision").GetInt32());
        Assert.True(body.GetProperty("processing").GetBoolean());
        // The record write, the completion and the resume request are all committed.
        Assert.Equal("Filed by step:2", await LoadRecordStateAsync(seed.RecordId));
        Assert.Equal("Completed:2:Accept", await ScalarAsync<string>(
            $"SELECT state || ':' || revision || ':' || outcome FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Accept:Pending", await ScalarAsync<string>(
            $"SELECT outcome || ':' || state FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Save_and_complete_drop_the_Forms_button_value()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        // The Studio's builder saves a submit button, and Form.io submits its value with the
        // step data. A button is not an input, so it is neither stored nor "not on the Form".
        using var saved = await SendAsync(browser, seed.TaskId, "save", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            data = new { note = "Draft note", submit = true },
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("Draft note:2", await LoadRecordStateAsync(seed.RecordId));

        using var completed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 2,
            outcome = "Accept",
            data = new { note = "Filed by step", submit = false },
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal("Filed by step:3", await LoadRecordStateAsync(seed.RecordId));
        Assert.DoesNotContain("submit", await ScalarAsync<string>(
            $"SELECT data::text FROM records.business_records WHERE id = '{seed.RecordId}'"));
    }

    [Fact]
    public async Task Save_progress_keeps_task_open()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await SendAsync(browser, seed.TaskId, "save", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            data = new { note = "Draft note" },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, body.GetProperty("revision").GetInt32());
        Assert.Equal("Pending", body.GetProperty("state").GetString());
        Assert.Equal("Draft note:2", await LoadRecordStateAsync(seed.RecordId));
        Assert.Equal("Pending:2", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        // Saving progress never resumes the Workflow.
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Direct_put_while_task_open_is_409()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var response = await PutRecordAsync(browser, seed, 1, new { note = "Direct write" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("record_in_workflow", body.GetProperty("error").GetString());
        Assert.Equal("Filed:1", await LoadRecordStateAsync(seed.RecordId));
    }

    [Fact]
    public async Task Direct_put_after_completion_is_refused()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();
        using var completed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Filed by step" },
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        using var response = await PutRecordAsync(browser, seed, 2, new { note = "Direct write" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("record_in_workflow", body.GetProperty("error").GetString());
        Assert.Equal("Filed by step:2", await LoadRecordStateAsync(seed.RecordId));
    }

    [Fact]
    public async Task Distinct_actor_still_applies()
    {
        using var browser = await LoginAsync();
        var actor = await ActorIdAsync();
        var seed = await SeedAsync(excludedActorId: actor);

        using var save = await SendAsync(browser, seed.TaskId, "save", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            data = new { note = "Not allowed" },
        });
        Assert.Equal(HttpStatusCode.Forbidden, save.StatusCode);
        Assert.Equal("distinct_actor",
            JsonDocument.Parse(await save.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

        using var complete = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.Forbidden, complete.StatusCode);
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal("Filed:1", await LoadRecordStateAsync(seed.RecordId));
    }

    // #177: the Approver sees a field they may read but not write (amount), and completes
    // with the one field they may write (note). The server re-checks writable fields.
    [Fact]
    public async Task Review_step_with_readable_unwritable_field_completes()
    {
        using var browser = await LoginAsync();
        var seed = await SeedAsync();

        using var step = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, step.StatusCode);
        var body = JsonDocument.Parse(await step.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1200, body.GetProperty("record").GetProperty("data").GetProperty("amount").GetInt32());
        Assert.DoesNotContain("amount", body.GetProperty("writableFields").EnumerateArray()
            .Select(field => field.GetString()!).ToArray());

        using var completed = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
            data = new { note = "Approved" },
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal("Approved:2", await LoadRecordStateAsync(seed.RecordId));
        Assert.Equal(1200, await ScalarAsync<int>(
            "SELECT (data->>'amount')::int FROM records.business_records WHERE id = $1", seed.RecordId));
    }

    // #177: opening a task on the platform host (another Application's task) is audited once
    // per BFF session and task; a refresh never repeats the record.
    [Fact]
    public async Task Opening_a_foreign_task_is_audited_once()
    {
        var platform = new Uri($"https://{BffLoginFixture.PlatformDomain}");
        using var browser = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(browser, new Uri(platform, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword)).LoggedIn);
        var seed = await SeedAsync();
        var before = await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'human_task.opened' AND details->>'humanTaskId' = $1",
            seed.TaskId.ToString());

        using var first = await browser.GetAsync(new Uri(platform,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(before + 1, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'human_task.opened' AND details->>'humanTaskId' = $1",
            seed.TaskId.ToString()));

        using var second = await browser.GetAsync(new Uri(platform,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(before + 1, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'human_task.opened' AND details->>'humanTaskId' = $1",
            seed.TaskId.ToString()));
    }

    // #447: a holder of the task's Escalation Application Role opens an Escalated task and
    // reassigns it (audited); anyone else, and any non-Escalated task, still needs the
    // 'reassign' permission. The escalation role cannot complete the task itself.
    [Fact]
    public async Task Escalation_holder_opens_and_reassigns()
    {
        using var holder = await LoginAsync();
        var holderId = await ActorIdAsync();
        var seed = await SeedAsync();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var targetId = await fixture.Realm.GetUserIdAsync("ahmed.mahmoud");
        await access.GrantMembershipAsync(seed.ApplicationId, targetId, false, false);
        var escalationRole = $"supervisor-{Guid.NewGuid():N}";
        await access.DefineRoleAsync(seed.ApplicationId, escalationRole);
        await access.GrantRoleToUserAsync(seed.ApplicationId, escalationRole, holderId);
        await ExecuteAsync(
            """
            UPDATE workflows.human_tasks
            SET state = 'Escalated', assignee_id = NULL, assignment_role = 'step-clerk',
                claimed_by = NULL, escalation_role = $3
            WHERE id = $1 AND application_id = $2
            """, seed.TaskId, seed.ApplicationId, escalationRole);
        var queued = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, name, state, assignment_role, assignment_rule,
                 workflow_instance_id, activity_id, escalation_role, allowed_outcomes)
            VALUES ($1, $2, 'Review disclosure', 'Queued', 'step-clerk', 'role', $3, 'activity-1', $4, '{Accept}')
            """, queued, seed.ApplicationId, $"instance-{queued:N}", escalationRole);

        using var target = fixture.CreateBrowser();
        Assert.True((await KeycloakBrowser.TryLoginAsync(target, new Uri(HrOrigin, "/bff/login"),
            "ahmed.mahmoud", "ahmed-dev-only")).LoggedIn);

        // A Member without the escalation role gets the same 404 and 403 as before.
        using var targetOpen = await target.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.NotFound, targetOpen.StatusCode);
        using var targetReassign = await SendAsync(target, seed.TaskId, "reassign", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            assigneeId = targetId,
            reason = "Not mine",
        });
        Assert.Equal(HttpStatusCode.Forbidden, targetReassign.StatusCode);
        using var targetAssignable = await target.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}/assignable?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.Forbidden, targetAssignable.StatusCode);

        // The escalation role cannot complete the Escalated task directly, nor reassign a
        // task that is not Escalated.
        using var directComplete = await SendAsync(holder, seed.TaskId, "complete", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.Forbidden, directComplete.StatusCode);
        using var queuedReassign = await SendAsync(holder, queued, "reassign", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            assigneeId = targetId,
            reason = "Not escalated",
        });
        Assert.Equal(HttpStatusCode.Forbidden, queuedReassign.StatusCode);
        using var queuedAssignable = await holder.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{queued}/assignable?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.Forbidden, queuedAssignable.StatusCode);

        using var opened = await holder.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.Equal("Escalated", JsonDocument.Parse(await opened.Content.ReadAsStringAsync())
            .RootElement.GetProperty("task").GetProperty("state").GetString());
        using var assignable = await holder.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}/assignable?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, assignable.StatusCode);

        using var reassigned = await SendAsync(holder, seed.TaskId, "reassign", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            assigneeId = targetId,
            reason = "Escalation cover",
        });
        Assert.Equal(HttpStatusCode.OK, reassigned.StatusCode);
        Assert.Equal("Pending:2", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.True(await ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM audit.audit_records
                           WHERE event_type = 'human_task.reassigned'
                             AND details->>'humanTaskId' = $1)
            """, seed.TaskId.ToString()));
        using var completed = await SendAsync(target, seed.TaskId, "complete", new
        {
            applicationId = seed.ApplicationId,
            revision = 2,
            outcome = "Accept",
        });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal("Completed:3", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
    }

    private const string GridRowId = "a1f4a4a4-1111-4444-8444-000000000001";
    private const string GridModel =
        """{"fields":[{"name":"lines","type":"list","maxRows":5,"fields":[{"name":"sku","type":"string"},{"name":"amount","type":"number"},{"name":"note","type":"string"}]}]}""";

    private static string GridForm(string entity) =>
        $$"""
        {"title":"v1","entity":"{{entity}}","components":[
          {"type":"datagrid","key":"lines","validate":{"minLength":0,"maxLength":5},"components":[
            {"type":"textfield","key":"sku","label":"SKU"},
            {"type":"number","key":"amount","label":"Amount"},
            {"type":"textfield","key":"note","label":"Note"}
          ]}
        ]}
        """;

    private async Task GrantGridAsync(StepSeed seed, params string[] writable)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        foreach (var field in new[] { "lines", "lines.sku", "lines.amount", "lines.note" })
        {
            await access.GrantPermissionAsync(seed.ApplicationId, "step-clerk", "read", seed.Entity, field);
            if (writable.Contains(field))
                await access.GrantPermissionAsync(seed.ApplicationId, "step-clerk", "write", seed.Entity, field);
        }
    }

    [Fact]
    public async Task Grid_step_returns_hidden_removed_read_and_writable_child_fields()
    {
        using var browser = await LoginAsync();
        const string entity = "StepGridHidden";
        var seed = await SeedAsync(
            modelOverride: GridModel,
            formOverride: GridForm(entity),
            recordData: $$"""{"lines":[{"_rowId":"{{GridRowId}}","sku":"A","amount":10,"note":"secret"}]}""",
            entityOverride: entity,
            fieldAccess: """{"lines":"write","lines.amount":"read","lines.note":"hidden"}""");
        await GrantGridAsync(seed, "lines", "lines.sku", "lines.amount", "lines.note");

        using var response = await browser.GetAsync(new Uri(HrOrigin,
            $"/api/tasks/{seed.TaskId}?applicationId={seed.ApplicationId}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var data = body.GetProperty("record").GetProperty("data");
        var row = data.GetProperty("lines")[0];
        Assert.Equal("A", row.GetProperty("sku").GetString());
        Assert.Equal(10, row.GetProperty("amount").GetInt32());
        Assert.False(row.TryGetProperty("note", out _));
        Assert.Equal(GridRowId, row.GetProperty("_rowId").GetString());
        Assert.DoesNotContain("\"note\"", body.GetProperty("formSchema").GetRawText());
        Assert.Equal(["lines", "lines.sku"], body.GetProperty("writableFields").EnumerateArray()
            .Select(field => field.GetString()!).ToArray());
    }

    [Fact]
    public async Task Grid_child_changed_without_step_write_is_refused_on_save_and_complete()
    {
        using var browser = await LoginAsync();
        const string entity = "StepGridRefuse";
        var seed = await SeedAsync(
            modelOverride: GridModel,
            formOverride: GridForm(entity),
            recordData: $$"""{"lines":[{"_rowId":"{{GridRowId}}","sku":"A","amount":10,"note":"secret"}]}""",
            entityOverride: entity,
            fieldAccess: """{"lines":"write","lines.amount":"read"}""");
        await GrantGridAsync(seed, "lines", "lines.sku", "lines.amount", "lines.note");

        // An unchanged resent amount with a changed sku is not a write to the read-only cell.
        using var saved = await SendAsync(browser, seed.TaskId, "save", new
        {
            applicationId = seed.ApplicationId,
            revision = 1,
            data = new
            {
                lines = new[]
                {
                    new { _rowId = GridRowId, sku = "B", amount = 10, note = "secret" },
                },
            },
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Contains("\"sku\": \"B\"", await ScalarAsync<string>(
            $"SELECT data::text FROM records.business_records WHERE id = '{seed.RecordId}'"));

        var changed = new
        {
            applicationId = seed.ApplicationId,
            revision = 2,
            data = new
            {
                lines = new[]
                {
                    new { _rowId = GridRowId, sku = "B", amount = 99, note = "secret" },
                },
            },
        };
        using var saveRefused = await SendAsync(browser, seed.TaskId, "save", changed);
        Assert.Equal(HttpStatusCode.BadRequest, saveRefused.StatusCode);
        var saveBody = JsonDocument.Parse(await saveRefused.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_writable_on_step", saveBody.GetProperty("error").GetString());
        Assert.Equal("lines.amount", saveBody.GetProperty("field").GetString());

        using var completeRefused = await CompleteAsync(browser, seed, new
        {
            applicationId = seed.ApplicationId,
            revision = 2,
            outcome = "Accept",
            data = changed.data,
        });
        Assert.Equal(HttpStatusCode.BadRequest, completeRefused.StatusCode);
        var completeBody = JsonDocument.Parse(await completeRefused.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("field_not_writable_on_step", completeBody.GetProperty("error").GetString());
        Assert.Equal("lines.amount", completeBody.GetProperty("field").GetString());
        Assert.Equal(10, await ScalarAsync<int>(
            $"SELECT (data->'lines'->0->>'amount')::int FROM records.business_records WHERE id = '{seed.RecordId}'"));
        Assert.Equal("Pending:2", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
    }

    [Fact]
    public async Task Grid_hidden_child_right_and_wrong_guesses_are_refused_alike()
    {
        using var browser = await LoginAsync();
        const string entity = "StepGridGuess";
        var seed = await SeedAsync(
            modelOverride: GridModel,
            formOverride: GridForm(entity),
            recordData: $$"""{"lines":[{"_rowId":"{{GridRowId}}","sku":"A","amount":10,"note":"secret"}]}""",
            entityOverride: entity,
            fieldAccess: """{"lines":"write","lines.amount":"hidden"}""");
        await GrantGridAsync(seed, "lines", "lines.sku", "lines.amount", "lines.note");

        foreach (var guess in new[] { 10, 99 })
        {
            var body = new
            {
                lines = new[]
                {
                    new { _rowId = GridRowId, sku = "A", amount = guess, note = "secret" },
                },
            };
            using var saved = await SendAsync(browser, seed.TaskId, "save", new
            {
                applicationId = seed.ApplicationId,
                revision = 1,
                data = body,
            });
            Assert.Equal(HttpStatusCode.BadRequest, saved.StatusCode);
            var saveBody = JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("field_not_writable_on_step", saveBody.GetProperty("error").GetString());
            Assert.Equal("lines.amount", saveBody.GetProperty("field").GetString());

            using var completed = await CompleteAsync(browser, seed, new
            {
                applicationId = seed.ApplicationId,
                revision = 1,
                outcome = "Accept",
                data = body,
            });
            Assert.Equal(HttpStatusCode.BadRequest, completed.StatusCode);
            var completeBody = JsonDocument.Parse(await completed.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("field_not_writable_on_step", completeBody.GetProperty("error").GetString());
            Assert.Equal("lines.amount", completeBody.GetProperty("field").GetString());
        }
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{seed.TaskId}'"));
        Assert.Equal(10, await ScalarAsync<int>(
            $"SELECT (data->'lines'->0->>'amount')::int FROM records.business_records WHERE id = '{seed.RecordId}'"));
    }

    private sealed record StepSeed(Guid ApplicationId, string Entity, string FormKey, Guid RecordId, Guid TaskId);

    private async Task<HttpClient> LoginAsync()
    {
        var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(HrOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        return browser;
    }

    // Seeds the hr Application with a Data Model, a Form Version and a second Release that
    // pins a newer Form, then a task pinned to the first Version and one Business Record.
    private async Task<StepSeed> SeedAsync(bool publishSecondForm = false, Guid? excludedActorId = null,
        string? fieldAccess = null, bool submissionPoint = false, string? modelOverride = null,
        string? formOverride = null, string? recordData = null, string? entityOverride = null)
    {
        var actor = await ActorIdAsync();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = actor;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var entity = entityOverride ?? "Step" + suffix;
        var formKey = "step-form-" + suffix;
        var model = modelOverride
            ?? """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"},{"name":"secret","type":"string"},{"name":"salary","type":"number"}]}""";

        // Direct Definition Versions and Release rows keep this suite independent of Publish
        // validation; the validator and the Publish path have their own tests.
        var modelVersion = await InsertDefinitionAsync(hr, DefinitionKind.DataModel, entity, 1, model, adminSub);
        await ExecuteAsync(
            "INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by) " +
            "VALUES ($1, $2, $3, $4::jsonb, $5) ON CONFLICT DO NOTHING",
            hr, entity, modelVersion, model, adminSub);

        var formVersion = await InsertDefinitionAsync(hr, DefinitionKind.Form, formKey, 1,
            formOverride ?? Form(entity, "v1"), adminSub);
        await PinReleaseAsync(hr, adminSub, (DefinitionKind.Form, formKey, formVersion),
            (DefinitionKind.DataModel, entity, modelVersion));
        if (publishSecondForm)
        {
            var second = await InsertDefinitionAsync(hr, DefinitionKind.Form, formKey, 2,
                Form(entity, "v2"), adminSub);
            await PinReleaseAsync(hr, adminSub, (DefinitionKind.Form, formKey, second),
                (DefinitionKind.DataModel, entity, modelVersion));
        }

        // Runtime permissions are granted after the last Release: a Publish materialises the
        // Release's RolePermissions and would clear a grant that no Release carries.
        await access.GrantMembershipAsync(hr, actor, creator: false, reviewer: false);
        await access.DefineRoleAsync(hr, "step-clerk");
        await access.GrantPermissionAsync(hr, "step-clerk", "read", entity);
        foreach (var field in new[] { "amount", Note, "salary" })
            await access.GrantPermissionAsync(hr, "step-clerk", "read", entity, field);
        await access.GrantPermissionAsync(hr, "step-clerk", "write", entity, Note);
        await access.GrantRoleToUserAsync(hr, "step-clerk", actor);

        var recordId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO records.business_records (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, $3, $5::jsonb, 1, $4)
            """, recordId, hr, entity, modelVersion,
            recordData ?? """{"amount":1200,"note":"Filed","secret":"hidden","salary":9500}""");
        var taskId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes, excluded_actor_ids,
                 field_access, submission_point)
            VALUES ($1, $2, $3, 'Review disclosure', 'Pending', $4, 'activity-1', 'execution-1',
                    $5, $6, $7, '{Accept,Return}', $8, $9::jsonb, $10)
            """, taskId, hr, actor, $"instance-{taskId:N}", formKey, formVersion, recordId,
            excludedActorId is null ? [] : new[] { excludedActorId.Value }, fieldAccess ?? "{}", submissionPoint);
        return new StepSeed(hr, entity, formKey, recordId, taskId);
    }

    private async Task<int> InsertDefinitionAsync(Guid applicationId, DefinitionKind kind, string key,
        int version, string content, Guid actor)
    {
        await ExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, $2, $3, $4, $4, $5::jsonb, $6)
            ON CONFLICT DO NOTHING
            """, applicationId, kind.ToString(), key, version, content, actor);
        return version;
    }

    // Appends a Release that pins one Version per Definition, keeping every Definition the
    // previous active Release carried, and activates it.
    private async Task PinReleaseAsync(Guid applicationId, Guid actor,
        params (DefinitionKind Kind, string Key, int Version)[] pins)
    {
        var current = await ScalarAsync<string?>(
            """
            SELECT r.manifest::text FROM applications.releases r
            JOIN applications.applications a ON a.id = r.application_id AND a.active_release = r.release_no
            WHERE r.application_id = $1
            """, applicationId);
        var manifest = current is null
            ? new JsonObject { ["schemaVersion"] = "2", ["definitions"] = new JsonArray(), ["workflows"] = new JsonArray() }
            : JsonNode.Parse(current)!.AsObject();
        var definitions = manifest["definitions"]!.AsArray();
        foreach (var pin in pins)
        {
            var existing = definitions.FirstOrDefault(entry =>
                entry!["kind"]!.GetValue<string>() == pin.Kind.ToString()
                && entry["key"]!.GetValue<string>() == pin.Key);
            if (existing is not null)
                definitions.Remove(existing);
            definitions.Add(new JsonObject
            {
                ["kind"] = pin.Kind.ToString(),
                ["key"] = pin.Key,
                ["version"] = pin.Version,
            });
        }
        var releaseNo = await ScalarAsync<int>(
            "SELECT coalesce(max(release_no), 0) + 1 FROM applications.releases WHERE application_id = $1",
            applicationId);
        await ExecuteAsync(
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, $2, $3::jsonb, $4)
            """, applicationId, releaseNo, manifest.ToJsonString(), actor);
        await ExecuteAsync(
            """
            UPDATE applications.applications
            SET active_release = $2, activation_seq = activation_seq + 1
            WHERE id = $1
            """, applicationId, releaseNo);
    }

    private static string Form(string entity, string version) =>
        $$"""
        {"title":"{{version}}","name":"Disclosure","entity":"{{entity}}","components":[
          {"type":"number","key":"amount","label":"Amount"},
          {"type":"textfield","key":"note","label":"Note"},
          {"type":"textfield","key":"secret","label":"Secret"},
          {"type":"number","key":"salary","label":"Salary"},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;

    private Task<string> LoadRecordStateAsync(Guid recordId) => ScalarAsync<string>(
        "SELECT data->>'note' || ':' || revision FROM records.business_records WHERE id = $1", recordId);

    private Task<HttpResponseMessage> CompleteAsync(HttpClient browser, StepSeed seed, object body)
        => SendAsync(browser, seed.TaskId, "complete", body);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, Guid taskId, string action,
        object body)
    {
        using var csrf = await browser.GetAsync(new Uri(HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(HrOrigin, $"/api/tasks/{taskId}/{action}"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PutRecordAsync(HttpClient browser, StepSeed seed,
        int revision, object data)
    {
        using var csrf = await browser.GetAsync(new Uri(HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(HrOrigin, $"/api/records/{seed.Entity}/{seed.RecordId}"))
        {
            Content = JsonContent.Create(new { revision, data }),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<Guid> ActorIdAsync() => Guid.Parse(await ScalarAsync<string>(
        """
        SELECT actor FROM audit.audit_records
        WHERE event_type = 'login' AND details->>'username' = $1
        ORDER BY seq DESC LIMIT 1
        """, KeycloakRealm.Username));

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
