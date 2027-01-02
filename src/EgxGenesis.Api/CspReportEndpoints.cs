using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EgxGenesis.Api;

public sealed record CspReport([property: JsonPropertyName("csp-report")] CspReportBody? Body);

public sealed record CspReportBody(
    [property: JsonPropertyName("document-uri")] string? DocumentUri,
    [property: JsonPropertyName("blocked-uri")] string? BlockedUri,
    [property: JsonPropertyName("violated-directive")] string? ViolatedDirective,
    [property: JsonPropertyName("effective-directive")] string? EffectiveDirective);

public static partial class CspReportEndpoints
{
    public const int MaxReportBytes = 8 * 1024;

    public static IEndpointRouteBuilder MapCspReportEndpoints(this IEndpointRouteBuilder app)
    {
        // Browsers post application/csp-report with no session and no antiforgery token.
        // shortcut: legacy csp-report object only; add Reporting API arrays if a shipped browser sends them.
        app.MapPost("/api/csp-report", async (HttpContext context, ILogger<CspReport> logger) =>
        {
            if (context.Request.ContentLength > MaxReportBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            var body = new MemoryStream();
            var chunk = new byte[1024];
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted);
                if (read == 0)
                    break;
                if (body.Length + read > MaxReportBytes)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                body.Write(chunk, 0, read);
            }

            body.Position = 0;
            CspReport? report = null;
            try
            {
                report = await JsonSerializer.DeserializeAsync<CspReport>(body, cancellationToken: context.RequestAborted);
            }
            catch (JsonException)
            {
            }

            var detail = report?.Body;
            logger.LogWarning("CSP violation {Directive} on {DocumentUri}; blocked {BlockedUri}",
                LogToken(detail?.ViolatedDirective ?? detail?.EffectiveDirective),
                LogToken(detail?.DocumentUri), LogToken(detail?.BlockedUri));
            return Results.NoContent();
        }).AllowAnonymous();
        return app;
    }

    // Query strings, fragments and the approval token path segment can carry tokens; never
    // log them or the raw body.
    private static string? LogToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        var cleaned = value.Replace("\r", "").Replace("\n", "");
        var cut = cleaned.IndexOfAny(['?', '#']);
        if (cut >= 0)
            cleaned = cleaned[..cut];
        cleaned = TokenPath().Replace(cleaned, "$1$2/$3[redacted]");
        return cleaned.Length <= 300 ? cleaned : cleaned[..300];
    }

    // Redacts /sign/{token}, /api/sign/{token}, /sign/enroll/{handoff} and
    // /api/sign/enroll/{handoff} wherever the path appears in the reported URI.
    [GeneratedRegex(@"(^|/)(api/sign|sign)/(?:(enroll/))?(?!session(?:/|$)|enroll(?:/|$))[^/?#]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenPath();
}
