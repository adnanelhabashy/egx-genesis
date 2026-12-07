using System.Net;
using System.Net.Http.Json;

namespace EgxGenesis.Api.Tests.Spikes;

/// <summary>
/// P8 gate (issue #49): prove the catch-all Dynamic API dispatcher from ADR-0008 —
/// publish without restart on two hosts (ADR-0045 refresh), OpenAPI 3.1 with bundled
/// Swagger UI, 422 idempotency, Personal API Token revocation within the ADR-0031
/// 5-minute cache bound, and approximate per-node rate limits (ADR-0042).
/// </summary>
[Collection("Postgres")]
public sealed class DynamicApiDispatcherTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly DynamicApiSpike spike = new();

    public Task InitializeAsync() => spike.InitializeAsync();

    public Task DisposeAsync() => spike.DisposeAsync();

    [Fact]
    public async Task Publish_adds_a_route_on_both_hosts_without_restart()
    {
        await spike.PublishAsync("demo", 1, [new RouteDef("GET", "/items", "listItems")]);
        var hostA = await spike.StartHostAsync("host-a", DynamicApiHostOptions.Defaults);
        var hostB = await spike.StartHostAsync("host-b", DynamicApiHostOptions.Defaults);
        var token = await spike.CreateTokenAsync("creator-1");
        try
        {
            // The internal refresh Endpoint is authenticated as a Service Identity (ADR-0032).
            using var forbidden = await hostA.Client.PostAsync(hostA.BaseUrl + "/internal/refresh-release", null);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

            await spike.RefreshHostAsync(hostA);
            await spike.RefreshHostAsync(hostB);
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(hostA, token, "/api/runtime/demo/v1/items"));
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(hostB, token, "/api/runtime/demo/v1/items"));

            // Publish a second release adding /items2. Host A learns it via the direct
            // refresh Endpoint (ADR-0045) while the very same process keeps serving…
            await spike.PublishAsync("demo", 1,
            [
                new RouteDef("GET", "/items", "listItems"),
                new RouteDef("GET", "/items2", "listItems2"),
            ]);
            await spike.RefreshHostAsync(hostA);
            Assert.Contains("listItems2", await GetStringAsync(hostA, token, "/api/runtime/demo/v1/items2"));

            // …and host B still serves its last confirmed snapshot: no per-request database
            // polling, which is exactly what makes the refresh a confirmed step of Publish.
            Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(hostB, token, "/api/runtime/demo/v1/items2"));
            await spike.RefreshHostAsync(hostB);
            Assert.Contains("listItems2", await GetStringAsync(hostB, token, "/api/runtime/demo/v1/items2"));
            // The existing route keeps answering across the publish.
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(hostA, token, "/api/runtime/demo/v1/items"));
            // An unknown path is a 404, and an unknown Application has no active release to serve.
            Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(hostA, token, "/api/runtime/demo/v1/nope"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetStatusAsync(hostA, token, "/api/runtime/unknown/v1/items"));
        }
        finally
        {
            await hostA.DisposeAsync();
            await hostB.DisposeAsync();
        }
    }

    [Fact]
    public async Task Openapi_31_document_is_generated_at_publish_and_swagger_ui_is_bundled()
    {
        await spike.PublishAsync("demo", 1,
        [
            new RouteDef("POST", "/submissions", "createSubmission"),
            new RouteDef("GET", "/items", "listItems"),
        ]);
        var host = await spike.StartHostAsync("host-a", DynamicApiHostOptions.Defaults);
        try
        {
            await spike.RefreshHostAsync(host);

            // The Release's OpenAPI 3.1 document is served as stored at Publish (ADR-0008).
            var doc = await host.Client.GetFromJsonAsync<System.Text.Json.JsonDocument>(host.BaseUrl + "/openapi/demo/v1.json");
            // Microsoft.OpenApi 2.13.1 emits the 3.1.1 errata revision — still the OpenAPI 3.1 line.
            Assert.StartsWith("3.1", doc!.RootElement.GetProperty("openapi").GetString());
            var paths = doc.RootElement.GetProperty("paths");
            Assert.True(paths.TryGetProperty("/api/runtime/demo/v1/submissions", out var post));
            Assert.True(post.TryGetProperty("post", out _));
            Assert.True(paths.TryGetProperty("/api/runtime/demo/v1/items", out var get));
            Assert.True(get.TryGetProperty("get", out _));

            // Swagger UI is bundled (offline, ADR-0010): it references local assets only.
            var html = await host.Client.GetStringAsync(host.BaseUrl + "/docs/index.html");
            Assert.Contains("swagger-ui-bundle.js", html);
            Assert.Contains("swagger-ui.css", html);
            Assert.DoesNotContain("unpkg.com", html);
            Assert.DoesNotContain("cdn.jsdelivr", html);
            using var css = await host.Client.GetAsync(host.BaseUrl + "/docs/swagger-ui.css");
            using var bundle = await host.Client.GetAsync(host.BaseUrl + "/docs/swagger-ui-bundle.js");
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Same_key_with_different_payload_returns_422_and_same_payload_replays()
    {
        await spike.PublishAsync("demo", 1, [new RouteDef("POST", "/submissions", "createSubmission")]);
        var host = await spike.StartHostAsync("host-a", DynamicApiHostOptions.Defaults);
        var token = await spike.CreateTokenAsync("partner-user");
        try
        {
            await spike.RefreshHostAsync(host);

            // The IETF idempotency draft requires the key on idempotent requests.
            Assert.Equal(HttpStatusCode.BadRequest, await PostStatusAsync(host, token, """{"isin":"EGS123"}""", idempotencyKey: null));

            const string payload = """{"isin":"EGS123"}""";
            using var first = await PostAsync(host, token, payload, "key-1");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var firstBody = await first.Content.ReadAsStringAsync();

            // Same key + same payload: the stored response replays without a second dispatch.
            // (jsonb normalizes whitespace on storage, so compare the parsed documents.)
            using var retry = await PostAsync(host, token, payload, "key-1");
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(firstBody),
                System.Text.Json.Nodes.JsonNode.Parse(await retry.Content.ReadAsStringAsync())));
            Assert.Equal(1, await spike.CountCallsAsync("demo", "createSubmission"));

            // Same key + different payload: 422 Unprocessable Content (ADR-0008).
            using var conflict = await PostAsync(host, token, """{"isin":"EGS999"}""", "key-1");
            Assert.Equal((HttpStatusCode)422, conflict.StatusCode);
            Assert.Contains("application/problem", conflict.Content.Headers.ContentType?.MediaType);
            Assert.Equal(1, await spike.CountCallsAsync("demo", "createSubmission"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Disabled_users_token_stops_working_within_the_cache_ttl_bound()
    {
        // The enforced cache bound must never exceed ADR-0031's 5-minute worst case.
        Assert.True(DynamicApiHostOptions.ProductionTokenCacheTtl <= TimeSpan.FromMinutes(5));

        await spike.PublishAsync("demo", 1, [new RouteDef("GET", "/items", "listItems")]);
        // A short TTL stands in for the 5-minute production bound so the suite stays fast;
        // what is proven is the revalidation path and that rejection happens within the bound.
        var host = await spike.StartHostAsync("host-a", DynamicApiHostOptions.FastRevocation);
        var token = await spike.CreateTokenAsync("partner-user");
        try
        {
            await spike.RefreshHostAsync(host);
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(host, token, "/api/runtime/demo/v1/items"));

            // The Keycloak event listener pushes the disable (ADR-0031). The cached
            // "enabled" verdict may be honoured until it expires…
            var disabledAt = DateTimeOffset.UtcNow;
            await spike.DisableUserAsync("partner-user");
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(host, token, "/api/runtime/demo/v1/items"));

            // …and every call after the TTL revalidates against the token store and is rejected.
            var status = HttpStatusCode.OK;
            while (status == HttpStatusCode.OK && DateTimeOffset.UtcNow - disabledAt < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(200);
                status = await GetStatusAsync(host, token, "/api/runtime/demo/v1/items");
            }

            Assert.Equal(HttpStatusCode.Unauthorized, status);
            var elapsed = DateTimeOffset.UtcNow - disabledAt;
            Assert.True(elapsed <= DynamicApiHostOptions.FastRevocation.TokenCacheTtl + TimeSpan.FromSeconds(2),
                $"rejection took {elapsed}, beyond the cache TTL bound");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Per_node_rate_limit_rejects_with_429_and_retry_after_without_affecting_the_other_host()
    {
        await spike.PublishAsync("demo", 1, [new RouteDef("GET", "/items", "listItems")]);
        // 5 permits per 10-second window: small enough to exhaust, long enough to stay deterministic.
        var hostA = await spike.StartHostAsync("host-a", DynamicApiHostOptions.TightRateLimit);
        var hostB = await spike.StartHostAsync("host-b", DynamicApiHostOptions.TightRateLimit);
        var token = await spike.CreateTokenAsync("partner-user");
        try
        {
            await spike.RefreshHostAsync(hostA);
            await spike.RefreshHostAsync(hostB);

            // The sixth call within one window exhausts host A's share: 429 with Retry-After (ADR-0042).
            using var last = await ExhaustWindowAsync(hostA, token);
            Assert.Equal((HttpStatusCode)429, last.StatusCode);
            Assert.NotNull(last.Headers.RetryAfter);
            Assert.True(last.Headers.RetryAfter!.Delta <= DynamicApiHostOptions.TightRateLimit.RateLimitWindow);

            // Counters are per process, so the other node still serves the same caller.
            Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(hostB, token, "/api/runtime/demo/v1/items"));
        }
        finally
        {
            await hostA.DisposeAsync();
            await hostB.DisposeAsync();
        }
    }

    private async Task<HttpResponseMessage> ExhaustWindowAsync(DynamicApiHost host, ApiToken token)
    {
        var permits = DynamicApiHostOptions.TightRateLimit.RateLimitPermits;
        for (var i = 0; i < permits; i++)
        {
            using var response = await GetAsync(host, token, "/api/runtime/demo/v1/items");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        return await GetAsync(host, token, "/api/runtime/demo/v1/items");
    }

    private static async Task<HttpResponseMessage> GetAsync(DynamicApiHost host, ApiToken token, string path)
    {
        var request = token.Authorize(new HttpRequestMessage(HttpMethod.Get, host.BaseUrl + path));
        return await host.Client.SendAsync(request).WaitAsync(Timeout);
    }

    private static async Task<HttpStatusCode> GetStatusAsync(DynamicApiHost host, ApiToken token, string path)
    {
        using var request = token.Authorize(new HttpRequestMessage(HttpMethod.Get, host.BaseUrl + path));
        using var response = await host.Client.SendAsync(request).WaitAsync(Timeout);
        return response.StatusCode;
    }

    private static async Task<string> GetStringAsync(DynamicApiHost host, ApiToken token, string path)
    {
        using var request = token.Authorize(new HttpRequestMessage(HttpMethod.Get, host.BaseUrl + path));
        using var response = await host.Client.SendAsync(request).WaitAsync(Timeout);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpStatusCode> PostStatusAsync(DynamicApiHost host, ApiToken token, string json, string? idempotencyKey)
    {
        using var response = await PostAsync(host, token, json, idempotencyKey);
        return response.StatusCode;
    }

    private static async Task<HttpResponseMessage> PostAsync(DynamicApiHost host, ApiToken token, string json, string? idempotencyKey)
    {
        using var request = token.Authorize(new HttpRequestMessage(HttpMethod.Post, host.BaseUrl + "/api/runtime/demo/v1/submissions"));
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        return await host.Client.SendAsync(request).WaitAsync(Timeout);
    }
}
