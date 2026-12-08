using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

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

    private static readonly string AccessConnectionString =
        "Host=localhost;Port=5432;Username=egx_access;Password=egx-access-dev-only;Database=egx_genesis";

    public KeycloakRealm Realm { get; } = new();

    public WebApplicationFactory<Program> Factory { get; } = new BffApiFactory();

    public async Task InitializeAsync()
    {
        // The Access module connects as egx_access, which exists only after the per-module
        // schema grants are applied (module-schemas.sql, issue #55). Idempotent, lock-guarded.
        await ModuleSchemas.ApplyAsync();

        await Realm.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        Factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// A "browser": one cookie jar across the Application subdomains and Keycloak itself
    /// (that jar is what makes SSO across subdomains observable). Requests to the throwaway
    /// realm go to the real Keycloak; every other host lands on the in-memory BFF.
    /// </summary>
    public HttpClient CreateBrowser() => new(
        new BrowserSession(new Uri(KeycloakRealm.Authority), Factory.Server.CreateHandler()));

    private sealed class BrowserSession(Uri realm, HttpMessageHandler app) : DelegatingHandler(app)
    {
        private readonly CookieJar cookies = new();
        private readonly HttpClient realmClient = new(new HttpClientHandler
        {
            UseCookies = false, // Set-Cookie must stay visible for the browser session's jar
            AllowAutoRedirect = false, // redirects are followed by hand, through the jar
        });

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = cookies.HeaderFor(request.RequestUri!);
            if (header.Length > 0)
                request.Headers.TryAddWithoutValidation("Cookie", header);
            var response = request.RequestUri!.Host == realm.Host && request.RequestUri.Port == realm.Port
                ? await SendThroughRealmAsync(request, cancellationToken)
                : await base.SendAsync(request, cancellationToken);

            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var cookie in setCookies)
                    cookies.Store(request.RequestUri, cookie);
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

    /// <summary>
    /// A cookie jar that ignores the Secure flag, like the P2 spike's: the throwaway dev realm
    /// runs on http, yet Keycloak 26 still marks its session cookies Secure, and the built-in
    /// CookieContainer then refuses to replay them. Domain and path rules are still honoured.
    /// Sessions live only for the length of a test.
    /// </summary>
    private sealed class CookieJar
    {
        private readonly List<JarCookie> cookies = [];

        public void Store(Uri requestUri, string setCookie)
        {
            var parts = setCookie.Split(';');
            var (name, value) = SplitNameValue(parts[0]);

            string domain = requestUri.Host, path = "/";
            var expired = false;
            foreach (var part in parts[1..])
            {
                var (attribute, attributeValue) = SplitNameValue(part);
                if (attribute.Equals("domain", StringComparison.OrdinalIgnoreCase) && attributeValue.Length > 0)
                    domain = attributeValue.TrimStart('.');
                else if (attribute.Equals("path", StringComparison.OrdinalIgnoreCase) && attributeValue.Length > 0)
                    path = attributeValue;
                else if (attribute.Equals("max-age", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(attributeValue, out var maxAge))
                    expired = maxAge == 0;
            }

            cookies.RemoveAll(cookie => cookie.Name == name && cookie.Domain == domain && cookie.Path == path);
            if (!expired && value.Length > 0)
                cookies.Add(new JarCookie(name, value, domain, path));
        }

        public string HeaderFor(Uri uri) => string.Join("; ", cookies
            .Where(cookie => uri.Host.EndsWith(cookie.Domain, StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith(cookie.Path, StringComparison.Ordinal))
            .Select(cookie => $"{cookie.Name}={cookie.Value}"));

        private static (string Name, string Value) SplitNameValue(string part)
        {
            var separator = part.IndexOf('=');
            return separator < 0
                ? (part.Trim(), string.Empty)
                : (part[..separator].Trim(), part[(separator + 1)..].Trim());
        }

        private sealed record JarCookie(string Name, string Value, string Domain, string Path);
    }
    private sealed class BffApiFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // In-memory config added last, so it overrides appsettings.json (UseSetting would not).
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = KeycloakRealm.Authority,
                    ["Auth:ClientId"] = KeycloakRealm.ClientId,
                    ["Auth:ClientSecret"] = KeycloakRealm.ClientSecret,
                    ["Auth:RequireHttpsMetadata"] = "false", // throwaway dev realm over http
                    ["Platform:Domain"] = PlatformDomain,
                    ["Access:ConnectionString"] = AccessConnectionString,
                }));
        }
    }
}
