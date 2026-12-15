using System.Net;
using System.Net.Sockets;

namespace EgxGenesis.Modules.Integrations;

public interface IEgressGuard
{
    Task<EgressCheck> CheckAsync(DataSource dataSource, Uri uri, CancellationToken cancellationToken);
    Task<HttpResponseMessage> SendAsync(DataSource dataSource, HttpRequestMessage request, CancellationToken cancellationToken);
    // Opens a TCP stream to the checked address for stream-capable drivers (SMTP via MailKit).
    // The SQL drivers cannot accept an externally opened stream: their connectors call CheckAsync
    // and connect to the returned address themselves.
    ValueTask<Stream> ConnectAsync(DataSource dataSource, string host, int port, CancellationToken cancellationToken);
}

public sealed record EgressCheck(bool Allowed, IPAddress? Address, string? Reason)
{
    public static EgressCheck Permit(IPAddress address) => new(true, address, null);
    public static EgressCheck Refused(string reason) => new(false, null, reason);
}

public sealed class EgressRefusedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Resolves once, checks every address against the Data Source allowlist and the
/// forbidden address classes, and connects only to the checked address (#247).</summary>
public sealed class EgressGuard(IDnsResolver resolver) : IEgressGuard
{
    public async Task<EgressCheck> CheckAsync(DataSource dataSource, Uri uri, CancellationToken cancellationToken) =>
        await CheckAsync(dataSource, NormalizeHost(uri.Host), uri.Port, cancellationToken);

    public async Task<HttpResponseMessage> SendAsync(DataSource dataSource, HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri is null)
            throw new ArgumentException("An outbound request needs a URI.", nameof(request));
        var check = await CheckAsync(dataSource, request.RequestUri, cancellationToken);
        if (!check.Allowed) throw new EgressRefusedException(check.Reason!);

        var address = check.Address!;
        var port = request.RequestUri.Port;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (_, token) => await OpenAsync(address, port, token),
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return await client.SendAsync(request, cancellationToken);
    }

    public async ValueTask<Stream> ConnectAsync(DataSource dataSource, string host, int port,
        CancellationToken cancellationToken)
    {
        var check = await CheckAsync(dataSource, host, port, cancellationToken);
        if (!check.Allowed) throw new EgressRefusedException(check.Reason!);
        return await OpenAsync(check.Address!, port, cancellationToken);
    }

    private async Task<EgressCheck> CheckAsync(DataSource dataSource, string host, int port,
        CancellationToken cancellationToken)
    {
        host = NormalizeHost(host);
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(host, cancellationToken);
        var resolved = addresses
            .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .ToArray();
        var entries = dataSource.AllowedHosts
            .Select(ParseEntry)
            .Where(entry => entry is not null)
            .Select(entry => entry!)
            .ToArray();

        foreach (var address in resolved)
        {
            var reason = Classify(address);
            if (reason is not null && !entries.Any(entry => Covers(entry, address)))
                return EgressCheck.Refused(reason);
        }

        if (resolved.Length == 0)
            return EgressCheck.Refused("not_allowlisted");

        var hostAllowed = entries.Any(entry =>
            entry.Hostname is not null
            && string.Equals(entry.Hostname, host, StringComparison.OrdinalIgnoreCase)
            && (entry.Port is null || entry.Port == port));
        if (hostAllowed)
            return EgressCheck.Permit(resolved[0]);

        if (resolved.All(address => entries.Any(entry => Covers(entry, address))))
            return EgressCheck.Permit(resolved[0]);

        return EgressCheck.Refused("not_allowlisted");
    }

    private static string NormalizeHost(string host) => host.Trim('[', ']');

    private static AllowEntry? ParseEntry(string raw)
    {
        var entry = raw.Trim();
        if (entry.Length == 0) return null;

        if (TryParseNetwork(entry, out var network, out var prefix))
            return new AllowEntry(null, null, network, prefix);

        var colon = entry.LastIndexOf(':');
        if (colon > 0 && entry.IndexOf(':') == colon
            && int.TryParse(entry[(colon + 1)..], out var port)
            && port is >= 0 and <= 65535)
            return new AllowEntry(entry[..colon], port, null, 0);

        return new AllowEntry(entry, null, null, 0);
    }

    private static bool TryParseNetwork(string entry, out IPAddress network, out int prefix)
    {
        network = IPAddress.None;
        prefix = 0;
        var slash = entry.IndexOf('/');
        if (slash < 0)
        {
            if (!IPAddress.TryParse(entry, out var bare)) return false;
            network = bare;
            prefix = bare.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            return true;
        }

        if (!IPAddress.TryParse(entry[..slash], out var address)) return false;
        if (!int.TryParse(entry[(slash + 1)..], out var bits)) return false;
        var maximum = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (bits < 0 || bits > maximum) return false;
        if (address.IsIPv4MappedToIPv6)
        {
            if (bits < 96) return false;
            address = address.MapToIPv4();
            bits -= 96;
        }
        network = address;
        prefix = bits;
        return true;
    }

    private static bool Covers(AllowEntry entry, IPAddress address)
    {
        if (entry.Network is null) return false;
        var network = entry.Network;
        if (network.AddressFamily != address.AddressFamily) return false;
        var networkBytes = network.GetAddressBytes();
        var addressBytes = address.GetAddressBytes();
        var fullBytes = entry.Prefix / 8;
        for (var index = 0; index < fullBytes; index++)
            if (networkBytes[index] != addressBytes[index]) return false;
        var remaining = entry.Prefix % 8;
        if (remaining == 0) return true;
        var mask = (byte)(0xFF << (8 - remaining));
        return (networkBytes[fullBytes] & mask) == (addressBytes[fullBytes] & mask);
    }

    private static string? Classify(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 127) return "loopback";
            if (bytes[0] == 0) return "unspecified";
            if (bytes[0] == 169 && bytes[1] == 254) return "link_local";
            if (bytes[0] is >= 224 and <= 239) return "multicast";
            if (bytes[0] == 10
                || (bytes[0] == 100 && (bytes[1] & 0xC0) == 0x40)
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168))
                return "private_range";
            return null;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback)) return "loopback";
            if (address.Equals(IPAddress.IPv6Any)) return "unspecified";
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return "link_local";
            if (bytes[0] == 0xFF) return "multicast";
            if ((bytes[0] & 0xFE) == 0xFC) return "private_range";
        }
        return null;
    }

    private static async ValueTask<Stream> OpenAsync(IPAddress address, int port,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed record AllowEntry(string? Hostname, int? Port, IPAddress? Network, int Prefix);
}
