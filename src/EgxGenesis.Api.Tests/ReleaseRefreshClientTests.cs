using System.Net;
using EgxGenesis.Api;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// ADR-0045, issue #61: Publish's final step calls the internal refresh Endpoint on every
/// configured host and reports success only when all of them confirm. Transport is a stub —
/// the real Endpoint is covered by PublishRollbackTests through the hosted Api.
/// </summary>
public sealed class ReleaseRefreshClientTests
{
    private static readonly Guid App = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Uri[] Hosts = [new("http://h1:8080"), new("http://h2:8080")];

    [Fact]
    public async Task Every_host_is_called_and_all_confirmations_mean_success()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, "internal-token");

        var failures = await client.RefreshAllAsync(App, 3);

        Assert.Empty(failures);
        Assert.Equal(
            ["http://h1:8080/internal/releases/refresh", "http://h2:8080/internal/releases/refresh"],
            handler.Calls.Select(c => c.Url).ToArray());
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal("internal-token", call.Token);
            Assert.Contains($"\"applicationId\":\"{App}\"", call.Body);
            Assert.Contains("\"releaseNo\":3", call.Body);
        });
    }

    [Fact]
    public async Task A_host_that_is_down_is_named_and_the_rest_are_still_refreshed()
    {
        var handler = new StubHandler(request => request.RequestUri!.Host == "h1"
            ? throw new HttpRequestException("connection refused")
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, "internal-token");

        var failures = await client.RefreshAllAsync(App, 3);

        var failure = Assert.Single(failures);
        Assert.Contains("h1", failure);
        Assert.Equal(2, handler.Calls.Count); // the down host did not stop the fan-out
    }

    [Fact]
    public async Task A_host_that_refuses_the_refresh_is_named()
    {
        var handler = new StubHandler(request => new HttpResponseMessage(
            request.RequestUri!.Host == "h2" ? HttpStatusCode.InternalServerError : HttpStatusCode.NoContent));
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, "internal-token");

        var failures = await client.RefreshAllAsync(App, 3);

        var failure = Assert.Single(failures);
        Assert.Contains("h2", failure);
        Assert.Contains("500", failure);
    }

    private sealed record Call(string Url, string? Token, string Body);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(new Call(
                request.RequestUri!.ToString(),
                request.Headers.TryGetValues("X-Internal-Token", out var values) ? values.Single() : null,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }
}
