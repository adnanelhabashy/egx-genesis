using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Modules.Applications;

/// <summary>
/// Recognises the internet gateway (ADR-0027, issue #76). The gateway marks its requests with
/// <c>X-Egx-Edge: gateway</c>, and only a TCP peer inside <c>Edge:GatewaySources</c> may make
/// that claim: another caller's header is ignored, exactly as an untrusted proxy cannot forge
/// <c>X-Forwarded-*</c> (ADR-0044). With no source configured the gateway is never recognised.
/// The decision uses the address the connection arrived from, captured before
/// <c>UseForwardedHeaders</c> rewrote <see cref="ConnectionInfo.RemoteIpAddress"/> to the internet
/// client: judging the rewritten address would fail open for the gateway itself.
/// </summary>
public sealed class EdgeGatewayPolicy
{
    public const string HeaderName = "X-Egx-Edge";
    public const string HeaderValue = "gateway";

    /// <summary>Where <see cref="CapturePeer"/> keeps the real peer for <see cref="IsGateway"/>.</summary>
    public const string PeerItemKey = "EgxGenesis.EdgeGateway.Peer";

    private readonly IPNetwork[] sources;

    public EdgeGatewayPolicy(IConfiguration configuration) =>
        // A malformed source fails the host on start, not one request (see Edge:KnownProxies).
        sources = (configuration["Edge:GatewaySources"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(source => IPNetwork.Parse(source.Contains('/') ? source : $"{source}/32"))
            .ToArray();

    /// <summary>Remembers the TCP peer; run it before <c>UseForwardedHeaders</c>.</summary>
    public static void CapturePeer(HttpContext context) =>
        context.Items[PeerItemKey] = context.Connection.RemoteIpAddress;

    public bool IsGateway(HttpContext context) =>
        sources.Length > 0
        && string.Equals(context.Request.Headers[HeaderName], HeaderValue, StringComparison.OrdinalIgnoreCase)
        && Peer(context) is { } peer
        && sources.Any(source => source.Contains(peer));

    private static IPAddress? Peer(HttpContext context)
    {
        var peer = context.Items.TryGetValue(PeerItemKey, out var captured) && captured is IPAddress address
            ? address
            : context.Connection.RemoteIpAddress;
        return peer is { IsIPv4MappedToIPv6: true } ? peer.MapToIPv4() : peer;
    }
}
