using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.SamplePlugin;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Studio;

/// <summary>
/// #163 / ADR-0056: a Code Plugin ships in the platform image with its manifest; the Studio
/// shows its Activity only for an Application where the Admin enabled it, the Admin's
/// enable/disable is audited, Publish refuses a disabled plugin Activity, and a Release pins
/// the plugin id and version without breaking Rollback.
/// </summary>
[Collection("Postgres")]
public sealed class PluginTests(StudioFixture fixture) : IClassFixture<StudioFixture>
{
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string PluginId = "egx.audit-note";
    private const string PluginVersion = "1.0.0";
    private const string PluginActivity = "EgxGenesis.SamplePlugin.AuditNoteActivity";

    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Activity_visible_only_where_enabled()
    {
        var adminId = await fixture.UserIdAsync(AdminUsername);
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        await applications.SetPluginEnabledAsync(fixture.ApplicationB.Id, adminId, PluginId, false);
        await applications.SetPluginEnabledAsync(fixture.ApplicationA.Id, adminId, PluginId, true);
        try
        {
            var token = await fixture.UserTokenAsync(AdminUsername, AdminPassword);
            using var enabled = await fixture.SendApiAsync(fixture.ApplicationA, token,
                HttpMethod.Get, "/descriptors/activities");
            Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
            Assert.Contains(PluginActivity, await enabled.Content.ReadAsStringAsync());

            using var disabled = await fixture.SendApiAsync(fixture.ApplicationB, token,
                HttpMethod.Get, "/descriptors/activities");
            Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
            Assert.DoesNotContain(PluginActivity, await disabled.Content.ReadAsStringAsync());
        }
        finally
        {
            await applications.SetPluginEnabledAsync(fixture.ApplicationA.Id, adminId, PluginId, false);
            await applications.SetPluginEnabledAsync(fixture.ApplicationB.Id, adminId, PluginId, false);
        }
    }

    [Fact]
    public async Task Enable_disable_audited()
    {
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        var adminId = await fixture.UserIdAsync(AdminUsername);
        var application = await CreateApplicationAsync(applications, "Plugin Admin");
        var marker = await PluginDb.ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

        using var browser = fixture.Bff.CreateBrowser();
        await fixture.LoginPlatformAsync(browser, AdminUsername, AdminPassword);

        using var listed = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var initial = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()).RootElement
            .GetProperty("plugins").EnumerateArray()
            .Single(plugin => plugin.GetProperty("id").GetString() == PluginId);
        Assert.Equal(PluginVersion, initial.GetProperty("version").GetString());
        Assert.Equal("MIT", initial.GetProperty("licence").GetString());
        Assert.False(initial.GetProperty("enabled").GetBoolean());

        using var enabled = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/{PluginId}"),
            new { enabled = true });
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.Equal(1L, await PluginDb.ScalarAsync<long>(
            """
            SELECT count(*) FROM applications.enabled_plugins
            WHERE application_id = $1 AND plugin_id = $2 AND plugin_version = $3 AND enabled_by = $4
            """, application.Id, PluginId, PluginVersion, adminId));
        var enabledEvents = await AuditEventsAsync(marker, "plugin.enabled");
        var enabledEvent = Assert.Single(enabledEvents);
        Assert.Equal(adminId.ToString(), enabledEvent.Actor);
        Assert.Equal(application.Id.ToString(), enabledEvent.Application);
        Assert.Equal(PluginId, enabledEvent.Plugin);
        Assert.Equal(PluginVersion, enabledEvent.Version);

        using var afterEnable = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins"));
        Assert.True(JsonDocument.Parse(await afterEnable.Content.ReadAsStringAsync()).RootElement
            .GetProperty("plugins").EnumerateArray()
            .Single(plugin => plugin.GetProperty("id").GetString() == PluginId)
            .GetProperty("enabled").GetBoolean());

        using var disabled = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/{PluginId}"),
            new { enabled = false });
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
            "SELECT count(*) FROM applications.enabled_plugins WHERE application_id = $1 AND plugin_id = $2",
            application.Id, PluginId));
        var disabledEvents = await AuditEventsAsync(marker, "plugin.disabled");
        var disabledEvent = Assert.Single(disabledEvents);
        Assert.Equal(adminId.ToString(), disabledEvent.Actor);
        Assert.Equal(application.Id.ToString(), disabledEvent.Application);
        Assert.Equal(PluginId, disabledEvent.Plugin);
        Assert.Equal(PluginVersion, disabledEvent.Version);

        var beforeUnknown = await PluginDb.ScalarAsync<long>(
            "SELECT coalesce(max(seq), 0) FROM audit.audit_records");
        using var unknown = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/egx.missing"),
            new { enabled = true });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_plugin", JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
            "SELECT count(*) FROM applications.enabled_plugins WHERE plugin_id = 'egx.missing'"));
        Assert.Equal(beforeUnknown, await PluginDb.ScalarAsync<long>(
            "SELECT coalesce(max(seq), 0) FROM audit.audit_records"));
    }

    [Fact]
    public async Task Non_admin_403()
    {
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        var application = await CreateApplicationAsync(applications, "Plugin Denied");
        var marker = await PluginDb.ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

        using var browser = fixture.Bff.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn, "Non-admin login did not complete.");

        using var listed = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins"));
        Assert.Equal(HttpStatusCode.Forbidden, listed.StatusCode);
        using var put = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/{PluginId}"),
            new { enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
            "SELECT count(*) FROM applications.enabled_plugins WHERE application_id = $1", application.Id));
        Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
            """
            SELECT count(*) FROM audit.audit_records
            WHERE seq > $1 AND event_type IN ('plugin.enabled', 'plugin.disabled')
            """, marker));
    }

    [Fact]
    public async Task Publish_rejects_disabled()
    {
        var adminId = await fixture.UserIdAsync(AdminUsername);
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        await applications.SetPluginEnabledAsync(fixture.ApplicationA.Id, adminId, PluginId, false);
        var token = await fixture.UserTokenAsync(AdminUsername, AdminPassword);
        string? definitionId = null;
        try
        {
            using var saved = await fixture.SendApiAsync(fixture.ApplicationA, token, HttpMethod.Post,
                "/workflow-definitions", new
                {
                    model = new
                    {
                        name = "Plugin Audit Note " + Guid.NewGuid().ToString("N")[..8],
                        toolVersion = "3.7",
                        root = new
                        {
                            type = PluginActivity,
                            version = 1,
                            id = "audit-note-1",
                            note = new
                            {
                                typeName = "String",
                                expression = new { type = "Literal", value = "blocked" },
                            },
                        },
                    },
                    publish = false,
                });
            var savedText = await saved.Content.ReadAsStringAsync();
            Assert.True(saved.StatusCode == HttpStatusCode.OK, savedText);
            using var savedDocument = JsonDocument.Parse(savedText);
            definitionId = StudioFixture.Definition(savedDocument).GetProperty("definitionId").GetString()!;

            using var published = await fixture.PublishInternalAsync(fixture.ApplicationA,
                await fixture.InternalTokenAsync());
            var bodyText = await published.Content.ReadAsStringAsync();
            Assert.True(published.StatusCode == HttpStatusCode.BadRequest, bodyText);
            var body = JsonDocument.Parse(bodyText).RootElement;
            Assert.Equal("invalid_workflow", body.GetProperty("error").GetString());
            Assert.Contains("plugin_disabled: egx.audit-note",
                body.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!));

            Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
                """
                SELECT count(*) FROM "Elsa"."WorkflowDefinitions"
                WHERE "DefinitionId" = $1 AND "IsPublished"
                """, definitionId));
        }
        finally
        {
            if (definitionId is not null)
                await PluginDb.ExecuteAsync(
                    "DELETE FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", definitionId);
        }
    }

    [Fact]
    public async Task Manifest_pins_plugin()
    {
        var adminId = await fixture.UserIdAsync(AdminUsername);
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        var application = await CreateApplicationAsync(applications, "Plugin Pins");

        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Rule, "rule",
            """{"marker":"v1"}""", 0);
        var firstDrafts = await applications.GetChangedDraftsAsync(application.Id);
        Assert.Equal(1, await applications.PublishAsync(application.Id, adminId, "test", firstDrafts, [],
            [new PluginPin(PluginId, PluginVersion)]));
        var firstPins = await PluginDb.ScalarAsync<string>(
            "SELECT plugins::text FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            application.Id);
        using (var pins = JsonDocument.Parse(firstPins!))
        {
            var pin = Assert.Single(pins.RootElement.EnumerateArray());
            Assert.Equal(PluginId, pin.GetProperty("id").GetString());
            Assert.Equal(PluginVersion, pin.GetProperty("version").GetString());
        }

        // A second Release pins its own plugin versions; Rollback to Release 1 keeps both rows.
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Rule, "rule",
            """{"marker":"v2"}""", 1);
        var secondDrafts = await applications.GetChangedDraftsAsync(application.Id);
        Assert.Equal(2, await applications.PublishAsync(application.Id, adminId, "test", secondDrafts, [],
            [new PluginPin(PluginId, "2.0.0")]));
        Assert.True(await applications.RollbackAsync(application.Id, 1));
        Assert.Equal(1, await applications.GetActiveReleaseNoAsync(application.Id));
        Assert.Equal(PluginId, await PluginDb.ScalarAsync<string>(
            "SELECT plugins->0->>'id' FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            application.Id));
        Assert.Equal(PluginVersion, await PluginDb.ScalarAsync<string>(
            "SELECT plugins->0->>'version' FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            application.Id));
        Assert.Equal("2.0.0", await PluginDb.ScalarAsync<string>(
            "SELECT plugins->0->>'version' FROM applications.releases WHERE application_id = $1 AND release_no = 2",
            application.Id));

        // The BFF Publish passes the Application's enabled plugins as the Release's pins.
        var bffApplication = await CreateApplicationAsync(applications, "Plugin BFF Publish");
        await applications.SaveDraftAsync(bffApplication.Id, adminId, DefinitionKind.Rule, "rule",
            """{"marker":"v1"}""", 0);
        await applications.SetPluginEnabledAsync(bffApplication.Id, adminId, PluginId, true);
        var access = fixture.Bff.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(bffApplication.Id, adminId, creator: false, reviewer: true);
        await using var host = fixture.CreateBffHost();
        using var browser = fixture.Bff.CreateBrowser(host);
        await fixture.LoginPlatformAsync(browser, AdminUsername, AdminPassword);
        using var published = await SendBffPublishAsync(browser, bffApplication.Slug);
        var publishedText = await published.Content.ReadAsStringAsync();
        Assert.True(published.StatusCode == HttpStatusCode.OK, publishedText);
        Assert.Equal(1, await PluginDb.ScalarAsync<int>(
            "SELECT active_release FROM applications.applications WHERE id = $1", bffApplication.Id));
        Assert.Equal(PluginId, await PluginDb.ScalarAsync<string>(
            "SELECT plugins->0->>'id' FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            bffApplication.Id));
        Assert.Equal(PluginVersion, await PluginDb.ScalarAsync<string>(
            "SELECT plugins->0->>'version' FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            bffApplication.Id));
    }

    [Fact]
    public async Task Built_in_plugins_are_listed_and_toggled()
    {
        var adminId = await fixture.UserIdAsync(AdminUsername);
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        var application = await CreateApplicationAsync(applications, "Built-in Plugins");
        var marker = await PluginDb.ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

        using var browser = fixture.Bff.CreateBrowser();
        await fixture.LoginPlatformAsync(browser, AdminUsername, AdminPassword);
        using var listed = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var plugins = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()).RootElement
            .GetProperty("plugins").EnumerateArray()
            .ToDictionary(plugin => plugin.GetProperty("id").GetString()!);

        foreach (var pluginId in new[] { "egx.stars", "money-round" })
        {
            var plugin = plugins[pluginId];
            Assert.Equal("1.0.0", plugin.GetProperty("version").GetString());
            Assert.Equal("MIT", plugin.GetProperty("licence").GetString());
            Assert.False(plugin.GetProperty("enabled").GetBoolean());

            using var enabled = await SendAdminAsync(browser, HttpMethod.Put,
                new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/{pluginId}"),
                new { enabled = true });
            Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
            Assert.Equal(1L, await PluginDb.ScalarAsync<long>(
                """
                SELECT count(*) FROM applications.enabled_plugins
                WHERE application_id = $1 AND plugin_id = $2 AND plugin_version = '1.0.0' AND enabled_by = $3
                """, application.Id, pluginId, adminId));

            using var disabled = await SendAdminAsync(browser, HttpMethod.Put,
                new Uri(PlatformOrigin, $"/api/admin/applications/{application.Id}/plugins/{pluginId}"),
                new { enabled = false });
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
            Assert.Equal(0L, await PluginDb.ScalarAsync<long>(
                "SELECT count(*) FROM applications.enabled_plugins WHERE application_id = $1 AND plugin_id = $2",
                application.Id, pluginId));
        }

        var enabledEvents = await AuditEventsAsync(marker, "plugin.enabled");
        var disabledEvents = await AuditEventsAsync(marker, "plugin.disabled");
        foreach (var pluginId in new[] { "egx.stars", "money-round" })
        {
            foreach (var events in new[] { enabledEvents, disabledEvents })
            {
                var audit = Assert.Single(events, row => row.Plugin == pluginId);
                Assert.Equal(adminId.ToString(), audit.Actor);
                Assert.Equal(application.Id.ToString(), audit.Application);
                Assert.Equal("1.0.0", audit.Version);
            }
        }
    }

    private sealed record AuditEventRow(string EventType, string Actor, string? Application,
        string? Plugin, string? Version);

    private static async Task<List<AuditEventRow>> AuditEventsAsync(long marker, string eventType) =>
        await PluginDb.QueryAsync(
            """
            SELECT event_type, actor, details->>'application', details->>'plugin', details->>'version'
            FROM audit.audit_records WHERE seq > $1 AND event_type = $2 ORDER BY seq
            """,
            reader => new AuditEventRow(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)),
            marker, eventType);

    private static async Task<ApplicationInfo> CreateApplicationAsync(IApplications applications, string name)
    {
        var slug = "plugin-" + Guid.NewGuid().ToString("N")[..12];
        return (await applications.CreateAsync(slug, name))
            ?? throw new InvalidOperationException($"Could not create Application {slug}.");
    }

    private static async Task<HttpResponseMessage> SendAdminAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendBffPublishAsync(HttpClient browser, string slug)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"))
        {
            Content = JsonContent.Create(new { }),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }
}

/// <summary>
/// #163 / ADR-0056: API + Elsa execution through the real Entry Point start and the real
/// worker: the sample plugin writes its audit note, disabling refuses new starts, and an
/// already-running instance still completes its plugin Activity.
/// </summary>
[Collection("Postgres")]
public sealed class PluginExecutionTests(EntryPointStartFixture fixture)
    : IClassFixture<EntryPointStartFixture>, IAsyncLifetime
{
    private const string PluginId = "egx.audit-note";
    private const string PluginVersion = "1.0.0";

    public async Task InitializeAsync() => await fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Sample_plugin_writes_audit_note()
    {
        var note = "written by the sample plugin";
        await PublishEntryPointAsync("plugin-audit",
            new Sequence
            {
                Activities =
                {
                    new AuditNoteActivity { Note = new Input<string>(note) },
                },
            });

        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var response = await StartAsync(browser, "plugin-audit",
            new { startId, data = new { amount = 100, reason = "plugin" } });
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, responseText);
        var recordId = JsonDocument.Parse(responseText).RootElement.GetProperty("recordId").GetGuid();

        await fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId);
        var correlationId = $"{recordId}:{startId}";
        await Eventually.WaitAsync(async () =>
                (await fixture.InstancesAsync(correlationId)).Any(instance => instance.State == "Finished"),
            "the sample plugin Workflow Instance to finish");

        var notes = await fixture.AdminQueryAsync(
            """
            SELECT details->>'note' FROM audit.audit_records
            WHERE event_type = 'workflow.audit_note' AND actor = $1
            """,
            reader => reader.IsDBNull(0) ? null : reader.GetString(0), correlationId);
        Assert.Equal(note, Assert.Single(notes));
    }

    [Fact]
    public async Task Disable_keeps_instances()
    {
        await PublishEntryPointAsync("plugin-review",
            new Sequence
            {
                Activities =
                {
                    new HumanTaskActivity
                    {
                        TaskName = new Input<string>("Review the plugin note"),
                        AssigneeId = new Input<Guid>(fixture.ActorId),
                        FormKey = new Input<string>(EntryPointStartFixture.FormKey),
                        AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
                    },
                    new AuditNoteActivity { Note = new Input<string>("after disabling") },
                },
            });

        using var browser = await LoginAsync();
        var startId = Guid.NewGuid();
        using var started = await StartAsync(browser, "plugin-review",
            new { startId, data = new { amount = 100, reason = "running" } });
        var startedText = await started.Content.ReadAsStringAsync();
        Assert.True(started.StatusCode == HttpStatusCode.Accepted, startedText);
        var recordId = JsonDocument.Parse(startedText).RootElement.GetProperty("recordId").GetGuid();

        await fixture.Processor.ProcessAsync(fixture.Application.Id, fixture.ActorId, startId);
        var correlationId = $"{recordId}:{startId}";
        string? instanceId = null;
        await Eventually.WaitAsync(async () =>
            (instanceId = (await fixture.InstancesAsync(correlationId)).SingleOrDefault().Id) is not null,
            "the plugin Workflow Instance to start");
        var taskId = await fixture.ScalarAsync<Guid>(
            "SELECT id FROM workflows.human_tasks WHERE workflow_instance_id = $1", instanceId!);

        // Disabling the plugin refuses new starts of its Workflow with 409 and writes no start row.
        await fixture.Applications.SetPluginEnabledAsync(fixture.Application.Id, fixture.ActorId,
            PluginId, false);
        using var refused = await StartAsync(browser, "plugin-review",
            new { startId = Guid.NewGuid(), data = new { amount = 100, reason = "refused" } });
        var refusedText = await refused.Content.ReadAsStringAsync();
        Assert.True(refused.StatusCode == HttpStatusCode.Conflict, refusedText);
        var refusedBody = JsonDocument.Parse(refusedText).RootElement;
        Assert.Equal("plugin_disabled", refusedBody.GetProperty("error").GetString());
        Assert.Equal(PluginId, refusedBody.GetProperty("plugin").GetString());
        Assert.Equal(1L, await fixture.ScalarAsync<long>(
            "SELECT count(*) FROM workflows.workflow_starts WHERE entry_point = 'plugin-review'"));

        // The already-running instance still finishes and runs its plugin Activity after disable.
        var workflows = fixture.Bff.Factory.Services.GetRequiredService<IWorkflows>();
        var completion = await workflows.CompleteTask(fixture.Application.Id, taskId,
            fixture.ActorId, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);
        await fixture.Worker.Services.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();
        await Eventually.WaitAsync(async () =>
                (await fixture.InstancesAsync(correlationId)).Any(instance => instance.State == "Finished"),
            "the running plugin Workflow Instance to finish after disable");
        var notes = await fixture.AdminQueryAsync(
            """
            SELECT details->>'note' FROM audit.audit_records
            WHERE event_type = 'workflow.audit_note' AND actor = $1
            """,
            reader => reader.IsDBNull(0) ? null : reader.GetString(0), correlationId);
        Assert.Equal("after disabling", Assert.Single(notes));
    }

    /// <summary>Publishes a second Release whose Entry Point starts a plugin Workflow, with the
    /// sample plugin enabled and pinned.</summary>
    private async Task PublishEntryPointAsync(string entryPointKey, Activity root)
    {
        var pluginPin = await fixture.PublishWorkflowAsync(fixture.Application.Id, root);
        var workflowKey = pluginPin.DefinitionId;
        await fixture.Applications.SetPluginEnabledAsync(fixture.Application.Id, fixture.ActorId,
            PluginId, true);
        await fixture.SaveDraftAsync(DefinitionKind.EntryPoint, entryPointKey,
            $$"""{"formKey":"{{EntryPointStartFixture.FormKey}}","workflowKey":"{{workflowKey}}","recordEntity":"{{EntryPointStartFixture.Entity}}"}""",
            0);
        await fixture.SaveDraftAsync(DefinitionKind.RolePermissions, "clerk",
            $$"""
            {"permissions":[
              {"action":"start","entity":"Workflow","field":"{{fixture.WorkflowKey}}"},
              {"action":"start","entity":"Workflow","field":"{{fixture.ReviewWorkflowKey}}"},
              {"action":"start","entity":"Workflow","field":"{{workflowKey}}"},
              {"action":"create","entity":"{{EntryPointStartFixture.Entity}}","field":""},
              {"action":"write","entity":"{{EntryPointStartFixture.Entity}}","field":"amount"},
              {"action":"write","entity":"{{EntryPointStartFixture.Entity}}","field":"reason"}
            ]}
            """, 1);
        var drafts = await fixture.Applications.GetChangedDraftsAsync(fixture.Application.Id);
        var pins = fixture.WorkflowPins.Append(pluginPin).ToArray();
        var release = await fixture.Applications.PublishAsync(fixture.Application.Id, fixture.ActorId, "test",
            drafts, pins, [new PluginPin(PluginId, PluginVersion)]);
        Assert.Equal(2, release);
    }

    private async Task<HttpClient> LoginAsync()
    {
        var browser = fixture.Bff.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(BffLoginFixture.HrOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn, "Clerk login did not complete.");
        return browser;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient browser, string key, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/runtime/entry-points/{key}/start"))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }
}

internal static class PluginDb
{
    public static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? default! : (T)result;
    }

    public static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read,
        params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }
}
