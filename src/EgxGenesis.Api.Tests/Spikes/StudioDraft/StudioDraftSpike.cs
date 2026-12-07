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
            new HashSet<string>([KeycloakSpike.ReleaseServiceRole]));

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
                elsa_version_id text not null,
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

    internal sealed record WorkflowPin(string DefinitionId, int Version, string ElsaVersionId)
    {
        public static WorkflowPin Read(JsonElement definition) => new(
            definition.GetProperty("definitionId").GetString()!,
            definition.GetProperty("version").GetInt32(),
            definition.GetProperty("id").GetString()!);
    }

    internal sealed record ApplicationPackage(int ReleaseVersion, WorkflowPin Workflow, JsonElement Definition);

    internal async Task<byte[]> ExportPackageAsync(int releaseVersion, string token, string definitionId)
    {
        using var exported = await ExportAsync(DevApi, token, definitionId);
        exported.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await exported.Content.ReadAsByteArrayAsync());
        var definition = Definition(document);
        return JsonSerializer.SerializeToUtf8Bytes(new ApplicationPackage(releaseVersion, WorkflowPin.Read(definition), definition));
    }

    internal async Task PromoteIntoReleaseAsync(byte[] exportedPackage)
    {
        var package = JsonSerializer.Deserialize<ApplicationPackage>(exportedPackage)!;
        Assert.Equal(package.Workflow, WorkflowPin.Read(package.Definition));
        var token = await ReleaseServiceTokenAsync();

        using var import = await ImportAsync(ProdApi, token, JsonSerializer.SerializeToUtf8Bytes(package.Definition));
        import.EnsureSuccessStatusCode();
        using var importedDocument = JsonDocument.Parse(await import.Content.ReadAsByteArrayAsync());
        var imported = Definition(importedDocument);
        Assert.False(imported.GetProperty("isPublished").GetBoolean());
        var importedWorkflow = WorkflowPin.Read(imported);
        Assert.Equal(package.Workflow.DefinitionId, importedWorkflow.DefinitionId);

        using var publish = await PublishAsync(ProdApi, token, importedWorkflow.DefinitionId);
        publish.EnsureSuccessStatusCode();
        var published = await GetPublishedVersionAsync(importedWorkflow.ElsaVersionId, token);
        Assert.Equal(importedWorkflow, published);

        // Activate a complete Release in one statement. Preserve the source Version
        // in the manifest and use Elsa's exact target row identity for execution.
        await ExecuteAsync(ProdApi.ConnectionString, """
            with release as (
                insert into releases (id, application_id, version, state)
                values (@release, @application, @version, 'Published') returning id
            )
            insert into release_workflows (release_id, workflow_definition_id, workflow_version, elsa_version_id)
            select id, @workflow, @workflowVersion, @elsaVersionId from release;
            """, ("release", Guid.NewGuid()), ("application", applicationId), ("version", package.ReleaseVersion),
            ("workflow", package.Workflow.DefinitionId), ("workflowVersion", package.Workflow.Version),
            ("elsaVersionId", published.ElsaVersionId));
    }

    internal async Task<WorkflowPin> GetPublishedVersionAsync(string rowId, string token)
    {
        using var result = await SendAsync(ProdApi, token, HttpMethod.Get, $"/workflow-definitions/by-id/{rowId}");
        result.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync());
        var definition = Definition(document);
        Assert.True(definition.GetProperty("isPublished").GetBoolean());
        return WorkflowPin.Read(definition);
    }

    internal async Task<IReadOnlyList<(int Version, string State, WorkflowPin Workflow)>> ReleasesAsync()
    {
        await using var database = await OpenAsync(ProdApi.ConnectionString);
        await using var command = new NpgsqlCommand("""
            select r.version, r.state, w.workflow_definition_id, w.workflow_version, w.elsa_version_id
            from releases r left join release_workflows w on w.release_id = r.id
            where r.application_id = @application
            order by r.version
            """, database);
        command.Parameters.AddWithValue("application", applicationId);
        await using var rows = await command.ExecuteReaderAsync();
        var releases = new List<(int, string, WorkflowPin)>();
        while (await rows.ReadAsync())
        {
            releases.Add((rows.GetInt32(0), rows.GetString(1),
                new WorkflowPin(rows.GetString(2), rows.GetInt32(3), rows.GetString(4))));
        }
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
