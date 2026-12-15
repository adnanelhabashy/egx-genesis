using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using EgxGenesis.Api.Tests.Attachments;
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
        // The versioned migrations provide the per-module schemas, Application registry,
        // Membership, BFF sessions and the audit trail; dev-seeds.sql registers hr and
        // procurement (issue #59: unregistered subdomains are rejected).
        await EgxGenesis.Worker.MigrationRunner.ApplyAsync(PostgresTestSettings.DeployConnectionString);
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var seed = new Npgsql.NpgsqlCommand(await File.ReadAllTextAsync("dev-seeds.sql"), conn);
        await seed.ExecuteNonQueryAsync();

        await Realm.InitializeAsync();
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
        IReadOnlyDictionary<string, string?>? overrides = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // In-memory config added last, so it overrides appsettings.json (UseSetting would not).
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = authority,
                    ["Auth:ClientId"] = KeycloakRealm.ClientId,
                    ["Auth:ClientSecret"] = KeycloakRealm.ClientSecret,
                    ["Auth:AdminClientId"] = KeycloakRealm.AdminClientId,
                    ["Auth:AdminClientSecret"] = KeycloakRealm.AdminClientSecret,
                    ["Auth:ManageUsersClientId"] = KeycloakRealm.ManageUsersClientId,
                    ["Auth:ManageUsersClientSecret"] = KeycloakRealm.ManageUsersClientSecret,
                    ["Auth:RequireHttpsMetadata"] = "false", // throwaway dev realm over http
                    ["Platform:Domain"] = PlatformDomain,
                    ["Platform:StudioUrl"] = "",
                    ["Platform:PublicPort"] = "", // the test hosts use the default port
                    // #363: tests opt in to the Elsa Studio client, so the shared one stays clean.
                    ["Auth:ElsaStudioClientId"] = "",
                    ["Access:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("access"),
                    ["Applications:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("applications"),
                    ["Applications:AppConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Records:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("records"),
                    ["Endpoints:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Workflows:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("workflows"),
                    ["Audit:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("audit"),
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
            });
        }
    }
}
