using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// Step-up authentication (ADR-0027, issue #76): in Production, a sensitive action — a grant to
/// oneself, Publish, Rollback — needs a login no older than five minutes, read from the cookie
/// principal's <c>auth_time</c> (UNIX seconds). A session without a usable claim is stale.
/// </summary>
public static class StepUp
{
    public const string Policy = "StepUp";
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    public static bool IsFresh(ClaimsPrincipal user, DateTimeOffset now, TimeSpan maxAge) =>
        long.TryParse(user.FindFirst("auth_time")?.Value, NumberStyles.None, CultureInfo.InvariantCulture,
            out var seconds)
        && seconds > 0
        && now.ToUnixTimeSeconds() - seconds <= (long)maxAge.TotalSeconds;

    /// <summary>The 403 an endpoint answers outside Development when the login is not fresh;
    /// null when the action may proceed.</summary>
    public static IResult? Refuse(HttpContext context)
    {
        if (!context.RequestServices.GetRequiredService<IHostEnvironment>().IsProduction())
            return null;
        var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        return IsFresh(context.User, now, MaxAge)
            ? null
            : Results.Json(new { error = "step_up_required" }, statusCode: StatusCodes.Status403Forbidden);
    }
}
