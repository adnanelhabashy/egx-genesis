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
    public async Task The_token_a_studio_session_carries_cannot_publish()
    {
        var token = await spike.StudioAccessTokenAsync("creator1");

        // Saving a Draft is exactly what Elsa Studio does.
        using var saved = await spike.SaveDraftAsync(spike.DevApi, token, "Disclosure routing");
        Assert.True(saved.IsSuccessStatusCode, $"save: {(int)saved.StatusCode} {await saved.Content.ReadAsStringAsync()}");
        using var savedDocument = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var definition = StudioDraftSpike.Definition(savedDocument);
        var definitionId = definition.GetProperty("definitionId").GetString()!;
        Assert.False(definition.GetProperty("isPublished").GetBoolean());

        // The dedicated publish endpoint refuses the studio's token, and so does the
        // bulk publish route.
        using var publish = await spike.PublishAsync(spike.DevApi, token, definitionId);
        Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        using var bulkPublish = await spike.BulkPublishAsync(spike.DevApi, token, definitionId);
        Assert.Equal(HttpStatusCode.Forbidden, bulkPublish.StatusCode);

        // Elsa 3.7.1's save endpoint would publish on publish=true without a publish
        // permission; the platform's guard refuses it (see BlockSaveWithPublish).
        using var saveAndPublish = await spike.SaveDraftAsync(spike.DevApi, token, "Disclosure routing", publish: true);
        Assert.Equal(HttpStatusCode.Forbidden, saveAndPublish.StatusCode);

        // The role mapping is per role: a Reviewer reads but cannot write.
        var reviewerToken = await spike.StudioAccessTokenAsync("reviewer1");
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
        var token = await spike.StudioAccessTokenAsync("creator1");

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

        // Export the Draft as JSON (the Application Package payload, ADR-0035).
        using var exported = await spike.ExportAsync(spike.DevApi, token, definitionId);
        Assert.True(exported.IsSuccessStatusCode, $"export: {(int)exported.StatusCode}");
        var package = await exported.Content.ReadAsByteArrayAsync();
        Assert.Equal('{', (char)package[0]); // single definition JSON, not an archive

        // No design role can import into the production-like host: only the Release
        // service identity is mapped there (ADR-0035).
        using var refused = await spike.ImportAsync(spike.ProdApi, token, package);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        // Elsa's import never copies the model's version: a definition new to the target
        // starts at version 1 again. What survives is the definition identity and the
        // version-row id, which is what instances pin to (ADR-0006); the Release import
        // must map the visible numbering (P2 finding, ADR-0035).
        var (promotedId, version) = await spike.PromoteIntoReleaseAsync(1, package, expectedVersion: 1);
        Assert.Equal(definitionId, promotedId);
        Assert.Equal(1, version);

        using var definitionResponse = await spike.GetDefinitionAsync(spike.ProdApi, serviceToken, promotedId);
        using var document = JsonDocument.Parse(await definitionResponse.Content.ReadAsStringAsync());
        var promoted = StudioDraftSpike.Definition(document);
        Assert.True(promoted.GetProperty("isPublished").GetBoolean());
        Assert.Equal(draft.GetProperty("id").GetString(), promoted.GetProperty("id").GetString()); // pinning anchor survives

        var releases = await spike.ReleasesAsync();
        var release = Assert.Single(releases);
        Assert.Equal(1, release.Version);
        Assert.Equal("Published", release.State);
        Assert.Equal(1, release.Workflows);
    }
}
