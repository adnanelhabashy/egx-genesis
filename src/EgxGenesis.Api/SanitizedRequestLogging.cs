using System.Text.RegularExpressions;

namespace EgxGenesis.Api;

/// <summary>
/// The one request-line log the API writes (T24/#138). ASP.NET's Hosting.Diagnostics lines
/// are suppressed because they print the raw path; /sign/{token} and /sign/enroll/{code}
/// credentials never reach a log. Non-credential paths stay readable for operators.
/// </summary>
public sealed partial class SanitizedRequestLogging
{
    private readonly RequestDelegate next;
    private readonly ILogger<SanitizedRequestLogging> logger;

    public SanitizedRequestLogging(RequestDelegate next, ILogger<SanitizedRequestLogging> logger)
    {
        this.next = next;
        this.logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = Redact(context.Request.Path.Value ?? "/");
        var method = context.Request.Method;
        logger.LogInformation("HTTP {Method} {Path} started", method, path);
        try
        {
            await next(context);
        }
        finally
        {
            logger.LogInformation("HTTP {Method} {Path} {Status}", method, path,
                context.Response.StatusCode);
        }
    }

    public static string Redact(string path) =>
        SignPath().Replace(path, "${prefix}/[redacted]");

    // Any sign/enroll, sign or api/sign credential segment, including a nested /prefix/... path.
    [GeneratedRegex(@"(?<prefix>(?:/api)?/sign(?:/enroll)?)/[^/?#]+", RegexOptions.CultureInvariant)]
    private static partial Regex SignPath();
}
