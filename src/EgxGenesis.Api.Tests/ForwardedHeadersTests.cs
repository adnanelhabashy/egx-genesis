using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// The API sits behind a load balancer (ADR-0044), so the browser's scheme and client address
/// arrive in X-Forwarded-* headers. They must be honoured from the configured proxies and
/// ignored from everyone else, or a caller could forge the scheme the CSRF origin check
/// compares against (ADR-0025).
/// </summary>
public class ForwardedHeadersTests
{
    // An /api write is cookie-authenticated, so the CSRF middleware compares the Origin with
    // the scheme it believes the request arrived on. The path is unmapped on purpose: the
    // middleware answers before routing, so no session is needed to observe the decision.
    private const string ProtectedPath = "/api/runtime/probe";

    [Fact]
    public async Task Forwarded_headers_from_an_untrusted_caller_are_ignored()
    {
        using var factory = Host(remote: "203.0.113.7", proxies: "10.0.0.5");
        using var client = Client(factory);

        var response = await client.PostAsync(ProtectedPath, content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("origin_mismatch", await Error(response));
    }

    [Fact]
    public async Task Forwarded_headers_are_ignored_when_no_proxy_is_configured()
    {
        using var factory = Host(remote: "10.0.0.5", proxies: null);
        using var client = Client(factory);

        var response = await client.PostAsync(ProtectedPath, content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("origin_mismatch", await Error(response));
    }

    [Fact]
    public async Task Forwarded_headers_from_a_trusted_proxy_are_honoured()
    {
        using var factory = Host(remote: "10.0.0.5", proxies: "10.0.0.5");
        using var client = Client(factory);

        var response = await client.PostAsync(ProtectedPath, content: null);

        // The forwarded scheme matches the Origin, so the request gets as far as the
        // antiforgery token, which this caller does not have.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("csrf_required", await Error(response));
    }

    [Fact]
    public async Task Forwarded_headers_from_a_trusted_network_are_honoured()
    {
        using var factory = Host(remote: "10.0.0.5", proxies: null, networks: "10.0.0.0/24");
        using var client = Client(factory);

        var response = await client.PostAsync(ProtectedPath, content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("csrf_required", await Error(response));
    }

    private static WebApplicationFactory<Program> Host(string remote, string? proxies, string? networks = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Edge:KnownProxies"] = proxies,
                    ["Edge:KnownNetworks"] = networks,
                }));
            builder.ConfigureServices(services =>
                services.AddTransient<IStartupFilter>(_ => new RemoteAddressStartupFilter(IPAddress.Parse(remote))));
        });

    // A logout is a cookie-authenticated write, so the CSRF middleware compares the Origin with
    // the scheme it believes the request arrived on.
    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "dev.localhost";
        client.DefaultRequestHeaders.Add("Origin", "https://dev.localhost");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return client;
    }

    private static async Task<string?> Error(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())?["error"];

    private sealed class RemoteAddressStartupFilter(IPAddress remote) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, next) =>
            {
                context.Connection.RemoteIpAddress = remote;
                await next();
            });
            next(app);
        };
    }
}
