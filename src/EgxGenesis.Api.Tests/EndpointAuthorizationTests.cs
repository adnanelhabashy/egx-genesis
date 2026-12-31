using System.Net;
using System.Net.Http.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.StudioHost;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #190: deny by default. An endpoint that forgets its authorization policy must answer
/// 401, not serve anonymously. The fallback policy requires the cookie session; only the routes
/// on the static allowlist below are anonymous, and each entry exists for a written reason
/// (see the issue and the PR).
/// </summary>
public sealed class EndpointAuthorizationTests : IClassFixture<WebApplicationFactory<Program>>
{
    /// <summary>The complete anonymous surface: exact HTTP method + route pattern, per host.
    /// Controller route patterns have no leading slash, so neither do these entries.</summary>
    private static readonly (string Method, string Route)[] Allowlist =
    [
        ("GET", "healthz"),                    // API + Studio + worker: health probes carry no credentials
        ("POST", "api/csp-report"),            // API: browsers post CSP violations with no session and no CSRF token (#185)
        ("GET", "bff/login"),                  // API: starts the OIDC challenge; the challenge itself is the login
        ("GET", "bff/user"),                   // API: the handler answers its own 401 JSON contract
        ("POST", "bff/backchannel-logout"),    // API: Keycloak posts a signed RS256 logout token (#192)
        ("GET", "_framework/blazor.web.js"),   // Studio: the Blazor script loads before the cookie exists
        ("GET", "denied"),                     // Studio: the 403 landing page must render anonymously
        ("GET", "authentication/login"),       // Studio: Elsa's challenge entry point; without it the fallback
                                               // would 401 the very route the challenge redirects to
        ("GET", "elsa/api/package/version"),   // Studio: Elsa's own version probe ships [AllowAnonymous]; no
                                               // data, kept as-is and listed in the PR (#190)
        ("GET", "elsa/api/events/trigger"),    // Studio: Elsa's event hook ships [AllowAnonymous]; kept as-is
        ("POST", "elsa/api/bookmarks/resume"), // Studio: Elsa's bookmark resume ships [AllowAnonymous]; kept as-is
        ("GET", "elsa/api/bookmarks/resume"),  // Studio: same endpoint, second verb
        // T9 (ADR-0061): the public Email Approval confirm/sign/receipt API uses its own
        // single-use ticket cookie + CSRF and shares no session with the BFF sign-in.
        ("POST", "api/sign/{token}/verify"),
        ("POST", "api/sign/enroll/{handoffCode}/confirm"), // T16: approver completes the admin-assisted TOTP handoff on their own device
        ("GET", "api/sign/session"),
        ("GET", "api/sign/session/pages/{page:int}"),
        ("POST", "api/sign/session/decision"),
        ("GET", "api/sign/session/receipt"),
    ];

    private readonly WebApplicationFactory<Program> factory;

    public EndpointAuthorizationTests(WebApplicationFactory<Program> factory) => this.factory = factory;

    [Fact]
    public async Task Anonymous_call_to_unannotated_endpoint_is_401()
    {
        // AuthorizationTestHost is new in this file: it calls the production AddPlatformAuthorization,
        // registers the cookie scheme with OnRedirectToLogin = 401, and maps the endpoint passed in.
        await using var host = await AuthorizationTestHost.CreateAsync(app => app.MapGet("/bare", () => "ran"));
        var response = await host.GetTestClient().GetAsync("/bare");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode); // not 302
        Assert.DoesNotContain("ran", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Every_endpoint_is_authorized_or_allowlisted()
    {
        var anonymous = new HashSet<(string Method, string Route)>();

        // The API factory host is started by WebApplicationFactory, so its data sources live in DI.
        AssertEndpoints(
            factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>(), factory.Services,
            expectFallbackPolicy: true, anonymous);

        // The Studio and worker hosts are built, never started: no request is sent and nothing is
        // contacted; their data sources are read straight from the route builder.
        var studio = StudioHostFactory.Create(TestStudioOptions(), ["--environment=Development"]);
        await using (studio)
            AssertEndpoints(((IEndpointRouteBuilder)studio).DataSources, studio.Services, expectFallbackPolicy: true,
                anonymous);

        // The worker has no user authentication; its two routes sit on the allowlist.
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var worker = WorkerHost.Build(
        [
            $"--Applications:ConnectionString={configuration["Applications:ConnectionString"]}",
            $"--Access:ConnectionString={configuration["Access:ConnectionString"]}",
            $"--Records:ConnectionString={configuration["Records:ConnectionString"]}",
            $"--Workflows:ConnectionString={configuration["Workflows:ConnectionString"]}",
        ]);
        await using (worker)
            AssertEndpoints(((IEndpointRouteBuilder)worker).DataSources, worker.Services, expectFallbackPolicy: false,
                anonymous);

        // The anonymous surface of all three hosts together is exactly the static allowlist: no
        // anonymous route may be missing from it, and every entry on it must exist anonymously.
        Assert.Equal(
            Allowlist.OrderBy(entry => entry.Route).ThenBy(entry => entry.Method),
            anonymous.OrderBy(entry => entry.Route).ThenBy(entry => entry.Method));
    }

    [Fact]
    public async Task Protected_routes_answer_401_not_302()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/design/applications/hr/draft");
        // The platform domain itself: the host middleware needs no Application lookup.
        request.Headers.Host = "dev.localhost";
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(response.Headers.Location is not null, "A protected route must not redirect (302).");
    }

    private static StudioHostOptions TestStudioOptions() =>
        new(
            RealmUrl: "http://127.0.0.1:9/realms/test", // never contacted: the host is built, not started
            ClientId: "studio-test",
            ClientSecret: "elsa-studio-dev-only",
            PlatformDomain: "egx.test",
            ApplicationsConnectionString: "Host=127.0.0.1;Port=5432;Database=egx_genesis",
            AccessConnectionString: "Host=127.0.0.1;Port=5432;Database=egx_genesis",
            RecordsConnectionString: "Host=127.0.0.1;Port=5432;Database=egx_genesis",
            WorkflowsConnectionString: "Host=127.0.0.1;Port=5432;Database=egx_genesis",
            RuntimeAudience: "egx-api",
            TlsCertificate: null,
            ListenUrl: "http://127.0.0.1:0",
            ReportingConnectionString: "Host=127.0.0.1;Port=5432;Database=egx_genesis");

    private static void AssertEndpoints(IEnumerable<EndpointDataSource> dataSources, IServiceProvider services,
        bool expectFallbackPolicy, HashSet<(string Method, string Route)> anonymous)
    {
        AuthorizationPolicy? fallback = null;
        if (expectFallbackPolicy)
        {
            fallback = services.GetRequiredService<IAuthorizationPolicyProvider>().GetFallbackPolicyAsync().GetAwaiter().GetResult();
            Assert.NotNull(fallback);
        }

        var endpoints = dataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        Assert.NotEmpty(endpoints);
        foreach (var endpoint in endpoints)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["(any)"];
            // Controller route patterns have no leading slash (e.g. "authentication/login").
            var route = (endpoint.RoutePattern.RawText ?? "").TrimStart('/');
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                foreach (var method in methods)
                    anonymous.Add((method, route));
                Assert.True(
                    Allowlist.Any(entry => entry.Route == route && methods.Contains(entry.Method)),
                    $"Anonymous endpoint {string.Join(',', methods)} {route} is not on the allowlist.");
                continue;
            }
            Assert.True(
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0 || fallback is not null,
                $"Endpoint {string.Join(',', methods)} {route} has no authorization and the host has no fallback policy.");
        }
    }
}

/// <summary>A minimal host for the fallback-policy test: the production registration plus a
/// cookie scheme whose challenge is a 401, like the BFF's (BffAuthentication.OnRedirectToLogin).</summary>
internal static class AuthorizationTestHost
{
    public static async Task<WebApplication> CreateAsync(Action<IEndpointRouteBuilder> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPlatformAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        map(app);
        await app.StartAsync();
        return app;
    }
}
