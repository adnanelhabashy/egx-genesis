using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EgxGenesis.StudioHost;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes.StudioDraft;

/// <summary>
/// The Phase 0 P2 harness: a throwaway Keycloak realm, a development Elsa API host the
/// studio talks to, a production-like host only the Release service identity may call,
/// and the real Elsa Studio host in between (ADR-0026, ADR-0035).
/// </summary>
public sealed class StudioDraftSpike : IAsyncLifetime
{
    private readonly KeycloakSpike keycloak = new($"egx-p2-{Guid.NewGuid():N}");
    private readonly string studioSecret = $"studio-{Guid.NewGuid():N}";
    private ElsaApiHost devApi = null!;
    private ElsaApiHost prodApi = null!;
    private WebApplication studio = null!;
    private Guid applicationId;

    internal ElsaApiHost DevApi => devApi;

    internal ElsaApiHost ProdApi => prodApi;

    public string StudioBaseUrl { get; private set; } = null!;

    private readonly HttpClient http = new();

    public string StudioUrl(string path) => $"{StudioBaseUrl}{path}";

    public async Task InitializeAsync()
    {
        applicationId = Guid.NewGuid();
        await keycloak.InitializeAsync();

        // Development: the API the studio talks to maps the three design-time roles.
        devApi = await ElsaApiHost.StartAsync(
            $"egx_p2_dev_{Guid.NewGuid():N}",
            keycloak.RealmUrl,
            new HashSet<string>([.. KeycloakRealmRoles.DesignRoles, KeycloakSpike.ReleaseServiceRole]));

        studio = StudioHostFactory.Create(new StudioHostOptions(
            keycloak.RealmUrl,
            KeycloakSpike.StudioClientId,
            studioSecret,
            devApi.ApiUrl,
            CreateCertificate()));
        await studio.StartAsync();
        StudioBaseUrl = studio.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        // The redirect URIs are only known once the port is bound.
        await keycloak.RegisterStudioClientAsync(StudioBaseUrl, studioSecret);

        // Production-like: no studio, no design roles; only the Release service identity.
        prodApi = await ElsaApiHost.StartAsync(
            $"egx_p2_prod_{Guid.NewGuid():N}",
            keycloak.RealmUrl,
            new HashSet<string>(["release-service"]));

        await ExecuteAsync(prodApi.ConnectionString, """
            create table releases (
                id uuid primary key,
                application_id uuid not null,
                version integer not null,
                state text not null,
                created_at timestamptz not null default now(),
                unique (application_id, version)
            );
            create table release_workflows (
                release_id uuid not null references releases (id),
                workflow_definition_id text not null,
                workflow_version integer not null,
                exported_at timestamptz not null default now(),
                primary key (release_id, workflow_definition_id)
            );
            """);
    }

    public async Task DisposeAsync()
    {
        if (studio != null)
        {
            using (studio)
                await studio.StopAsync();
        }

        if (devApi != null)
            await devApi.DisposeAsync();
        if (prodApi != null)
            await prodApi.DisposeAsync();
        await keycloak.DisposeAsync();
    }

    public Task<HttpClient> LoginAsync(string username) =>
        KeycloakLogin.LoginAsync(StudioBaseUrl, username, KeycloakSpike.UserPassword);

    /// <summary>The access token the signed-in studio user's requests would carry.</summary>
    public async Task<string> StudioAccessTokenAsync(string username)
    {
        using var client = await LoginAsync(username);
        using var response = await client.GetAsync(StudioUrl("/spike/access-token"));
        Assert.True(response.IsSuccessStatusCode, $"access token: {(int)response.StatusCode}");
        return (await response.Content.ReadAsStringAsync()).Trim();
    }

    public Task<string> UserTokenAsync(string username) => keycloak.UserTokenAsync(username);

    public Task<string> ReleaseServiceTokenAsync() => keycloak.ReleaseServiceTokenAsync();

    internal Task<HttpResponseMessage> SaveDraftAsync(ElsaApiHost api, string? token, string name, string? definitionId = null, bool publish = false)
    {
        var identity = definitionId is null ? "" : $", \"definitionId\": \"{definitionId}\"";
        var body = $$"""{ "model": { "name": "{{name}}"{{identity}}, "toolVersion": "3.7" }, "publish": {{publish.ToString().ToLowerInvariant()}} }""";
        return SendAsync(api, token, HttpMethod.Post, "/workflow-definitions", body);
    }

    internal Task<HttpResponseMessage> BulkPublishAsync(ElsaApiHost api, string? token, string definitionId)
    {
        var body = $$"""{ "definitionIds": ["{{definitionId}}"] }""";
        return SendAsync(api, token, HttpMethod.Post, "/bulk-actions/publish/workflow-definitions/by-definition-ids", body);
    }

    internal Task<HttpResponseMessage> GetDefinitionAsync(ElsaApiHost api, string token, string definitionId) =>
        SendAsync(api, token, HttpMethod.Get, $"/workflow-definitions/{definitionId}");

    internal Task<HttpResponseMessage> ExportAsync(ElsaApiHost api, string token, string definitionId) =>
        SendAsync(api, token, HttpMethod.Get, $"/workflow-definitions/{definitionId}/export");

    internal Task<HttpResponseMessage> ImportAsync(ElsaApiHost api, string token, byte[] exported) =>
        SendAsync(api, token, HttpMethod.Post, "/workflow-definitions/import", null, exported);

    internal Task<HttpResponseMessage> PublishAsync(ElsaApiHost api, string token, string definitionId) =>
        SendAsync(api, token, HttpMethod.Post, $"/workflow-definitions/{definitionId}/publish");

    internal async Task<HttpResponseMessage> SendAsync(ElsaApiHost api, string? token, HttpMethod method, string path, string? json = null, byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(method, $"{api.ApiUrl}{path}");
        if (token is not null)
            request.Headers.Authorization = new("Bearer", token);
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (bytes is not null)
            request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        else if (json is null && method == HttpMethod.Post)
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await http.SendAsync(request);
    }

    /// <summary>Parses an Elsa API definition response, flattened over its envelope.</summary>
    public static JsonElement Definition(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("workflowDefinition", out var definition))
            return definition;
        return root;
    }

    /// <summary>
    /// The platform-side Release promotion (ADR-0035): the exported Draft joins a Release,
    /// is imported into the production-like host — import must land as a draft at the
    /// exported version — and is published there by the service identity.
    /// </summary>
    public async Task<(string DefinitionId, int Version)> PromoteIntoReleaseAsync(int releaseVersion, byte[] exported, int expectedVersion)
    {
        var token = await ReleaseServiceTokenAsync();

        using var import = await ImportAsync(prodApi, token, exported);
        Assert.True(import.IsSuccessStatusCode, $"import: {(int)import.StatusCode} {await import.Content.ReadAsStringAsync()}");
        using var importedDocument = JsonDocument.Parse(await import.Content.ReadAsStringAsync());
        var imported = Definition(importedDocument);
        var definitionId = imported.GetProperty("definitionId").GetString()!;
        Assert.False(imported.GetProperty("isPublished").GetBoolean(), "import must save a draft, never publish");
        Assert.Equal(expectedVersion, imported.GetProperty("version").GetInt32());

        using var publish = await PublishAsync(prodApi, token, definitionId);
        Assert.True(publish.IsSuccessStatusCode, $"publish: {(int)publish.StatusCode} {await publish.Content.ReadAsStringAsync()}");

        using var published = JsonDocument.Parse(await (await GetDefinitionAsync(prodApi, token, definitionId)).Content.ReadAsStringAsync());
        var definition = Definition(published);
        var version = definition.GetProperty("version").GetInt32();

        await ExecuteAsync(prodApi.ConnectionString, """
            insert into releases (id, application_id, version, state) values (@release, @application, @version, 'Published');
            """, ("release", Guid.NewGuid()), ("application", applicationId), ("version", releaseVersion));
        await ExecuteAsync(prodApi.ConnectionString, """
            insert into release_workflows (release_id, workflow_definition_id, workflow_version)
            select id, @workflow, @workflowVersion from releases where application_id = @application and version = @version;
            """, ("application", applicationId), ("version", releaseVersion), ("workflow", definitionId), ("workflowVersion", version));

        return (definitionId, version);
    }

    public async Task<IReadOnlyList<(Guid Id, int Version, string State, int Workflows)>> ReleasesAsync()
    {
        await using var database = await OpenAsync(prodApi.ConnectionString);
        await using var command = new NpgsqlCommand("""
            select r.id, r.version, r.state, count(w.workflow_definition_id)
            from releases r left join release_workflows w on w.release_id = r.id
            where r.application_id = @application
            group by r.id, r.version, r.state
            order by r.version
            """, database);
        command.Parameters.AddWithValue("application", applicationId);
        await using var rows = await command.ExecuteReaderAsync();
        var releases = new List<(Guid, int, string, int)>();
        while (await rows.ReadAsync())
            releases.Add((rows.GetGuid(0), rows.GetInt32(1), rows.GetString(2), Convert.ToInt32(rows.GetInt64(3))));
        return releases;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var database = await OpenAsync(connectionString);
        await using var command = new NpgsqlCommand(sql, database);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var database = new NpgsqlConnection(connectionString);
        try
        {
            await database.OpenAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=elsa-studio-spike", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
