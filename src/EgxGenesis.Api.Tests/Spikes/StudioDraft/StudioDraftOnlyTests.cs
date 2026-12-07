using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Spikes.StudioDraft;

/// <summary>
/// Phase 0 gate P2: Elsa Studio is draft-only behind Keycloak (issue #44, ADR-0026,
/// ADR-0035). Failure of any of these reopens ADR-0026.
/// </summary>
public sealed class StudioDraftOnlyTests(StudioDraftSpike spike) : IClassFixture<StudioDraftSpike>
{
    [Fact]
    public async Task Anonymous_studio_requests_are_sent_to_keycloak()
    {
        using var anonymous = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        });

        // The cookie session delegates its challenge straight to Keycloak: every
        // studio surface sits behind the OIDC code flow (ADR-0026).
        var home = await anonymous.GetAsync(spike.StudioUrl("/"));
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        var authorization = home.Headers.Location!.ToString();
        Assert.Contains("/protocol/openid-connect/auth", authorization, StringComparison.Ordinal);
        Assert.Contains("client_id=elsa-studio", authorization, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Studio_login_via_keycloak_admits_design_roles_only()
    {
        foreach (var username in new[] { "creator1", "reviewer1", "admin1" })
        {
            using var session = await spike.LoginAsync(username);
            using var home = await session.GetAsync(spike.StudioUrl("/"));
            Assert.True(home.IsSuccessStatusCode, $"{username}: {(int)home.StatusCode}");
            var html = await home.Content.ReadAsStringAsync();
            Assert.Contains("blazor.web.js", html, StringComparison.Ordinal);
        }

        // An authenticated user without a design-time role stays outside (ADR-0015):
        // the cookie handler bounces the refused request to the denied path.
        using var outsider = await spike.LoginAsync("operator1");
        using var denied = await outsider.GetAsync(spike.StudioUrl("/"));
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.EndsWith("/authentication/logout?ReturnUrl=%2F", denied.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Creator_adds_an_activity_and_saves_a_draft_in_studio()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { Path.Combine(directory.FullName, "web", "tests", "studio-draft.mjs") },
        };
        using var browser = Process.Start(start)!;
        var error = browser.StandardError.ReadToEndAsync();
        var output = browser.StandardOutput.ReadToEndAsync();
        await browser.StandardInput.WriteAsync(JsonSerializer.Serialize(new
        {
            studioUrl = spike.StudioUrl("/workflows/definitions"),
            username = "creator1",
            password = KeycloakSpike.UserPassword,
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
        Assert.True(browser.ExitCode == 0, await error);
        var definitionId = (await output).Trim();
        Assert.NotEmpty(definitionId);
        var token = await spike.UserTokenAsync("creator1");

        using var exported = await spike.ExportAsync(spike.DevApi, token, definitionId);
        exported.EnsureSuccessStatusCode();
        using var draftDocument = JsonDocument.Parse(await exported.Content.ReadAsByteArrayAsync());
        var draft = StudioDraftSpike.Definition(draftDocument);
        Assert.False(draft.GetProperty("isPublished").GetBoolean());
        Assert.Contains(draft.GetProperty("root").GetProperty("activities").EnumerateArray(),
            activity => activity.GetProperty("type").GetString() == "Elsa.WriteLine");
    }

    [Fact]
    public async Task Design_roles_cannot_publish()
    {
        var token = await spike.UserTokenAsync("creator1");

        // Saving a Draft is exactly what Elsa Studio does.
        using var saved = await spike.SaveDraftAsync(spike.DevApi, token, "Disclosure routing");
        Assert.True(saved.IsSuccessStatusCode, $"save: {(int)saved.StatusCode} {await saved.Content.ReadAsStringAsync()}");
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var definition = StudioDraftSpike.Definition(savedDocument);
        var definitionId = definition.GetProperty("definitionId").GetString()!;
        Assert.False(definition.GetProperty("isPublished").GetBoolean());

        foreach (var username in new[] { "creator1", "reviewer1", "admin1" })
        {
            var designToken = await spike.UserTokenAsync(username);
            using var publish = await spike.PublishAsync(spike.DevApi, designToken, definitionId);
            Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
            using var bulkPublish = await spike.BulkPublishAsync(spike.DevApi, designToken, definitionId);
            Assert.Equal(HttpStatusCode.Forbidden, bulkPublish.StatusCode);
            using var saveAndPublish = await spike.SaveDraftAsync(spike.DevApi, designToken, "Disclosure routing", definitionId, publish: true);
            Assert.Equal(HttpStatusCode.Forbidden, saveAndPublish.StatusCode);
        }

        using var afterRefusal = await spike.GetDefinitionAsync(spike.DevApi, token, definitionId);
        using var afterRefusalDocument = JsonDocument.Parse(await afterRefusal.Content.ReadAsByteArrayAsync());
        Assert.False(StudioDraftSpike.Definition(afterRefusalDocument).GetProperty("isPublished").GetBoolean());

        // The role mapping is per role: a Reviewer reads but cannot write.
        var reviewerToken = await spike.UserTokenAsync("reviewer1");
        using var reviewerSave = await spike.SaveDraftAsync(spike.DevApi, reviewerToken, "Reviewer draft");
        Assert.Equal(HttpStatusCode.Forbidden, reviewerSave.StatusCode);
        using var reviewerRead = await spike.GetDefinitionAsync(spike.DevApi, reviewerToken, definitionId);
        Assert.True(reviewerRead.IsSuccessStatusCode, $"reviewer read: {(int)reviewerRead.StatusCode}");

        // Deny by default: no token, no design role.
        using var anonymous = await spike.SaveDraftAsync(spike.DevApi, null, "Anonymous draft");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var operatorToken = await spike.UserTokenAsync("operator1");
        using var refused = await spike.SaveDraftAsync(spike.DevApi, operatorToken, "Operator draft");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task A_draft_exports_from_the_studio_api_and_joins_a_release_in_production()
    {
        var token = await spike.UserTokenAsync("creator1");

        using var saved = await spike.SaveDraftAsync(spike.DevApi, token, "Disclosure export");
        Assert.True(saved.IsSuccessStatusCode, $"save: {(int)saved.StatusCode}");
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var definitionId = StudioDraftSpike.Definition(savedDocument).GetProperty("definitionId").GetString()!;

        // The platform promotes version 1 in development through its service identity
        // (as it does for a Release), and the Creator's next edit opens Draft version 2.
        var serviceToken = await spike.ReleaseServiceTokenAsync();
        using var promotedInDev = await spike.PublishAsync(spike.DevApi, serviceToken, definitionId);
        Assert.True(promotedInDev.IsSuccessStatusCode, $"dev publish: {(int)promotedInDev.StatusCode}");

        using var edited = await spike.SaveDraftAsync(spike.DevApi, token, "Disclosure export", definitionId);
        Assert.True(edited.IsSuccessStatusCode, $"edit: {(int)edited.StatusCode}");
        using var editedDocument = JsonDocument.Parse(await edited.Content.ReadAsStringAsync());
        var draft = StudioDraftSpike.Definition(editedDocument);
        Assert.Equal(2, draft.GetProperty("version").GetInt32());
        Assert.False(draft.GetProperty("isPublished").GetBoolean());

        const int releaseVersion = 3;
        var packageBytes = await spike.ExportPackageAsync(releaseVersion, token, definitionId);
        var package = JsonSerializer.Deserialize<StudioDraftSpike.ApplicationPackage>(packageBytes)!;
        var sourceWorkflow = StudioDraftSpike.WorkflowPin.Read(draft);
        Assert.Equal(sourceWorkflow, package.Workflow);

        using var refused = await spike.ImportAsync(spike.ProdApi, token, JsonSerializer.SerializeToUtf8Bytes(package.Definition));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(await spike.ReleasesAsync());

        await spike.PromoteIntoReleaseAsync(packageBytes);

        var release = Assert.Single(await spike.ReleasesAsync());
        Assert.Equal(releaseVersion, release.Version);
        Assert.Equal("Published", release.State);
        Assert.Equal(sourceWorkflow, release.Workflow);

        // Resolve the manifest pin by Elsa's target row ID. Its internal sequence
        // restarts at 1 even though the EGX manifest retains source Version 2.
        var published = await spike.GetPublishedVersionAsync(release.Workflow.ElsaVersionId, serviceToken);
        Assert.Equal(sourceWorkflow with { Version = 1 }, published);
    }
}
