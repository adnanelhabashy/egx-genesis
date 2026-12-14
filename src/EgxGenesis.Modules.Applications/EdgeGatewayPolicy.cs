using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Modules.Applications;

/// <summary>
/// Recognises the internet gateway (ADR-0027, issue #76). The gateway marks its requests with
/// <c>X-Egx-Edge: gateway</c>, and only a TCP peer inside <c>Edge:GatewaySources</c> may make
/// that claim: another caller's header is ignored, exactly as an untrusted proxy cannot forge
/// <c>X-Forwarded-*</c> (ADR-0044). With no source configured the gateway is never recognised.
/// </summary>
public sealed class EdgeGatewayPolicy
{
    public const string HeaderName = "X-Egx-Edge";
    public const string HeaderValue = "gateway";

    private readonly IPNetwork[] sources;

    public EdgeGatewayPolicy(IConfiguration configuration) =>
        // A malformed source fails the host on start, not one request (see Edge:KnownProxies).
        sources = (configuration["Edge:GatewaySources"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(source => IPNetwork.Parse(source.Contains('/') ? source : $"{source}/32"))
            .ToArray();

    public bool IsGateway(HttpContext context) =>
        sources.Length > 0
        && string.Equals(context.Request.Headers[HeaderName], HeaderValue, StringComparison.OrdinalIgnoreCase)
        && context.Connection.RemoteIpAddress is { } peer
        && sources.Any(source => source.Contains(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer));
}
