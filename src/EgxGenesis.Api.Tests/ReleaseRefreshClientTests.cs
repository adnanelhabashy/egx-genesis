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
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, _ => Task.FromResult("internal-token"));

        var failures = await client.RefreshAllAsync(App, 3);

        Assert.Empty(failures);
        Assert.Equal(
            ["http://h1:8080/internal/releases/refresh", "http://h2:8080/internal/releases/refresh"],
            handler.Calls.Select(c => c.Url).Order().ToArray());
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal("Bearer internal-token", call.Token);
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
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, _ => Task.FromResult("internal-token"));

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
        var client = new ReleaseRefreshClient(new HttpClient(handler), Hosts, _ => Task.FromResult("internal-token"));

        var failures = await client.RefreshAllAsync(App, 3);

        var failure = Assert.Single(failures);
        Assert.Contains("h2", failure);
        Assert.Contains("500", failure);
    }

    [Fact]
    public async Task A_host_that_hangs_is_named_once_the_timeout_passes_and_does_not_hold_the_others()
    {
        var handler = new StubHandler(request => request.RequestUri!.Host == "h1"
            ? null // never answers
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = new ReleaseRefreshClient(
            new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) }, Hosts,
            _ => Task.FromResult("internal-token"));

        var failures = await client.RefreshAllAsync(App, 3);

        Assert.Contains("h1", Assert.Single(failures));
        Assert.Contains("unreachable", failures[0]);
    }

    private sealed record Call(string Url, string? Token, string Body);

    // respond returns null for a host that never answers.
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Call> calls = new();
        public IReadOnlyList<Call> Calls => calls.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Enqueue(new Call(
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var response = respond(request);
            if (response is null)
                await Task.Delay(Timeout.Infinite, cancellationToken); // until HttpClient's timeout cancels it
            return response!;
        }
    }
}
