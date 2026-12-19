using System.Globalization;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Form Lookup options (#234): a read-only Data Operation's list for the caller's language,
/// scoped to the Application the request arrived on (ADR-0020) and gated by the Lookup
/// Entity's read permission (ADR-0047). The browser gets items or an error code, never SQL.
/// </summary>
public static class LookupEndpoints
{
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

            string lang;
            if (!context.Request.Query.TryGetValue("lang", out var requested))
                lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            else if (requested.Count == 1 && requested[0] is "ar" or "en")
                lang = requested[0]!;
            else
                return Results.BadRequest(new { error = "invalid_language" });

            var release = await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted);
            if (release is null)
                return Results.NotFound(new { error = "lookup_not_found" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);

            // #159: only the Lookup's declared input names are accepted as query parameters;
            // unknown parameters are ignored and never forwarded to the Data Operation.
            var inputs = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (context.Request.Query.Keys.Any(name => name is not ("q" or "lang")))
            {
                var lookupDefinition = await applications.GetReleaseDefinitionAsync(application.Id,
                    release.ReleaseNo, DefinitionKind.Lookup, key, context.RequestAborted);
                if (lookupDefinition is not null)
                {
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
                }
            }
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
                _ => Results.Json(new { error = "lookup_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable),
            };
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
