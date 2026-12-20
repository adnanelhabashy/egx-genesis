using System.Globalization;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace EgxGenesis.Api;

/// <summary>
/// Form Lookup options (#234): a read-only Data Operation's list for the caller's language,
/// scoped to the Application the request arrived on (ADR-0020) and gated by the Lookup
/// Entity's read permission (ADR-0047). The browser gets items or an error code, never SQL.
/// Type-ahead searches (#160) pass a normalised query through the declared search input, and
/// resolve an exact saved key for its label.
/// </summary>
public static class LookupEndpoints
{
    public const string SearchPolicy = "lookup-search";
    public const int SearchWindowSeconds = 60;

    public static IEndpointRouteBuilder MapLookupsEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/lookups/{key}", async (string key, HttpContext context,
            IApplications applications, ILookups lookups) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.NotFound(new { error = "not_an_application_host" });
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "not_an_application_host" });

            if (!TryReadLanguage(context, out var lang))
                return Results.BadRequest(new { error = "invalid_language" });

            var release = await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted);
            if (release is null)
                return Results.NotFound(new { error = "lookup_not_found" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);

            // #159: only the Lookup's declared input names are accepted as query parameters;
            // unknown parameters are ignored and never forwarded to the Data Operation.
            var inputs = await ReadDeclaredInputsAsync(context, applications, application.Id,
                release.ReleaseNo, key, ignoreValue: false, context.RequestAborted);
            var result = await lookups.GetAsync(application.Id, release.ReleaseNo, actorId,
                RecordsEndpoints.Groups(context), key, context.Request.Query["q"].ToString(), lang, inputs,
                context.RequestAborted);
            return result.Outcome switch
            {
                LookupOutcome.Ok => Results.Ok(new
                {
                    items = result.Items.Select(item => new { value = item.Value, label = item.Label }),
                }),
                LookupOutcome.Denied => Results.Json(new { error = "forbidden" },
                    statusCode: StatusCodes.Status403Forbidden),
                LookupOutcome.NotFound => Results.NotFound(new { error = "lookup_not_found" }),
                LookupOutcome.QueryTooShort => Results.BadRequest(new
                {
                    error = "query_too_short",
                    minLength = result.MinLength,
                }),
                _ => Results.Json(new { error = "lookup_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable),
            };
        }).RequireAuthorization(sessionRequired).RequireRateLimiting(SearchPolicy);

        app.MapGet("/api/lookups/{key}/resolve", async (string key, HttpContext context,
            IApplications applications, ILookups lookups) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.NotFound(new { error = "not_an_application_host" });
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "not_an_application_host" });

            if (!TryReadLanguage(context, out var lang))
                return Results.BadRequest(new { error = "invalid_language" });

            var release = await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted);
            if (release is null)
                return Results.NotFound(new { error = "lookup_not_found" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);

            var inputs = await ReadDeclaredInputsAsync(context, applications, application.Id,
                release.ReleaseNo, key, ignoreValue: true, context.RequestAborted);
            var result = await lookups.ResolveAsync(application.Id, release.ReleaseNo, actorId,
                RecordsEndpoints.Groups(context), key, context.Request.Query["value"].ToString(), lang,
                inputs, context.RequestAborted);
            return result.Outcome switch
            {
                LookupResolveOutcome.Ok => Results.Ok(new
                {
                    value = result.Item!.Value,
                    label = result.Item.Label,
                }),
                LookupResolveOutcome.Denied => Results.Json(new { error = "forbidden" },
                    statusCode: StatusCodes.Status403Forbidden),
                LookupResolveOutcome.NotFound => Results.NotFound(new { error = "lookup_not_found" }),
                LookupResolveOutcome.ValueNotFound => Results.NotFound(new
                {
                    error = "lookup_value_not_found",
                }),
                _ => Results.Json(new { error = "lookup_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable),
            };
        }).RequireAuthorization(sessionRequired).RequireRateLimiting(SearchPolicy);

        return app;
    }

    private static bool TryReadLanguage(HttpContext context, out string lang)
    {
        if (!context.Request.Query.TryGetValue("lang", out var requested))
        {
            lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return true;
        }
        if (requested.Count == 1 && requested[0] is "ar" or "en")
        {
            lang = requested[0]!;
            return true;
        }
        lang = "";
        return false;
    }

    private static async Task<Dictionary<string, string?>> ReadDeclaredInputsAsync(HttpContext context,
        IApplications applications, Guid applicationId, int releaseNo, string key, bool ignoreValue,
        CancellationToken cancellationToken)
    {
        var inputs = new Dictionary<string, string?>(StringComparer.Ordinal);
        var parameters = context.Request.Query.Keys
            .Where(name => name is not ("q" or "lang") && (!ignoreValue || name != "value"))
            .ToArray();
        if (parameters.Length == 0)
            return inputs;
        var lookupDefinition = await applications.GetReleaseDefinitionAsync(applicationId,
            releaseNo, DefinitionKind.Lookup, key, cancellationToken);
        if (lookupDefinition is null)
            return inputs;
        try
        {
            foreach (var input in DependentLookup.Parse(lookupDefinition.Content))
                if (context.Request.Query.TryGetValue(input.Name, out var values))
                    inputs[input.Name] = values.Count > 0 ? values[0] : null;
        }
        catch (InvalidOperationException)
        {
            // LookupsModule reports the invalid definition as unavailable.
        }
        return inputs;
    }
}
