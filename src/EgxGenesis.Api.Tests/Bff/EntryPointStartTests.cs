using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#178 over HTTP and the real worker module: a Business User starts an Entry Point's
/// Workflow exactly once, from the active Release, with a record linked by CorrelationId; one
/// startId is one record and one instance even on a double-click or a crash; a caller without
/// the start permission gets 403 and nothing is written.</summary>
[Collection("Postgres")]
public sealed class EntryPointStartTests(EntryPointStartFixture fixture)
    : IClassFixture<EntryPointStartFixture>, IAsyncLifetime
{
    private static readonly Uri HrOrigin = BffLoginFixture.HrOrigin;

    public async Task InitializeAsync() => await fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record StartBody(Guid StartId, Guid RecordId);

    [Fact]
    public async Task Start_links_record_and_instance()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();

        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId, data = new { amount = 100, reason = "disclosure" } });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var outcome = await ReadAsync<StartBody>(response);
        Assert.Equal(startId, outcome.StartId);
        Assert.NotEqual(Guid.Empty, outcome.RecordId);
        // The API only reserved the start. The worker's 0.2s poll may already hold the
        // claim, so Reserved and Starting are both fine; Started is not (we have not run it).
        Assert.Contains(await StartStateAsync(startId), new[] { "Reserved", "Starting" });

        // Either this call or the worker's poll starts it; wait for the commit.
        await fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId);
        await Eventually.WaitAsync(async () => await StartStateAsync(startId) == "Started", "the start to finish");
        var instance = await fixture.StartInstanceIdAsync(startId);
        Assert.NotNull(instance);
        // The record and the instance are linked by CorrelationId, and the row names them.
        var instances = await fixture.InstancesAsync($"{outcome.RecordId}:{startId}");
        Assert.Single(instances);
        Assert.Equal(instance, instances[0].Id);
        Assert.Equal("Finished", instances[0].State);
        var linked = await fixture.AdminQueryAsync(
            """
            SELECT instance_id, definition_key, release_no, record_id, started_by
            FROM workflows.workflow_instances WHERE application_id = $1 AND instance_id = $2
            """, reader => (Instance: reader.GetString(0), Key: reader.GetString(1),
                Release: reader.GetInt32(2), Record: reader.GetGuid(3), StartedBy: reader.GetString(4)),
            fixture.Application.Id, instance);
        var row = Assert.Single(linked);
        Assert.Equal(instance, row.Instance);
        Assert.Equal(fixture.WorkflowKey, row.Key);
        Assert.Equal(1, row.Release);
        Assert.Equal(outcome.RecordId, row.Record);
        Assert.Equal(fixture.ActorId.ToString(), row.StartedBy);
        Assert.Equal(100, await fixture.ScalarAsync<int>(
            "SELECT (data->>'amount')::int FROM records.business_records WHERE id = $1", outcome.RecordId));
    }

    [Fact]
    public async Task Start_sends_Form_io_day_and_datetime_values_unchanged()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();

        // What Form.io submits: a day is MM/DD/YYYY, a datetime is ISO-8601 with an offset.
        // The server validates those Form.io formats and Records stores the canonical values.
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new
            {
                startId,
                data = new
                {
                    amount = 100,
                    reason = "disclosure",
                    incidentDate = "03/09/2026",
                    occurredAt = "2026-03-09T14:30:00+02:00",
                },
            });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var outcome = await ReadAsync<StartBody>(response);
        var stored = await fixture.ScalarAsync<string>(
            "SELECT data::text FROM records.business_records WHERE id = $1", outcome.RecordId);
        Assert.Contains("\"incidentDate\": \"2026-03-09\"", stored);
        Assert.Contains("\"occurredAt\": \"2026-03-09T12:30:00Z\"", stored);
    }

    [Fact]
    public async Task Start_without_a_dropped_empty_day_succeeds()
    {
        using var browser = await LoginAsync();

        // Form.io's empty day is 00/00/0000 (a partial one is 00/14/2026); sent as-is, the
        // server refuses it because a Data Model date is YYYY-MM-DD.
        using var placeholder = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "empty date", incidentDate = "00/00/0000" } });
        Assert.Equal(HttpStatusCode.BadRequest, placeholder.StatusCode);

        // The Runtime drops it, so an optional date field is absent from the payload the
        // server gets and the start succeeds.
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "no date" } });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var outcome = await ReadAsync<StartBody>(response);
        var stored = await fixture.ScalarAsync<string>(
            "SELECT data::text FROM records.business_records WHERE id = $1", outcome.RecordId);
        Assert.DoesNotContain("incidentDate", stored);
    }

    [Fact]
    public async Task Start_drops_the_Forms_button_value_and_still_refuses_a_real_unknown_key()
    {
        using var browser = await LoginAsync();

        // The Studio's builder saves a submit button, and Form.io submits its value with the
        // data. A button is not an input, so it is not record data; a truly unknown key is.
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "button", submit = true } });
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var outcome = await ReadAsync<StartBody>(response);
        var stored = await fixture.ScalarAsync<string>(
            "SELECT data::text FROM records.business_records WHERE id = $1", outcome.RecordId);
        Assert.DoesNotContain("submit", stored);

        using var refused = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, submit = true, bogus = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_data", body.GetProperty("error").GetString());
        Assert.Equal("Unknown field.", body.GetProperty("errors").GetProperty("bogus").GetString());
    }

    [Fact]
    public async Task Same_start_id_twice_creates_one_record_and_one_instance()
    {
        using var clerk = await LoginAsync();
        using var retry = await LoginAsync();
        var startId = Guid.NewGuid();
        var body = new { startId, data = new { amount = 100, reason = "disclosure" } };

        var responses = await Task.WhenAll(
            StartAsync(clerk, EntryPointStartFixture.EntryPointKey, body),
            StartAsync(retry, EntryPointStartFixture.EntryPointKey, body));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var first = await ReadAsync<StartBody>(responses[0]);
        var second = await ReadAsync<StartBody>(responses[1]);
        Assert.Equal(first, second);
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM workflows.workflow_starts"));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM records.business_records"));

        await fixture.Processor.ProcessPendingAsync();
        // The worker's 0.2s start poll may hold the claim while the instance is being
        // created; wait for its commit instead of reading between the claim and the write.
        await Eventually.WaitAsync(async () =>
                (await fixture.InstancesAsync($"{first.RecordId}:{startId}")).Count == 1,
            "the start's Workflow Instance");
        Assert.Single(await fixture.InstancesAsync($"{first.RecordId}:{startId}"));
        // The start row records its instance id after the instance commits.
        await Eventually.WaitAsync(async () => await fixture.StartInstanceIdAsync(startId) is not null,
            "the start's instance id");
        Assert.Equal(1L, await fixture.ScalarAsync<long>(
            "SELECT count(*) FROM workflows.workflow_instances WHERE instance_id = $1",
            await fixture.StartInstanceIdAsync(startId) ?? ""));
    }

    [Fact]
    public async Task Claim_race_one_winner()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var reserved = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId, data = new { amount = 100, reason = "disclosure" } });
        Assert.Equal(HttpStatusCode.Accepted, reserved.StatusCode);
        var outcome = await ReadAsync<StartBody>(reserved);

        var claims = await Task.WhenAll(
            fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId),
            fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId));

        // One Reserved -> Starting UPDATE decides: the loser never touches Elsa.
        Assert.Equal(1, claims.Count(claimed => claimed));
        Assert.Single(await fixture.InstancesAsync($"{outcome.RecordId}:{startId}"));
        Assert.Equal(1L, await fixture.ScalarAsync<long>(
            "SELECT count(*) FROM workflows.workflow_instances WHERE record_id = $1", outcome.RecordId));

        // The sweep sees a Started row, not a claim it may take again.
        await fixture.Starts.ReconcileStartsAsync();
        await fixture.Processor.ProcessPendingAsync();
        Assert.Single(await fixture.InstancesAsync($"{outcome.RecordId}:{startId}"));
    }

    [Fact]
    public async Task Reconcile_adopts_or_starts_once()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId, data = new { amount = 100, reason = "disclosure" } });
        var outcome = await ReadAsync<StartBody>(response);
        Assert.True(await fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId));
        var instance = Assert.Single(await fixture.InstancesAsync($"{outcome.RecordId}:{startId}"));

        // The crash: Elsa committed the instance, but the host died before the Started write.
        await fixture.ExecuteAsync(
            "DELETE FROM workflows.workflow_instances WHERE instance_id = $1", instance.Id);
        await fixture.ExecuteAsync(
            """
            UPDATE workflows.workflow_starts
            SET state = 'Starting', instance_id = NULL, claimed_at = now() - interval '3 minutes'
            WHERE start_id = $1
            """, startId);

        await fixture.Starts.ReconcileStartsAsync();
        // The worker's background sweep may claim the same stale row; wait for either pass's
        // Started write instead of reading between its claim and its update.
        await Eventually.WaitAsync(async () => await fixture.StartInstanceIdAsync(startId) is not null,
            "the reconciled start to record its instance");

        // Adopted by CorrelationId: the same instance, not a second start.
        var reconciled = Assert.Single(await fixture.InstancesAsync($"{outcome.RecordId}:{startId}"));
        Assert.Equal(instance.Id, reconciled.Id);
        Assert.Equal(instance.Id, await fixture.StartInstanceIdAsync(startId));
        Assert.Equal("Started", await StartStateAsync(startId));
        Assert.Equal(1L, await fixture.ScalarAsync<long>(
            "SELECT count(*) FROM workflows.workflow_instances WHERE instance_id = $1", instance.Id));
    }

    [Fact]
    public async Task Start_without_permission_is_403()
    {
        using var browser = await LoginAsync();
        await fixture.ExecuteAsync(
            "DELETE FROM access.role_grants WHERE application_id = $1 AND grantee = $2",
            fixture.Application.Id, fixture.ActorId.ToString());

        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "disclosure" } });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("forbidden", body.GetProperty("error").GetString());
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM workflows.workflow_starts"));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM records.business_records"));
    }

    [Fact]
    public async Task Start_uses_active_release()
    {
        using var browser = await LoginAsync();
        var applications = fixture.Applications;
        using var first = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "release one" } });
        Assert.True(first.StatusCode == HttpStatusCode.Accepted, await first.Content.ReadAsStringAsync());
        var firstOutcome = await ReadAsync<StartBody>(first);
        Assert.Equal(1, await ReleaseOfAsync(firstOutcome.StartId));
        Assert.Equal(1, await RecordModelVersionAsync(firstOutcome.RecordId));

        // Release 2 changes the Form and the Data Model additively; new starts use it.
        var second = await fixture.PublishNextAsync(
            (DefinitionKind.DataModel, EntryPointStartFixture.Entity,
                """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string"},{"name":"notes","type":"string"},{"name":"incidentDate","type":"date"},{"name":"occurredAt","type":"datetime"}]}""", 1),
            (DefinitionKind.Form, EntryPointStartFixture.FormKey,
                """
                {"title":"Disclosure v2","name":"Disclosure","entity":"Disclosure","components":[
                  {"type":"number","key":"amount","label":"Amount","validate":{"required":true}},
                  {"type":"textfield","key":"reason","label":"Reason"},
                  {"type":"textfield","key":"notes","label":"Notes"}
                ]}
                """, 1),
            (DefinitionKind.EntryPoint, EntryPointStartFixture.EntryPointKey,
                $$"""{"formKey":"{{EntryPointStartFixture.FormKey}}","workflowKey":"{{fixture.WorkflowKey}}","recordEntity":"{{EntryPointStartFixture.Entity}}"}""", 1),
            // The new Form writes a field the earlier Release's permissions did not know.
            (DefinitionKind.RolePermissions, "clerk",
                $$"""
                {"permissions":[
                  {"action":"start","entity":"Workflow","field":"{{fixture.WorkflowKey}}"},
                  {"action":"create","entity":"Disclosure","field":""},
                  {"action":"write","entity":"Disclosure","field":"amount"},
                  {"action":"write","entity":"Disclosure","field":"reason"},
                  {"action":"write","entity":"Disclosure","field":"notes"}
                ]}
                """, 1));
        Assert.Equal(2, second);
        using var secondStart = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 200, reason = "release two", notes = "v2" } });
        Assert.True(secondStart.StatusCode == HttpStatusCode.Accepted, await secondStart.Content.ReadAsStringAsync());
        var secondOutcome = await ReadAsync<StartBody>(secondStart);
        Assert.Equal(2, await ReleaseOfAsync(secondOutcome.StartId));
        Assert.Equal(2, await RecordModelVersionAsync(secondOutcome.RecordId));

        // A Rollback changes only new starts: the earlier record keeps its Version.
        Assert.True(await applications.RollbackAsync(fixture.Application.Id, 1));
        using var third = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 300, reason = "back to one" } });
        Assert.True(third.StatusCode == HttpStatusCode.Accepted, await third.Content.ReadAsStringAsync());
        var thirdOutcome = await ReadAsync<StartBody>(third);
        Assert.Equal(1, await ReleaseOfAsync(thirdOutcome.StartId));
        Assert.Equal(1, await RecordModelVersionAsync(thirdOutcome.RecordId));
        Assert.Equal(2, await RecordModelVersionAsync(secondOutcome.RecordId));
    }

    [Fact]
    public async Task Invalid_start_leaves_nothing()
    {
        using var browser = await LoginAsync();

        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { reason = "missing the required amount" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_data", body.GetProperty("error").GetString());
        Assert.True(body.GetProperty("errors").TryGetProperty("amount", out _),
            await response.Content.ReadAsStringAsync());
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM workflows.workflow_starts"));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM records.business_records"));
    }

    [Fact]
    public async Task Start_without_an_optional_file_succeeds()
    {
        using var browser = await LoginAsync();
        Assert.Equal(2, await fixture.PublishNextAsync(
            (DefinitionKind.DataModel, EntryPointStartFixture.Entity,
                """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string"},{"name":"incidentDate","type":"date"},{"name":"occurredAt","type":"datetime"},{"name":"quotation","type":"attachment"}]}""", 1),
            (DefinitionKind.Form, EntryPointStartFixture.FormKey,
                """
                {"title":"Disclosure","name":"Disclosure","entity":"Disclosure","components":[
                  {"type":"number","key":"amount","label":"Amount","validate":{"required":true}},
                  {"type":"attachment","key":"quotation","label":"Quotation"}
                ]}
                """, 1)));

        // #528: what the browser sends when nobody chose a file.
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, quotation = "" } });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        Assert.False(await fixture.ScalarAsync<bool>("SELECT data ? 'quotation' FROM records.business_records"));
    }

    [Fact]
    public async Task Builder_saved_validate_settings_answer_400_not_500()
    {
        using var browser = await LoginAsync();
        // Release 2: the Studio's builder saved the Form with an empty string for every
        // unset numeric setting. A 4-character title still fails its Maximum Length 3.
        Assert.Equal(2, await fixture.PublishNextAsync(
            (DefinitionKind.Form, EntryPointStartFixture.FormKey,
                """
                {"title":"Disclosure","name":"Disclosure","entity":"Disclosure","components":[
                  {"type":"number","key":"amount","label":"Amount","validate":{"required":true}},
                  {"type":"textfield","key":"reason","label":"Reason",
                   "validate":{"required":true,"maxLength":3,"minLength":"","pattern":"","custom":""}}
                ]}
                """, 1)));

        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "Gift" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_data", body.GetProperty("error").GetString());
        Assert.Equal("maxLength", body.GetProperty("errors").GetProperty("reason").GetString());
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM workflows.workflow_starts"));
    }

    [Fact]
    public async Task Start_id_of_another_user_is_not_replayed()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var response = await StartAsync(browser, EntryPointStartFixture.EntryPointKey,
            new { startId, data = new { amount = 100, reason = "clerk" } });
        var clerk = await ReadAsync<StartBody>(response);

        // The same startId is this principal's own attempt, never another caller's row.
        var second = await fixture.Starts.ReserveAsync(fixture.Application.Id, fixture.SecondActorId, [],
            EntryPointStartFixture.EntryPointKey, startId,
            JsonSerializer.SerializeToElement(new { amount = 7, reason = "second" }));

        Assert.Equal(startId, second.StartId);
        Assert.NotEqual(clerk.RecordId, second.RecordId);
        Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM workflows.workflow_starts"));
        Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM records.business_records"));
        Assert.Equal(fixture.SecondActorId, await fixture.ScalarAsync<Guid>(
            "SELECT requester_id FROM workflows.workflow_starts WHERE start_id = $1 AND record_id = $2",
            startId, second.RecordId));
        Assert.Equal(100, await fixture.ScalarAsync<int>(
            "SELECT (data->>'amount')::int FROM records.business_records WHERE id = $1", clerk.RecordId));
    }

    // #542: a Page asks this before it offers a submit. Saving the record of a Form whose
    // Workflow the caller may not start would skip that Workflow.
    [Fact]
    public async Task A_Form_says_which_Entry_Points_the_caller_may_submit_it_to()
    {
        await fixture.PublishNextAsync((DefinitionKind.Form, "loose", """
            {"title":"Loose","name":"Loose","entity":"Disclosure","components":[{"type":"number","key":"amount","label":"Amount"}]}
            """, 0));
        var access = fixture.Bff.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantPermissionAsync(fixture.Application.Id, "clerk", "view", "Form");
        using var browser = await LoginAsync();

        async Task<(string[] EntryPoints, bool StartDenied)> SubmissionAsync(string formKey)
        {
            using var response = await browser.GetAsync(new Uri(HrOrigin, $"/api/runtime/forms/{formKey}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var submission = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
                .RootElement.GetProperty("submission");
            var points = submission.GetProperty("entryPoints").EnumerateArray().ToArray();
            Assert.All(points, point => Assert.Equal(EntryPointStartFixture.Entity, point.GetProperty("recordEntity").GetString()));
            return ([.. points.Select(point => point.GetProperty("key").GetString()!)],
                submission.GetProperty("startDenied").GetBoolean());
        }

        // The sealed Entry Point uses the same Form and is not offered.
        var some = await SubmissionAsync(EntryPointStartFixture.FormKey);
        Assert.Equal([EntryPointStartFixture.EntryPointKey, EntryPointStartFixture.ReviewEntryPointKey], some.EntryPoints);
        Assert.False(some.StartDenied);

        // A Form of no Entry Point saves its record.
        var loose = await SubmissionAsync("loose");
        Assert.Empty(loose.EntryPoints);
        Assert.False(loose.StartDenied);

        await fixture.ExecuteAsync(
            "DELETE FROM access.role_permissions WHERE application_id = $1 AND action = 'start'", fixture.Application.Id);
        var none = await SubmissionAsync(EntryPointStartFixture.FormKey);
        Assert.Empty(none.EntryPoints);
        Assert.True(none.StartDenied);
        Assert.False((await SubmissionAsync("loose")).StartDenied);
    }

    [Fact]
    public async Task Entry_point_list_is_filtered()
    {
        using var browser = await LoginAsync();

        using var response = await browser.GetAsync(new Uri(HrOrigin, "/api/runtime/entry-points"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var items = body.GetProperty("items").EnumerateArray().ToArray();
        // Both startable seeds are listed; the Workflow the Clerk holds no start grant for is not.
        Assert.Equal([EntryPointStartFixture.EntryPointKey, EntryPointStartFixture.ReviewEntryPointKey],
            items.Select(candidate => candidate.GetProperty("key").GetString()!).ToArray());
        var item = items.Single(candidate =>
            candidate.GetProperty("key").GetString() == EntryPointStartFixture.EntryPointKey);
        Assert.Equal(EntryPointStartFixture.FormKey, item.GetProperty("formKey").GetString());
        Assert.Equal(fixture.WorkflowKey, item.GetProperty("workflowKey").GetString());
        Assert.Equal(EntryPointStartFixture.Entity, item.GetProperty("recordEntity").GetString());
    }

    [Fact]
    public async Task Entry_point_publish_is_validated()
    {
        // #358: Publish is a platform-only API, so this browser holds a platform-domain session.
        using var browser = fixture.Bff.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn);
        var access = fixture.Bff.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(fixture.Application.Id, fixture.ActorId, creator: false, reviewer: true);
        var before = await fixture.ActiveReleaseNoAsync();
        await fixture.SaveDraftAsync(DefinitionKind.EntryPoint, "broken", """{"formKey":"disclosure"}""");

        using var csrf = await browser.GetAsync(new Uri(BffLoginFixture.PlatformOrigin, "/bff/csrf"));
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.PlatformOrigin,
                $"/api/design/applications/{fixture.Application.Slug}/publish"))
        {
            Content = JsonContent.Create(new { }),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        using var response = await browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("entry_point_invalid", body.GetProperty("error").GetString());
        Assert.Equal("EntryPoint", body.GetProperty("kind").GetString());
        Assert.Equal(before, await fixture.ActiveReleaseNoAsync());
        Assert.Null(await fixture.Applications.GetDefinitionVersionAsync(fixture.Application.Id,
            DefinitionKind.EntryPoint, "broken", 1));
    }

    [Fact]
    public async Task A_human_task_opened_by_a_start_resumes_in_the_applications_tenant()
    {
        var (startId, outcome, taskId) = await StartReviewAndCompleteTaskAsync();

        // The bookmark and the instance live in the Application's Elsa tenant (#178); the
        // worker's resume must reach that tenant, not only the host's.
        await Eventually.WaitAsync(async () => await ResumeStateAsync(taskId) == "Delivered",
            "the Human Task resume to be delivered");
        await Eventually.WaitAsync(async () =>
                (await fixture.InstancesAsync($"{outcome.RecordId}:{startId}")).Single().State == "Finished",
            "the started instance to finish after the resume");
    }

    [Fact]
    public async Task A_resume_whose_bookmark_is_gone_still_finds_the_instance_tenant()
    {
        var (startId, outcome, taskId) = await StartReviewAndCompleteTaskAsync();
        await Eventually.WaitAsync(async () => await ResumeStateAsync(taskId) == "Delivered",
            "the first Human Task resume to be delivered");
        await Eventually.WaitAsync(async () =>
                (await fixture.InstancesAsync($"{outcome.RecordId}:{startId}")).Single().State == "Finished",
            "the started instance to finish after the first resume");

        // The crash: the resume consumed the bookmark, then the host died before the
        // Delivered write. The next pass finds no bookmark, so the instance row is the only
        // record of its Elsa tenant; a host-tenant lookup would leave the row Pending forever.
        await fixture.ExecuteAsync(
            """
            UPDATE workflows.resume_outbox
            SET state = 'Claimed', claimed_at = now() - interval '3 minutes', failed_attempts = 0
            WHERE human_task_id = $1
            """, taskId);
        await fixture.Worker.Services.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();

        await Eventually.WaitAsync(async () => await ResumeStateAsync(taskId) == "Delivered",
            "the reclaimed resume to be delivered without its bookmark");
    }

    /// <summary>Starts the review Workflow, completes its Human Task and returns the pieces the
    /// two resume tests assert on.</summary>
    private async Task<(Guid StartId, StartBody Outcome, Guid TaskId)> StartReviewAndCompleteTaskAsync()
    {
        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var response = await StartAsync(browser, EntryPointStartFixture.ReviewEntryPointKey,
            new { startId, data = new { amount = 100, reason = "review" } });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var outcome = await ReadAsync<StartBody>(response);

        Assert.True(await fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId));
        var instanceId = await fixture.StartInstanceIdAsync(startId);
        Assert.NotNull(instanceId);
        var taskId = await fixture.ScalarAsync<Guid>(
            "SELECT id FROM workflows.human_tasks WHERE workflow_instance_id = $1", instanceId!);

        var workflows = fixture.Bff.Factory.Services.GetRequiredService<IWorkflows>();
        var completion = await workflows.CompleteTask(fixture.Application.Id, taskId,
            fixture.ActorId, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);
        return (startId, outcome, taskId);
    }

    private Task<string> ResumeStateAsync(Guid taskId) => fixture.ScalarAsync<string>(
        "SELECT state FROM workflows.resume_outbox WHERE human_task_id = $1", taskId);

    private Task<int> ReleaseOfAsync(Guid startId) => fixture.ScalarAsync<int>(
        "SELECT release_no FROM workflows.workflow_starts WHERE start_id = $1", startId);

    private Task<int> RecordModelVersionAsync(Guid recordId) => fixture.ScalarAsync<int>(
        "SELECT data_model_version FROM records.business_records WHERE id = $1", recordId);

    private Task<string> StartStateAsync(Guid startId) => fixture.ScalarAsync<string>(
        "SELECT state FROM workflows.workflow_starts WHERE start_id = $1", startId);

    private async Task<HttpClient> LoginAsync()
    {
        var browser = fixture.Bff.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(HrOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        return browser;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient browser, string key, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(HrOrigin, $"/api/runtime/entry-points/{key}/start"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>())!;
}
