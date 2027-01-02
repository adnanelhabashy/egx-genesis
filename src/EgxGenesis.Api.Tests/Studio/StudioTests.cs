using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.StudioHost;
using Elsa.Api.Client.Resources.ActivityDescriptors.Models;
using Elsa.Studio.Contracts;
using Elsa.Studio.Workflows.Domain.Contexts;
using Elsa.Studio.Workflows.Domain.Contracts;
using Elsa.Studio.Workflows.Domain.Models;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Studio;

[Collection("Postgres")]
public sealed class StudioTests(StudioFixture fixture) : IClassFixture<StudioFixture>
{
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Studio_admits_only_admins_and_application_design_members()
    {
        var userId = await fixture.UserIdAsync();

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        using (var creator = fixture.CreateStudioBrowser())
        {
            await fixture.LoginStudioAsync(creator, fixture.ApplicationA);
            using var home = await creator.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            Assert.Contains("blazor.web.js", await home.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: false, reviewer: true);
        using (var reviewer = fixture.CreateStudioBrowser())
        {
            await fixture.LoginStudioAsync(reviewer, fixture.ApplicationA);
            using var home = await reviewer.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        }

        using (var admin = fixture.CreateStudioBrowser())
        {
            await fixture.LoginStudioAsync(admin, fixture.ApplicationA, AdminUsername, AdminPassword);
            using var home = await admin.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        }

        await fixture.RemoveMembershipAsync(fixture.ApplicationA, userId);
        using (var outsider = fixture.CreateStudioBrowser())
        {
            await fixture.LoginStudioAsync(outsider, fixture.ApplicationA);
            using var home = await outsider.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
            await AssertStudioDeniedAsync(outsider, fixture.StudioOrigin(fixture.ApplicationA), home);
        }

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: false, reviewer: false);
        await fixture.Access.DefineRoleAsync(fixture.ApplicationA.Id, "clerk");
        await fixture.Access.GrantPermissionAsync(fixture.ApplicationA.Id, "clerk", "read", "Disclosure");
        await fixture.Access.GrantRoleToUserAsync(fixture.ApplicationA.Id, "clerk", userId);
        using (var applicationRoleOnly = fixture.CreateStudioBrowser())
        {
            await fixture.LoginStudioAsync(applicationRoleOnly, fixture.ApplicationA);
            using var home = await applicationRoleOnly.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
            await AssertStudioDeniedAsync(applicationRoleOnly, fixture.StudioOrigin(fixture.ApplicationA), home);
        }

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        using var removed = fixture.CreateStudioBrowser();
        await fixture.LoginStudioAsync(removed, fixture.ApplicationA);
        using (var beforeRemoval = await removed.GetAsync(fixture.StudioOrigin(fixture.ApplicationA)))
            Assert.Equal(HttpStatusCode.OK, beforeRemoval.StatusCode);
        await fixture.RemoveMembershipAsync(fixture.ApplicationA, userId);
        using var afterRemoval = await removed.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
        await AssertStudioDeniedAsync(removed, fixture.StudioOrigin(fixture.ApplicationA), afterRemoval);

        using var anonymous = fixture.CreateStudioBrowser();
        using var challenge = await anonymous.GetAsync(fixture.StudioOrigin(fixture.ApplicationA));
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        using var login = await anonymous.GetAsync(new Uri(fixture.StudioOrigin(fixture.ApplicationA),
            challenge.Headers.Location!.ToString()));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Contains("/protocol/openid-connect/auth", login.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Elsa_api_enforces_application_membership_and_ignores_tenant_spoofing()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        await fixture.RemoveMembershipAsync(fixture.ApplicationB, userId);
        var creatorToken = await fixture.UserTokenAsync();

        using var saved = await fixture.SaveDraftAsync(fixture.ApplicationA, creatorToken, "Application A");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var definition = StudioFixture.Definition(savedDocument);
        var definitionA = definition.GetProperty("definitionId").GetString()!;
        Assert.False(definition.GetProperty("isPublished").GetBoolean());

        using var listA = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            "/workflow-definitions");
        Assert.Equal(HttpStatusCode.OK, listA.StatusCode);
        Assert.Contains(definitionA, await listA.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        foreach (var operation in new[]
                 {
                     await fixture.SendApiAsync(fixture.ApplicationB, creatorToken, HttpMethod.Get, "/workflow-definitions"),
                     await fixture.SendApiAsync(fixture.ApplicationB, creatorToken, HttpMethod.Get,
                         $"/workflow-definitions/{definitionA}"),
                     await fixture.SaveDraftAsync(fixture.ApplicationB, creatorToken, "Application B"),
                 })
        {
            using (operation)
                Assert.Equal(HttpStatusCode.Forbidden, operation.StatusCode);
        }

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationB.Id, userId, creator: false, reviewer: true);
        var adminToken = await fixture.UserTokenAsync(AdminUsername, AdminPassword);
        using var savedB = await fixture.SaveDraftAsync(fixture.ApplicationB, adminToken, "Application B");
        Assert.Equal(HttpStatusCode.OK, savedB.StatusCode);
        using var savedBDocument = JsonDocument.Parse(await savedB.Content.ReadAsStringAsync());
        var definitionB = StudioFixture.Definition(savedBDocument).GetProperty("definitionId").GetString()!;
        Assert.Equal(fixture.ApplicationA.Id.ToString(), await ScalarAsync<string>(
            "SELECT \"TenantId\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", definitionA));
        Assert.Equal(fixture.ApplicationB.Id.ToString(), await ScalarAsync<string>(
            "SELECT \"TenantId\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", definitionB));

        using var spoofedList = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            "/workflow-definitions", tenantHeader: fixture.ApplicationB.Id.ToString());
        Assert.Equal(HttpStatusCode.OK, spoofedList.StatusCode);
        var listBody = await spoofedList.Content.ReadAsStringAsync();
        using var listDocument = JsonDocument.Parse(listBody);
        var listedIds = listDocument.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("definitionId").GetString()).ToArray();
        Assert.Contains(definitionA, listedIds);
        Assert.DoesNotContain(definitionB, listedIds);

        using var spoofedRead = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            $"/workflow-definitions/{definitionB}", tenantHeader: fixture.ApplicationB.Id.ToString());
        Assert.Equal(HttpStatusCode.NotFound, spoofedRead.StatusCode);
        using var reviewerSave = await fixture.SaveDraftAsync(fixture.ApplicationB, creatorToken,
            "Reviewer cannot save", definitionB, tenantHeader: fixture.ApplicationA.Id.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, reviewerSave.StatusCode);

        using var anonymous = await fixture.SaveDraftAsync(fixture.ApplicationA, null!, "Anonymous");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Incoming_wildcard_permissions_grant_nothing_without_membership()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.RemoveMembershipAsync(fixture.ApplicationA, userId);
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", userId.ToString()),
            new Claim("permissions", "*"),
        ], authenticationType: "test");
        var http = new DefaultHttpContext();
        http.Items[ApplicationHost.ApplicationItemKey] = fixture.ApplicationA;
        var accessor = new HttpContextAccessor { HttpContext = http };

        var transformed = await new StudioPermissionClaims(accessor, fixture.Access)
            .TransformAsync(new ClaimsPrincipal(identity));

        Assert.DoesNotContain(transformed.Claims, claim => claim.Type == "permissions");
    }

    [Fact]
    public async Task Invalid_workflow_publish_returns_validation_errors_through_studio_and_bff()
    {
        await using var invalidStudio = StudioHostFactory.Create(fixture.Options, ["--environment=Development"],
            services => services.AddSingleton<IWorkflowReleasePublisher>(new InvalidWorkflowPublisher()));
        await invalidStudio.StartAsync();
        var address = new Uri(invalidStudio.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        using var direct = await fixture.PublishInternalAsync(fixture.ApplicationA, await fixture.InternalTokenAsync(), address.Port);
        Assert.Equal(HttpStatusCode.BadRequest, direct.StatusCode);
        using var directBody = JsonDocument.Parse(await direct.Content.ReadAsStringAsync());
        Assert.Equal("invalid_workflow", directBody.RootElement.GetProperty("error").GetString());
        Assert.Equal("Write Line requires text.",
            directBody.RootElement.GetProperty("errors")[0].GetString());

        await using var host = fixture.CreateBffHost(address.Port);
        using var admin = fixture.Bff.CreateBrowser(host);
        await fixture.LoginPlatformAsync(admin, AdminUsername, AdminPassword);
        using var published = await SendBffAsync(admin, host, fixture.ApplicationA, "publish");
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        using var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        Assert.Equal("invalid_workflow", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("Write Line requires text.", body.RootElement.GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task Scheduled_start_is_rejected()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var token = await fixture.UserTokenAsync();

        using var valid = await fixture.SaveDraftAsync(fixture.ApplicationA, token, "Unpublished valid");
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var validDoc = JsonDocument.Parse(await valid.Content.ReadAsStringAsync());
        var validDefinitionId = StudioFixture.Definition(validDoc).GetProperty("definitionId").GetString()!;

        using var timer = await fixture.SendApiAsync(fixture.ApplicationA, token, HttpMethod.Post,
            "/workflow-definitions", new
            {
                model = new
                {
                    name = "Scheduled Draft",
                    toolVersion = "3.7",
                    root = new
                    {
                        type = "Elsa.Timer",
                        version = 1,
                        id = "timer-1",
                        interval = new { type = "Literal", value = "00:05:00" },
                    },
                },
                publish = false,
            });
        Assert.True(timer.StatusCode == HttpStatusCode.OK, await timer.Content.ReadAsStringAsync());
        using var timerDoc = JsonDocument.Parse(await timer.Content.ReadAsStringAsync());
        var timerDefinitionId = StudioFixture.Definition(timerDoc).GetProperty("definitionId").GetString()!;

        try
        {
            using var published = await fixture.PublishInternalAsync(fixture.ApplicationA, await fixture.InternalTokenAsync());
            Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
            using var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
            Assert.Equal("workflow_timer_trigger_not_allowed", body.RootElement.GetProperty("error").GetString());
            Assert.Contains("scheduled starts come from an EntryPoint cron (#178)",
                body.RootElement.GetProperty("errors")[0].GetString());

            // The rejection happened before any Elsa Version was published, even for the valid Draft.
            Assert.False(await ScalarAsync<bool>(
                "SELECT \"IsPublished\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1",
                validDefinitionId));
        }
        finally
        {
            // ApplicationA is shared across Studio tests; remove the rejected Timer Draft.
            await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await connection.OpenAsync();
            await using var cleanup = new NpgsqlCommand(
                "DELETE FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", connection);
            cleanup.Parameters.AddWithValue(timerDefinitionId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Loop_without_a_start_activity_is_not_published()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var token = await fixture.UserTokenAsync();
        string? definitionId = null;
        try
        {
            using var saved = await SaveLoopAsync(null, withStart: false);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            definitionId = StudioFixture.Definition(savedDocument).GetProperty("definitionId").GetString()!;

            // Through the Api too: Review needs the Workflow's name to say which one to repair.
            await using var host = fixture.CreateBffHost();
            using var admin = fixture.Bff.CreateBrowser(host);
            await fixture.LoginPlatformAsync(admin, AdminUsername, AdminPassword);
            using var refused = await SendBffAsync(admin, host, fixture.ApplicationA, "publish");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Equal("workflow_start_step_unclear", body.RootElement.GetProperty("error").GetString());
            Assert.Equal("Loop Draft", body.RootElement.GetProperty("workflow").GetString());
            Assert.False(await IsPublishedAsync());

            // The repair the message asks for works.
            using var repaired = await SaveLoopAsync(definitionId, withStart: true);
            Assert.True(repaired.StatusCode == HttpStatusCode.OK, await repaired.Content.ReadAsStringAsync());
            using var published = await fixture.PublishInternalAsync(fixture.ApplicationA, await fixture.InternalTokenAsync());
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
            Assert.True(await IsPublishedAsync());
        }
        finally
        {
            // ApplicationA is shared across Studio tests; a refused Draft would block their Publish.
            await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await connection.OpenAsync();
            await using var cleanup = new NpgsqlCommand(
                "DELETE FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", connection);
            cleanup.Parameters.AddWithValue(definitionId ?? "");
            await cleanup.ExecuteNonQueryAsync();
        }

        Task<bool> IsPublishedAsync() => ScalarAsync<bool>(
            "SELECT \"IsPublished\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1 AND \"IsLatest\"",
            definitionId!);

        Task<HttpResponseMessage> SaveLoopAsync(string? id, bool withStart)
        {
            var activities = new List<object> { Line("review"), Line("rework") };
            var connections = new List<object> { Arrow("review", "rework"), Arrow("rework", "review") };
            if (withStart)
            {
                activities.Add(new { type = "Elsa.Start", version = 1, id = "start" });
                connections.Add(Arrow("start", "review"));
            }
            return fixture.SendApiAsync(fixture.ApplicationA, token, HttpMethod.Post, "/workflow-definitions", new
            {
                model = new
                {
                    name = "Loop Draft",
                    definitionId = id,
                    toolVersion = "3.7",
                    root = new { type = "Elsa.Flowchart", version = 1, activities, connections, variables = Array.Empty<object>() },
                },
                publish = false,
            });
        }

        static object Line(string id) => new
        {
            type = "Elsa.WriteLine",
            version = 1,
            id,
            text = new { typeName = "String", expression = new { type = "Literal", value = id } },
        };
        static object Arrow(string from, string to) => new
        {
            source = new { activity = from, port = "Done" },
            target = new { activity = to, port = "In" },
        };
    }

    [Fact]
    public async Task Studio_users_cannot_publish_or_execute_a_draft()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var creatorToken = await fixture.UserTokenAsync();
        using var saved = await fixture.SaveDraftAsync(fixture.ApplicationA, creatorToken, "Draft only");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var document = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var draft = StudioFixture.Definition(document);
        var definitionId = draft.GetProperty("definitionId").GetString()!;
        var versionId = draft.GetProperty("id").GetString()!;
        using (var noToken = await fixture.PublishInternalAsync(fixture.ApplicationA, null))
            Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        using (var wrongToken = await fixture.PublishInternalAsync(fixture.ApplicationA, "wrong"))
            Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);

        foreach (var (token, creator, reviewer) in new[]
                 {
                     (creatorToken, true, false),
                     (creatorToken, false, true),
                     (await fixture.UserTokenAsync(AdminUsername, AdminPassword), false, false),
                 })
        {
            await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator, reviewer);
            using var publish = await fixture.SendApiAsync(fixture.ApplicationA, token, HttpMethod.Post,
                $"/workflow-definitions/{definitionId}/publish");
            Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
            using var bulk = await fixture.SendApiAsync(fixture.ApplicationA, token, HttpMethod.Post,
                "/bulk-actions/publish/workflow-definitions/by-definition-ids", new { definitionIds = new[] { definitionId } });
            Assert.Equal(HttpStatusCode.Forbidden, bulk.StatusCode);
            using var saveAndPublish = await fixture.SaveDraftAsync(fixture.ApplicationA, token,
                "Draft only", definitionId, publish: true);
            Assert.Equal(HttpStatusCode.Forbidden, saveAndPublish.StatusCode);
        }

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        using var execute = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Post,
            $"/workflow-definitions/{definitionId}/execute");
        Assert.Equal(HttpStatusCode.Forbidden, execute.StatusCode);
        using var read = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            $"/workflow-definitions/{definitionId}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var after = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.False(StudioFixture.Definition(after).GetProperty("isPublished").GetBoolean());
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM \"Elsa\".\"WorkflowInstances\" WHERE \"DefinitionVersionId\" = $1", versionId));
    }

    [Fact]
    public void Production_configuration_cannot_serve_studio()
    {
        Assert.Throws<InvalidOperationException>(() =>
            StudioHostFactory.Create(fixture.Options, ["--environment=Production"]));
    }

    [Fact]
    public async Task Reviewer_publish_pins_only_this_applications_workflows_and_rollback_repoints_them()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var creatorToken = await fixture.UserTokenAsync();
        using var saved = await fixture.SaveDraftAsync(fixture.ApplicationA, creatorToken, "Release A");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var draftA = StudioFixture.Definition(savedDocument);
        var definitionA = draftA.GetProperty("definitionId").GetString()!;
        var versionA1 = draftA.GetProperty("id").GetString()!;

        var adminToken = await fixture.UserTokenAsync(AdminUsername, AdminPassword);
        using var savedB = await fixture.SaveDraftAsync(fixture.ApplicationB, adminToken, "Release B");
        Assert.Equal(HttpStatusCode.OK, savedB.StatusCode);
        using var savedBDocument = JsonDocument.Parse(await savedB.Content.ReadAsStringAsync());
        var definitionB = StudioFixture.Definition(savedBDocument).GetProperty("definitionId").GetString()!;

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: false, reviewer: true);
        await using var host = fixture.CreateBffHost();
        using var reviewer = fixture.Bff.CreateBrowser(host);
        await fixture.LoginPlatformAsync(reviewer);
        using var published1 = await SendBffAsync(reviewer, host, fixture.ApplicationA, "publish");
        Assert.Equal(HttpStatusCode.OK, published1.StatusCode);
        var pins1 = await WorkflowPinsAsync(fixture.ApplicationA.Id, 1);
        Assert.Contains(pins1, pin => pin.DefinitionId == definitionA && pin.Version == 1 && pin.VersionId == versionA1);
        Assert.DoesNotContain(pins1, pin => pin.DefinitionId == definitionB);
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", fixture.ApplicationB.Id));
        Assert.True(await ScalarAsync<bool>(
            "SELECT \"IsPublished\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"Id\" = $1", versionA1));
        Assert.False(await ScalarAsync<bool>(
            "SELECT \"IsPublished\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1", definitionB));

        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: true);
        using var edited = await fixture.SaveDraftAsync(fixture.ApplicationA, creatorToken, "Release A v2", definitionA);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        using var editedDocument = JsonDocument.Parse(await edited.Content.ReadAsStringAsync());
        var draftA2 = StudioFixture.Definition(editedDocument);
        Assert.Equal(2, draftA2.GetProperty("version").GetInt32());
        var versionA2 = draftA2.GetProperty("id").GetString()!;
        using var published2 = await SendBffAsync(reviewer, host, fixture.ApplicationA, "publish");
        Assert.Equal(HttpStatusCode.OK, published2.StatusCode);
        Assert.Contains(await WorkflowPinsAsync(fixture.ApplicationA.Id, 2),
            pin => pin.DefinitionId == definitionA && pin.Version == 2 && pin.VersionId == versionA2);

        using var rolledBack = await SendBffAsync(reviewer, host, fixture.ApplicationA, "rollback",
            new { releaseNo = 1, reason = "the Workflow pins the wrong Version" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        var activePin = await ScalarAsync<string>(
            """
            SELECT pin->>'versionId'
            FROM applications.applications a
            JOIN applications.releases r ON r.application_id = a.id AND r.release_no = a.active_release
            CROSS JOIN LATERAL jsonb_array_elements(r.manifest->'workflows') pin
            WHERE a.id = $1 AND pin->>'definitionId' = $2
            """, fixture.ApplicationA.Id, definitionA);
        Assert.Equal(versionA1, activePin);
        Assert.Contains(await WorkflowPinsAsync(fixture.ApplicationA.Id, 2),
            pin => pin.DefinitionId == definitionA && pin.Version == 2 && pin.VersionId == versionA2);
    }

    /// <summary>#527: a Workflow is saved in Elsa only, and Review did not list it.</summary>
    [Fact]
    public async Task Review_lists_what_changed_in_Elsa_Studio()
    {
        // Its own Application: other tests count the Releases of the shared ones.
        var application = (await fixture.Bff.Factory.Services.GetRequiredService<IApplications>()
            .CreateAsync("studio-review-" + Guid.NewGuid().ToString("N")[..8], "Studio Review"))!;
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(application.Id, userId, creator: true, reviewer: true);
        var token = await fixture.UserTokenAsync();
        var definitionId = await SaveAsync(application, token, "Reviewed v1");
        var otherId = await SaveAsync(fixture.ApplicationB, await fixture.UserTokenAsync(AdminUsername, AdminPassword),
            "Other Application");

        await using var host = fixture.CreateBffHost();
        using var reviewer = fixture.Bff.CreateBrowser(host);
        await fixture.LoginPlatformAsync(reviewer);

        // New: nothing runs yet.
        var (added, all) = await ReviewAsync();
        Assert.Equal("Reviewed v1", added.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, added.GetProperty("active").ValueKind);
        Assert.Contains("\"root\":{", added.GetProperty("draft").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(all, definition => definition.GetProperty("key").GetString() == otherId);

        using var returned = await SendBffAsync(reviewer, host, application, "review/return",
            new { kind = "Workflow", key = definitionId, note = "Rename it." });
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync());
        Assert.Equal(1L, await NotesAsync());

        // Published: the same content on both sides, and the note is answered.
        var release1 = await PublishAsync();
        var (same, _) = await ReviewAsync();
        Assert.Equal(same.GetProperty("active").GetString(), same.GetProperty("draft").GetString());
        Assert.Equal(0L, await NotesAsync());

        // Changed in Elsa Studio only.
        await SaveAsync(application, token, "Reviewed v2", definitionId);
        var (changed, _) = await ReviewAsync();
        Assert.Contains("Reviewed v2", changed.GetProperty("draft").GetString(), StringComparison.Ordinal);
        Assert.Contains("Reviewed v1", changed.GetProperty("active").GetString(), StringComparison.Ordinal);

        // After a Rollback the next Publish would bring v2 back, so Review says so.
        await PublishAsync();
        using var rolledBack = await SendBffAsync(reviewer, host, application, "rollback",
            new { releaseNo = release1, reason = "v2 is wrong" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        var (pinned, _) = await ReviewAsync();
        Assert.Contains("Reviewed v2", pinned.GetProperty("draft").GetString(), StringComparison.Ordinal);
        Assert.Contains("Reviewed v1", pinned.GetProperty("active").GetString(), StringComparison.Ordinal);

        async Task<string> SaveAsync(ApplicationInfo target, string bearer, string name, string? id = null)
        {
            using var saved = await fixture.SaveDraftAsync(target, bearer, name, id);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using var document = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            return StudioFixture.Definition(document).GetProperty("definitionId").GetString()!;
        }

        async Task<(JsonElement Workflow, JsonElement[] All)> ReviewAsync()
        {
            using var document = await ReadReviewAsync(reviewer, application);
            Assert.False(document.RootElement.GetProperty("workflowsUnavailable").GetBoolean());
            var definitions = document.RootElement.Clone().GetProperty("definitions").EnumerateArray().ToArray();
            return (Assert.Single(definitions, definition => definition.GetProperty("key").GetString() == definitionId
                && definition.GetProperty("kind").GetString() == "Workflow"), definitions);
        }

        async Task<int> PublishAsync()
        {
            using var published = await SendBffAsync(reviewer, host, application, "publish");
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
            using var document = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
            return document.RootElement.GetProperty("release").GetInt32();
        }

        Task<long> NotesAsync() => ScalarAsync<long>(
            "SELECT count(*) FROM applications.review_notes WHERE application_id = $1 AND key = $2",
            application.Id, definitionId);
    }

    [Fact]
    public async Task Review_says_when_Elsa_Studio_cannot_be_read()
    {
        // Nothing listens on port 1.
        await using var host = fixture.CreateBffHost(1);
        using var admin = fixture.Bff.CreateBrowser(host);
        await fixture.LoginPlatformAsync(admin, AdminUsername, AdminPassword);
        using var review = await ReadReviewAsync(admin, fixture.ApplicationA);
        Assert.True(review.RootElement.GetProperty("workflowsUnavailable").GetBoolean());
    }

    [Fact]
    public async Task Rollback_in_version_history_answers_with_a_message()
    {
        var messages = new RecordedMessages();
        var services = new ServiceCollection().AddStudioWorkflows();
        services.AddScoped<IUserMessageService>(_ => messages);
        var history = Assert.Single(services, service => service.ServiceType == typeof(IWorkflowDefinitionHistoryService));
        var rollback = new RefusedRollback(null!, messages);
        Assert.NotNull(history.ImplementationFactory);

        // Cancelled, not failed: Blazor ends the click there and the page stays as it was.
        var reverting = rollback.RevertAsync(new WorkflowDefinitionVersion("definition", "version", 1));
        Assert.True(reverting.IsCanceled);
        Assert.Equal(RefusedRollback.Message, Assert.Single(messages.Shown));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reverting);
    }

    private sealed class RecordedMessages : IUserMessageService
    {
        public List<string> Shown { get; } = [];

        public void ShowSnackbarTextMessage(string message, MudBlazor.Severity severity,
            Action<MudBlazor.SnackbarOptions>? configure) => Shown.Add(message);

        public void ShowSnackbarTextMessage(IEnumerable<string> messages, MudBlazor.Severity severity,
            Action<MudBlazor.SnackbarOptions>? configure) => Shown.AddRange(messages);
    }

    [Fact]
    public async Task Studio_offers_and_saves_human_task()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var creatorToken = await fixture.UserTokenAsync();

        using var descriptors = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            "/descriptors/activities");
        Assert.Equal(HttpStatusCode.OK, descriptors.StatusCode);
        var descriptorsBody = await descriptors.Content.ReadAsStringAsync();
        Assert.Contains("EgxGenesis.Modules.Workflows.HumanTaskActivity", descriptorsBody, StringComparison.Ordinal);
        Assert.Contains("Human Task", descriptorsBody, StringComparison.Ordinal);

        await fixture.Access.DefineRoleAsync(fixture.ApplicationA.Id, "approver");
        await fixture.Access.DefineRoleAsync(fixture.ApplicationB.Id, "application-b-role");
        using var options = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Post,
            "/descriptors/activities/EgxGenesis.Modules.Workflows.HumanTaskActivity/options/AssignmentRole",
            new { context = new { } });
        Assert.True(options.StatusCode == HttpStatusCode.OK, await options.Content.ReadAsStringAsync());
        var optionsBody = await options.Content.ReadAsStringAsync();
        Assert.Contains("approver", optionsBody, StringComparison.Ordinal);
        Assert.DoesNotContain("application-b-role", optionsBody, StringComparison.Ordinal);

        using var saved = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Post,
            "/workflow-definitions", new
            {
                model = new
                {
                    name = "Human Task Draft",
                    toolVersion = "3.7",
                    root = new
                    {
                        type = "Elsa.Flowchart",
                        version = 1,
                        activities = new[]
                        {
                            new
                            {
                                type = "EgxGenesis.Modules.Workflows.HumanTaskActivity",
                                version = 1,
                                id = "human-task-1",
                                taskName = new
                                {
                                    typeName = "String",
                                    expression = new { type = "Literal", value = "Review" },
                                },
                            },
                        },
                        variables = Array.Empty<object>(),
                        connections = Array.Empty<object>(),
                    },
                },
                publish = false,
            });
        Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var savedDefinition = StudioFixture.Definition(savedDocument);
        var definitionId = savedDefinition.GetProperty("definitionId").GetString()!;
        Assert.False(savedDefinition.GetProperty("isPublished").GetBoolean());

        using var read = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            $"/workflow-definitions/{definitionId}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var readBody = await read.Content.ReadAsStringAsync();
        Assert.Contains("Review", readBody, StringComparison.Ordinal);
        using var readDocument = JsonDocument.Parse(readBody);
        Assert.False(StudioFixture.Definition(readDocument).GetProperty("isPublished").GetBoolean());

        using var published = await fixture.PublishInternalAsync(fixture.ApplicationA, await fixture.InternalTokenAsync());
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Allowed_outcomes_drive_ports()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var creatorToken = await fixture.UserTokenAsync();

        using var descriptors = await fixture.SendApiAsync(fixture.ApplicationA, creatorToken, HttpMethod.Get,
            "/descriptors/activities");
        Assert.Equal(HttpStatusCode.OK, descriptors.StatusCode);
        var body = JsonDocument.Parse(await descriptors.Content.ReadAsStringAsync()).RootElement;
        var descriptorJson = body.GetProperty("items").EnumerateArray().Single(item =>
            item.GetProperty("typeName").GetString() == "EgxGenesis.Modules.Workflows.HumanTaskActivity");
        // The Studio's own dynamic-outcomes port provider reads this UI hint and the saved
        // literal outcomes: the step offers exactly its configured ports (#176).
        var descriptor = new ActivityDescriptor
        {
            TypeName = descriptorJson.GetProperty("typeName").GetString()!,
            Inputs = descriptorJson.GetProperty("inputs").EnumerateArray()
                .Where(input => input.TryGetProperty("uiHint", out _))
                .Select(input => new InputDescriptor
                {
                    Name = input.GetProperty("name").GetString()!,
                    TypeName = input.GetProperty("typeName").GetString()!,
                    UIHint = input.GetProperty("uiHint").GetString()!,
                })
                .ToArray(),
        };
        Assert.Contains(descriptor.Inputs,
            input => input.Name == "AllowedOutcomes" && input.UIHint == "dynamic-outcomes");

        var activity = JsonNode.Parse("""
            {"type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","id":"task-1",
             "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Literal","value":["Submit","Return"]}}}
            """)!.AsObject();
        await using var scope = fixture.StudioServices.CreateAsyncScope();
        var ports = scope.ServiceProvider.GetRequiredService<IActivityPortService>()
            .GetPorts(new PortProviderContext(descriptor, activity))
            .Select(port => port.Name)
            .ToArray();

        Assert.Equal(["Submit", "Return"], ports);
        Assert.DoesNotContain("Accept", ports);
        Assert.DoesNotContain("Reject", ports);
    }

    [Fact]
    public async Task Creator_builds_and_saves_a_draft_in_the_real_studio_ui()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(Path.Combine(directory.FullName, "web", "tests", "studio-draft.mjs"));
        using var browser = Process.Start(start)!;
        var errors = browser.StandardError.ReadToEndAsync();
        var output = browser.StandardOutput.ReadToEndAsync();
        await browser.StandardInput.WriteAsync(JsonSerializer.Serialize(new
        {
            studioUrl = new Uri(fixture.StudioOrigin(fixture.ApplicationA), "/workflows/definitions").ToString(),
            username = KeycloakRealm.Username,
            password = KeycloakRealm.UserPassword,
        }));
        browser.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await browser.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
        }
        Assert.True(browser.ExitCode == 0, await errors);
        var definitionId = (await output).Trim();
        Assert.NotEmpty(definitionId);
        var tenantId = await ScalarAsync<string>(
            "SELECT \"TenantId\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1 AND \"IsLatest\"",
            definitionId);
        Assert.Equal(fixture.ApplicationA.Id.ToString(), tenantId);
        Assert.False(await ScalarAsync<bool>(
            "SELECT \"IsPublished\" FROM \"Elsa\".\"WorkflowDefinitions\" WHERE \"DefinitionId\" = $1 AND \"IsLatest\"",
            definitionId));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM applications.definitions WHERE application_id = $1 AND kind = 'Workflow' AND key = $2",
            fixture.ApplicationA.Id, definitionId));
    }

    [Fact]
    public async Task Studio_policy_works()
    {
        var userId = await fixture.UserIdAsync();
        await fixture.Access.GrantMembershipAsync(fixture.ApplicationA.Id, userId, creator: true, reviewer: false);
        var origin = fixture.StudioOrigin(fixture.ApplicationA);
        using (var probe = fixture.CreateStudioBrowser())
        using (var health = await probe.GetAsync(new Uri(origin, "/healthz")))
        {
            Assert.True(health.IsSuccessStatusCode, await health.Content.ReadAsStringAsync());
            Assert.Equal(StudioSecurityPolicy.ContentSecurityPolicy,
                health.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Contains("frame-ancestors 'none'", StudioSecurityPolicy.ContentSecurityPolicy);
            Assert.Equal("max-age=31536000; includeSubDomains",
                health.Headers.GetValues("Strict-Transport-Security").Single());
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(Path.Combine(directory.FullName, "web", "tests", "studio-csp.mjs"));
        using var browser = Process.Start(start)!;
        var errors = browser.StandardError.ReadToEndAsync();
        await browser.StandardInput.WriteAsync(JsonSerializer.Serialize(new
        {
            studioUrl = new Uri(origin, "/workflows/definitions").ToString(),
            username = KeycloakRealm.Username,
            password = KeycloakRealm.UserPassword,
        }));
        browser.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await browser.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
        }
        Assert.True(browser.ExitCode == 0, await errors);
    }

    private sealed class InvalidWorkflowPublisher : IWorkflowReleasePublisher
    {
        public Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Write Line requires text.");
    }

    private static async Task AssertStudioDeniedAsync(HttpClient browser, Uri origin, HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var deniedUrl = new Uri(origin, response.Headers.Location!.ToString());
            Assert.Equal("/denied", deniedUrl.AbsolutePath);
            using var denied = await browser.GetAsync(deniedUrl);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            return;
        }
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendBffAsync(HttpClient browser,
        WebApplicationFactory<Program> host, ApplicationInfo application, string operation, object? body = null)
    {
        var origin = fixture.PlatformOrigin;
        using var csrf = await browser.GetAsync(new Uri(origin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(origin, $"/api/design/applications/{application.Slug}/{operation}"));
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private async Task<JsonDocument> ReadReviewAsync(HttpClient browser, ApplicationInfo application)
    {
        using var response = await browser.GetAsync(
            new Uri(fixture.PlatformOrigin, $"/api/design/applications/{application.Slug}/review"));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<IReadOnlyList<WorkflowReleasePin>> WorkflowPinsAsync(
        Guid applicationId, int releaseNo)
    {
        var json = await ScalarAsync<string>(
            "SELECT manifest->'workflows' FROM applications.releases WHERE application_id = $1 AND release_no = $2",
            applicationId, releaseNo);
        return JsonSerializer.Deserialize<List<WorkflowReleasePin>>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args)
            command.Parameters.AddWithValue(arg);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
