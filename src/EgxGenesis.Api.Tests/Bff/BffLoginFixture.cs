using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using EgxGenesis.Api.Tests.Attachments;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// The single xunit fixture for the BFF login tests (issue #57): applies the per-module schema
/// grants (ADR-0001, issue #55), re-creates the throwaway Keycloak realm, and hosts the Api —
/// which is the BFF (ADR-0025) — with OIDC pointing at that realm and the platform domain set to
/// <c>egx.test</c>. Tests share it, so they run sequentially against one realm.
/// </summary>
public sealed class BffLoginFixture : IAsyncLifetime
{
    public const string PlatformDomain = "egx.test";
    public static readonly Uri HrOrigin = new("https://hr.egx.test");
    public static readonly Uri ProcurementOrigin = new("https://procurement.egx.test");
    /// <summary>#358: the Studio, Review and platform Admin live on the platform domain alone.</summary>
    public static readonly Uri PlatformOrigin = new($"https://{PlatformDomain}");

    public KeycloakRealm Realm { get; } = new();
    /// <summary>#79: the scanner the hosted scan worker calls; a test holds or sets a verdict.</summary>
    public FakeAttachmentScanner Scanner { get; } = new();
    /// <summary>#79: SeaweedFS is replaced in the fast suite.</summary>
    public InMemoryAttachmentStore Store { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }

    public BffLoginFixture() => Factory = new BffApiFactory(Realm.Authority, Scanner, Store);

    public async Task InitializeAsync()
    {
        await SeedDatabaseAsync();
        await Realm.InitializeAsync();
    }

    internal static async Task SeedDatabaseAsync()
    {
        // The versioned migrations provide the per-module schemas, Application registry,
        // Membership, BFF sessions and the audit trail; dev-seeds.sql registers hr and
        // procurement (issue #59: unregistered subdomains are rejected).
        await EgxGenesis.Worker.MigrationRunner.ApplyAsync(PostgresTestSettings.DeployConnectionString);
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var seed = new Npgsql.NpgsqlCommand(await File.ReadAllTextAsync("dev-seeds.sql"), conn);
        await seed.ExecuteNonQueryAsync();
        await using var platformIdentity = new Npgsql.NpgsqlCommand(
            """
            INSERT INTO access.service_identities (key, name, client_id, internal)
            VALUES ('platform-internal', 'Platform internal', 'platform-internal', true)
            ON CONFLICT (key) DO NOTHING
            """, conn);
        await platformIdentity.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Realm.DeleteAsync();
    }

    /// <summary>
    /// A "browser": one cookie jar across the Application subdomains and Keycloak itself
    /// (that jar is what makes SSO across subdomains observable). Requests to the throwaway
    /// realm go to the real Keycloak; every other host lands on the in-memory BFF.
    /// </summary>
    public HttpClient CreateBrowser(WebApplicationFactory<Program>? host = null) =>
        CreateBrowser((host ?? Factory).Server.CreateHandler());

    public HttpClient CreateBrowser(HttpMessageHandler app) => new(
        new BrowserSession(new Uri(Realm.Authority), app));

    internal static HttpClient CreateBrowser(WebApplicationFactory<Program> host, string authority) => new(
        new BrowserSession(new Uri(authority), host.Server.CreateHandler()));

    internal static HttpClient CreateBrowser(HttpMessageHandler app, string authority) => new(
        new BrowserSession(new Uri(authority), app));

    internal static WebApplicationFactory<Program> CreateApiFactory(
        string authority, IReadOnlyDictionary<string, string?>? overrides = null) =>
        new BffApiFactory(authority, new FakeAttachmentScanner(), new InMemoryAttachmentStore(), overrides);

    /// <summary>A host with extra test service overrides (for example a fake Mayan client).</summary>
    public WebApplicationFactory<Program> CreateHost(
        IReadOnlyDictionary<string, string?>? overrides, Action<IServiceCollection> extraServices) =>
        new BffApiFactory(Realm.Authority, Scanner, Store, overrides, extraServices);

    /// <summary>The antiforgery request token the SPA echoes in <c>X-CSRF-Token</c> (#244).</summary>
    public static async Task<string> CsrfTokenAsync(HttpClient browser, Uri? origin = null)
    {
        using var response = await browser.GetAsync(new Uri(origin ?? HrOrigin, "/bff/csrf"));
        response.EnsureSuccessStatusCode();
        return System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("No CSRF token issued.");
    }

    /// <summary>#244: clears Personal API Tokens without touching other suites' shared rows.</summary>
    public static async Task ResetPersonalTokensAsync()
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("TRUNCATE access.personal_tokens", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A second, independent host process against the same database and realm (ADR-0045):
    /// its start-up reload and its own <c>ActiveReleaseCache</c> are observable through its
    /// services. The caller disposes it.
    /// </summary>
    public WebApplicationFactory<Program> CreateHost(
        IReadOnlyDictionary<string, string?>? overrides = null, KeycloakRealm? realm = null)
        => new BffApiFactory((realm ?? Realm).Authority, Scanner, Store, overrides);

    /// <summary>
    /// #89: seeds the "claims" Application with its records-mode Endpoint "get-order", one
    /// order row and Service Identity "svc-claims" with no grant; returns the ids the
    /// Service Identity tests need. Idempotent across the tests sharing this fixture.
    /// </summary>
    public async Task<(Guid ApplicationId, Guid OrderId, Guid ServiceId, Guid AdminId)>
        SeedClaimsRecordsEndpointAsync(Guid? partnerId = null)
    {
        var applications = Factory.Services.GetRequiredService<IApplications>();
        var identities = Factory.Services.GetRequiredService<IServiceIdentities>();
        var keycloak = Factory.Services.GetRequiredService<IKeycloakServiceClients>();
        var adminId = await Realm.GetUserIdAsync("sara.adel");

        var application = await applications.FindBySlugAsync("claims")
            ?? await applications.CreateAsync("claims", "Claims")
            ?? throw new InvalidOperationException("Could not create the claims Application.");
        var activeRelease = await applications.GetActiveReleaseAsync(application.Id);
        var hasEndpoint = activeRelease is not null
            && await applications.GetReleaseDefinitionAsync(application.Id, activeRelease.ReleaseNo,
                DefinitionKind.Endpoint, "get-order") is not null;
        if (!hasEndpoint)
        {
            // Reset a claims Application left half-truncated by a shared-database test reset.
            await using (var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
            {
                await connection.OpenAsync();
                foreach (var sql in new[]
                         {
                             "UPDATE applications.applications SET active_release = NULL WHERE id = $1",
                             "DELETE FROM applications.definitions WHERE application_id = $1",
                             "DELETE FROM applications.definition_versions WHERE application_id = $1",
                             "DELETE FROM applications.releases WHERE application_id = $1",
                         })
                {
                    await using var clear = new Npgsql.NpgsqlCommand(sql, connection);
                    clear.Parameters.AddWithValue(application.Id);
                    await clear.ExecuteNonQueryAsync();
                }
            }
            const string model = """{"fields":[{"name":"amount","type":"number","required":true}]}""";
            const string endpoint =
                """{"method":"GET","path":"orders/{id:guid}","mode":"records","target":{"entity":"orders","operation":"get"},"async":false}""";
            await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataModel,
                "orders", model, 0);
            await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint,
                "get-order", endpoint, 0);
            var drafts = await applications.GetChangedDraftsAsync(application.Id);
            if (await applications.PublishAsync(application.Id, adminId, "seed", drafts, []) is null)
                throw new InvalidOperationException("Could not publish the claims Release.");
            // The clean-up above frees the Release number 1, so this Release can carry the number of
            // one the host already cached. Publish over HTTP refreshes the host; do the same (#492).
            await Factory.Services.GetRequiredService<ActiveReleaseSync>().SyncOnceAsync(default);
        }

        // A Service Identity is bound to one Partner (ADR-0032 amendment): bind the seed to a
        // Partner and own its order row by that Partner unless the caller chose one.
        var boundPartnerId = partnerId ?? await SeedPartnerAsync("Claims Partner");
        await keycloak.EnsureAsync("svc-claims");
        var service = await identities.FindByClientIdAsync("svc-claims")
            ?? await identities.CreateAsync("svc-claims", "Claims Service", "svc-claims", boundPartnerId);
        if (service.PartnerId != boundPartnerId)
        {
            await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await connection.OpenAsync();
            await using var update = new Npgsql.NpgsqlCommand(
                "UPDATE access.service_identities SET partner_id = $1 WHERE id = $2", connection);
            update.Parameters.AddWithValue(boundPartnerId);
            update.Parameters.AddWithValue(service.Id);
            await update.ExecuteNonQueryAsync();
        }
        await using (var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await connection.OpenAsync();
            await using var clear = new Npgsql.NpgsqlCommand(
                "DELETE FROM access.service_grants WHERE service_id = $1", connection);
            clear.Parameters.AddWithValue(service.Id);
            await clear.ExecuteNonQueryAsync();
        }

        var orderId = await SeedOrderAsync(application.Id, boundPartnerId);
        return (application.Id, orderId, service.Id, adminId);
    }

    /// <summary>#89: inserts one order row, optionally owned by a Partner, and returns its id.</summary>
    public async Task<Guid> SeedOrderAsync(Guid applicationId, Guid? partnerOwnerId = null)
    {
        var orderId = Guid.NewGuid();
        await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var insert = new Npgsql.NpgsqlCommand(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, data_model_version, revision, partner_owner_id)
            VALUES ($1, $2, 'orders', '{"amount":100}', 1, 1, $3)
            """, connection);
        insert.Parameters.AddWithValue(orderId);
        insert.Parameters.AddWithValue(applicationId);
        insert.Parameters.AddWithValue(partnerOwnerId is { } owner ? owner : DBNull.Value);
        await insert.ExecuteNonQueryAsync();
        return orderId;
    }

    /// <summary>#89: creates a linked row owned by a Partner for cross-Partner RLS tests.</summary>
    public async Task<Guid> SeedPartnerAsync(string name)
    {
        var partnerId = Guid.NewGuid();
        await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var insert = new Npgsql.NpgsqlCommand(
            "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)", connection);
        insert.Parameters.AddWithValue(partnerId);
        insert.Parameters.AddWithValue(Guid.NewGuid().ToString("N"));
        insert.Parameters.AddWithValue(name);
        await insert.ExecuteNonQueryAsync();
        return partnerId;
    }

    /// <summary>#89: mints a client-credentials token for a Service Identity and returns a
    /// client bound to the platform origin, ready for relative runtime paths.</summary>
    public async Task<(HttpClient Client, string Token)> ServiceClientAsync(string keyOrClientId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var lookup = new Npgsql.NpgsqlCommand(
            "SELECT client_id FROM access.service_identities WHERE key = $1 OR client_id = $1 LIMIT 1",
            connection);
        lookup.Parameters.AddWithValue(keyOrClientId);
        var clientId = (string?)await lookup.ExecuteScalarAsync()
            ?? throw new InvalidOperationException($"No Service Identity {keyOrClientId}.");
        var secret = await Realm.ClientSecretAsync(clientId);
        var token = await Realm.ClientCredentialsTokenAsync(clientId, secret);
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = PlatformOrigin });
        return (client, token);
    }

    /// <summary>Polls an Attachment download until it answers the expected status (#79).</summary>
    public static async Task WaitUntilDownloadStatusAsync(HttpClient client, Guid attachmentId,
        HttpStatusCode expected)
    {
        HttpStatusCode? last = null;
        await Eventually.WaitAsync(async () =>
        {
            using var response = await client.GetAsync(
                new Uri(HrOrigin, $"/api/attachments/{attachmentId}"));
            last = response.StatusCode;
            return response.StatusCode == expected;
        }, $"Attachment {attachmentId} download status {expected} (last: {last})");
    }

    private sealed class BrowserSession(Uri realm, HttpMessageHandler app) : DelegatingHandler(app)
    {
        private readonly CookieContainer cookies = new();

        private bool IsRealm(Uri uri) => uri.Host == realm.Host && uri.Port == realm.Port;

        // Local HTTPS is required for the BFF. For HTTP Keycloak on loopback, model
        // the browser exception that treats localhost as a trustworthy origin.
        private Uri CookieOrigin(Uri uri) => IsRealm(uri) && uri.IsLoopback
            ? new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps }.Uri
            : uri;
        private readonly HttpClient realmClient = new(new HttpClientHandler
        {
            UseCookies = false, // Set-Cookie must stay visible for the browser session's jar
            AllowAutoRedirect = false, // redirects are followed by hand, through the jar
        });

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = cookies.GetCookieHeader(CookieOrigin(request.RequestUri!));
            if (header.Length > 0)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            var response = IsRealm(request.RequestUri!)
                ? await SendThroughRealmAsync(request, cancellationToken)
                : await base.SendAsync(request, cancellationToken);

            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var cookie in setCookies)
                    cookies.SetCookies(CookieOrigin(request.RequestUri!), cookie);
            }
            return response;
        }

        private async Task<HttpResponseMessage> SendThroughRealmAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The outer HttpClient marks a request "already sent" the moment the handler chain
            // starts, so the realm leg needs a clone (headers plus buffered content).
            using var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                Content = await BufferContentAsync(request),
            };
            foreach (var header in request.Headers)
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

            // The browser session owns the only cookie jar; the realm client stays cookie-free.
            return await realmClient.SendAsync(clone, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                realmClient.Dispose();
            base.Dispose(disposing);
        }

        private static async Task<HttpContent?> BufferContentAsync(HttpRequestMessage request)
        {
            if (request.Content is null)
                return null;
            var buffer = new MemoryStream();
            await request.Content.CopyToAsync(buffer);
            buffer.Position = 0;
            var content = new StreamContent(buffer);
            foreach (var header in request.Content.Headers)
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return content;
        }
    }

    private sealed class BffApiFactory(
        string authority, FakeAttachmentScanner scanner, InMemoryAttachmentStore store,
        IReadOnlyDictionary<string, string?>? overrides = null,
        Action<IServiceCollection>? extraServices = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // In-memory config added last, so it overrides appsettings.json (UseSetting would not).
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var realmName = authority[(authority.LastIndexOf("/realms/", StringComparison.Ordinal) + "/realms/".Length)..];
                var settings = new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = authority,
                    ["Auth:ClientId"] = KeycloakRealm.ClientId,
                    ["Auth:ClientSecret"] = KeycloakRealm.ClientSecret,
                    ["Auth:AdminClientId"] = KeycloakRealm.AdminClientId,
                    ["Auth:AdminClientSecret"] = KeycloakRealm.AdminClientSecret,
                    ["Auth:ManageUsersClientId"] = KeycloakRealm.ManageUsersClientId,
                    ["Auth:ManageUsersClientSecret"] = KeycloakRealm.ManageUsersClientSecret,
                    ["Keycloak:AdminBaseUrl"] = KeycloakRealm.BaseUrl,
                    ["Keycloak:AdminRealm"] = realmName,
                    ["Keycloak:AdminClientId"] = KeycloakRealm.UserStatusClientId,
                    ["Keycloak:AdminClientSecret"] = KeycloakRealm.UserStatusClientSecret,
                    ["Auth:RequireHttpsMetadata"] = "false", // throwaway dev realm over http
                    ["Platform:Domain"] = PlatformDomain,
                    ["Platform:RuntimeAudience"] = "egx-api",
                    ["Platform:InternalClient:ClientId"] = KeycloakRealm.PlatformInternalClientId,
                    ["Platform:InternalClient:ClientSecret"] = KeycloakRealm.PlatformInternalClientSecret,
                    ["Platform:StudioUrl"] = "",
                    ["Platform:PublicPort"] = "", // the test hosts use the default port
                    // #363: tests opt in to the Elsa Studio client, so the shared one stays clean.
                    ["Auth:ElsaStudioClientId"] = "",
                    ["Access:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("access"),
                    ["Applications:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("applications"),
                    ["Applications:AppConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Records:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("records"),
                    ["Reporting:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("reporting"),
                    ["Endpoints:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Workflows:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("workflows"),
                    ["Audit:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("audit"),
                    ["OutageNotices:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Integrations:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("integrations"),
                    ["Audit:ReaderConnectionString"] = AuditFixture.ReaderConnectionString,
                    // #79: the scan worker runs in-process for tests; its store and scanner
                    // are the doubles above, so no SeaweedFS or ClamAV is involved.
                    ["Attachments:ScanPollMilliseconds"] = "100",
                    ["Attachments:UploadsPerMinute"] = "60",
                };
                foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
                    settings[key] = value;
                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAttachmentStore>();
                services.AddSingleton<IAttachmentStore>(store);
                services.RemoveAll<IAttachmentScanner>();
                services.AddSingleton<IAttachmentScanner>(scanner);
                services.AddHostedService<AttachmentScanWorker>();
                extraServices?.Invoke(services);
            });
        }
    }
}
