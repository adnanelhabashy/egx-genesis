using System.Net;
using System.Net.Sockets;
using System.Text;
using EgxGenesis.Modules.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

public sealed class EgressGuardTests
{
    [Theory]
    [InlineData("127.0.0.1", "loopback")]
    [InlineData("169.254.1.1", "link_local")]
    [InlineData("0.0.0.0", "unspecified")]
    [InlineData("0.1.2.3", "unspecified")]
    [InlineData("224.0.0.1", "multicast")]
    [InlineData("::ffff:127.0.0.1", "loopback")]
    [InlineData("::1", "loopback")]
    [InlineData("fe80::1", "link_local")]
    [InlineData("::", "unspecified")]
    [InlineData("ff02::1", "multicast")]
    [InlineData("10.0.0.1", "private_range")]
    [InlineData("100.64.0.1", "private_range")]
    [InlineData("172.16.0.1", "private_range")]
    [InlineData("192.168.1.1", "private_range")]
    [InlineData("fd00::1", "private_range")]
    public async Task Refuses_loopback_and_link_local(string address, string reason)
    {
        var source = TestSource.Allowing("198.51.100.10/32");
        var guard = new EgressGuard(new FakeResolver(IPAddress.Parse(address)));
        var check = await guard.CheckAsync(source, new Uri("http://api.example.test/items"), CancellationToken.None);
        Assert.False(check.Allowed);
        Assert.Equal(reason, check.Reason);
    }

    [Fact]
    public async Task Refuses_an_unlisted_host()
    {
        var source = TestSource.Allowing("198.51.100.10/32", "other.example.test");
        var guard = new EgressGuard(new FakeResolver(IPAddress.Parse("198.51.100.20")));
        var check = await guard.CheckAsync(source, new Uri("http://api.example.test/items"), CancellationToken.None);
        Assert.False(check.Allowed);
        Assert.Equal("not_allowlisted", check.Reason);
    }

    [Theory]
    [InlineData("http://api.example.test/items", "api.example.test", true)]
    [InlineData("http://api.example.test:8080/items", "api.example.test:8080", true)]
    [InlineData("http://api.example.test:8080/items", "api.example.test:9090", false)]
    public async Task Hostname_allowlist_matches_host_and_optional_port(string uri, string entry, bool allowed)
    {
        var source = TestSource.Allowing(entry);
        var guard = new EgressGuard(new FakeResolver(IPAddress.Parse("198.51.100.10")));
        var check = await guard.CheckAsync(source, new Uri(uri), CancellationToken.None);
        Assert.Equal(allowed, check.Allowed);
        Assert.Equal(allowed ? null : "not_allowlisted", check.Reason);
    }

    [Fact]
    public async Task Egress_connects_to_checked_address()
    {
        await using var server = new LocalHttpServer(_ =>
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        var resolver = new FakeResolver(IPAddress.Loopback, IPAddress.Parse("203.0.113.9"));
        var guard = new EgressGuard(resolver);
        var source = TestSource.Allowing("127.0.0.1/32");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://api.example.test:{server.Port}/items");

        using var response = await guard.SendAsync(source, request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, resolver.Calls);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task Send_does_not_follow_a_redirect()
    {
        await using var target = new LocalHttpServer(_ =>
            "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\ndone");
        await using var origin = new LocalHttpServer(_ =>
            $"HTTP/1.1 302 Found\r\nLocation: http://other.example.test:{target.Port}/elsewhere\r\n" +
            "Content-Length: 0\r\nConnection: close\r\n\r\n");
        var resolver = new FakeResolver(IPAddress.Loopback);
        var guard = new EgressGuard(resolver);
        var source = TestSource.Allowing("127.0.0.1/32");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://api.example.test:{origin.Port}/items");

        using var response = await guard.SendAsync(source, request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal($"http://other.example.test:{target.Port}/elsewhere",
            response.Headers.Location?.ToString());
        Assert.Equal(1, resolver.Calls);
        Assert.Equal(1, origin.Connections);
        Assert.Equal(0, target.Connections);
    }

    [Fact]
    public void Guard_is_registered()
    {
        using var provider = new ServiceCollection().AddIntegrationsModule().BuildServiceProvider();

        Assert.IsType<DnsResolver>(provider.GetRequiredService<IDnsResolver>());
        var guard = provider.GetRequiredService<IEgressGuard>();
        Assert.IsType<EgressGuard>(guard);
        Assert.Same(guard, provider.GetRequiredService<IEgressGuard>());
        Assert.NotNull(provider.GetRequiredService<IIntegrations>());
    }

    private sealed class FakeResolver(IPAddress address, IPAddress? rebound = null) : IDnsResolver
    {
        private int calls;
        public int Calls => calls;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref calls);
            return Task.FromResult<IPAddress[]>([call == 1 ? address : rebound ?? address]);
        }
    }

    private static class TestSource
    {
        public static DataSource Allowing(params string[] allowedHosts) => new(
            Guid.NewGuid(), Guid.NewGuid(), "test", "Test", "rest", "read_only", false,
            "bao://secret/data/applications/00000000-0000-0000-0000-000000000000/test",
            allowedHosts, "{}");
    }

    private sealed class LocalHttpServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Task serve;
        private int connections;

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref connections);

        public LocalHttpServer(Func<string, string> respond)
        {
            listener.Start();
            serve = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync();
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    Interlocked.Increment(ref connections);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[4096];
                            var received = new StringBuilder();
                            while (!received.ToString().Contains("\r\n\r\n"))
                            {
                                var read = await stream.ReadAsync(buffer);
                                if (read == 0) break;
                                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            }
                            var bytes = Encoding.ASCII.GetBytes(respond(received.ToString()));
                            await stream.WriteAsync(bytes);
                            await stream.FlushAsync();
                        }
                    });
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            listener.Stop();
            await serve;
        }
    }
}
