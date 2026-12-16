using System.Globalization;
using System.Text;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Integrations.Activities;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.Modules.Endpoints;

/// <summary>Executes a cross-Application call in-process for the Call Endpoint Activity
/// (ADR-0012, ADR-0032, #89): resolve the Service Identity and the matched Endpoint, check
/// the grant, run the runtime target in one transaction with its audit row, and return the
/// status code and response body.</summary>
internal sealed class EndpointCaller(IServiceIdentities services, IApplications applications,
    ActiveRouteCache routes, IEndpointTargets targets, IAudit audit, IServiceProvider serviceProvider,
    Func<string> appConnectionString) : IEndpointCaller
{
    public async Task<EndpointCallResult> CallAsync(string serviceKey, string applicationSlug,
        string path, string? body, CancellationToken cancellationToken = default)
    {
        var identity = await services.FindByKeyAsync(serviceKey, cancellationToken);
        if (identity is null || identity.Internal)
            return Error(StatusCodes.Status403Forbidden, "endpoint_not_granted",
                "The Service Identity is unknown or internal.");

        var application = await applications.FindBySlugAsync(applicationSlug, cancellationToken);
        if (application is null)
            return Error(StatusCodes.Status404NotFound, "route_not_found", "No Application has that slug.");
        var active = await applications.GetActiveReleaseAsync(application.Id, cancellationToken);
        if (active is null)
            return Error(StatusCodes.Status404NotFound, "release_not_active", "The Application has no active Release.");
        var table = await routes.GetOrRefreshAsync(application.Id, active, cancellationToken);

        JsonElement parsed = default;
        var hasBody = !string.IsNullOrWhiteSpace(body);
        if (hasBody)
        {
            try
            {
                using var document = JsonDocument.Parse(body!);
                parsed = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Error(StatusCodes.Status400BadRequest, "body_invalid", "The request body is not valid JSON.");
            }
        }
        var rawPath = path.Split('?', 2)[0];
        if (!rawPath.StartsWith('/')) rawPath = "/" + rawPath;
        var method = hasBody ? HttpMethod.Post : HttpMethod.Get;
        if (table.Match(method, new PathString(rawPath)) is not { } match)
            return Error(StatusCodes.Status404NotFound, "route_not_found",
                $"No Endpoint matches {method.Method} {rawPath}.");

        if (match.Entry.Mode is EndpointMode.Start or EndpointMode.Step)
            return new EndpointCallResult(StatusCodes.Status403Forbidden,
                """{"error":"service_cannot_act_on_tasks"}""");

        if (!await services.IsGrantedAsync(identity.Id, application.Id, match.Entry.EndpointKey, cancellationToken))
            return Error(StatusCodes.Status403Forbidden, "endpoint_not_granted",
                "The Service Identity holds no grant on this Endpoint.");
        var crossPartner = await services.IsCrossPartnerAsync(identity.Id, application.Id,
            match.Entry.EndpointKey, cancellationToken);
        var partnerScope = crossPartner
            ? PartnerScope.Internal
            : identity.PartnerId is { } partnerId
                ? PartnerScope.ForPartner(partnerId)
                : new PartnerScope("deny", null);
        var caller = new RuntimeCaller(application.Id, RuntimeCallerKind.Service, identity.Id, [],
            identity.PartnerId, crossPartner, partnerScope);
        var values = match.Values.ToDictionary(pair => pair.Key,
            pair => Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? "",
            StringComparer.Ordinal);

        var context = new DefaultHttpContext { RequestServices = serviceProvider };
        context.Response.Body = new MemoryStream();
        await using var tx = await ApplicationScope.BeginAsync(appConnectionString(), "egx_endpoints",
            application.Id, identity.Id, partnerScope, cancellationToken, groups: []);
        IResult result;
        try
        {
            result = await targets.ExecuteAsync(match.Entry, values, parsed, caller, tx, cancellationToken);
        }
        catch (EndpointExecutionException exception)
        {
            result = EndpointProblems.Write(context, exception.Error.Status, exception.Error.Code,
                exception.Error.Title, exception.Error.Detail, exception.Error.Errors);
        }
        await result.ExecuteAsync(context);

        tx.SetRole("egx_endpoints");
        if (crossPartner)
            await audit.RecordAsync(tx.Connection, tx.Transaction, new AuditEvent(
                "partner.cross_access", identity.Id.ToString(),
                new Dictionary<string, string?>
                {
                    ["application"] = application.Id.ToString(),
                    ["endpointKey"] = match.Entry.EndpointKey,
                    ["partner"] = identity.PartnerId?.ToString() ?? "",
                }), cancellationToken);
        await audit.RecordAsync(tx.Connection, tx.Transaction, new AuditEvent(
            "service.endpoint_called", identity.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["applicationId"] = application.Id.ToString(),
                ["endpointKey"] = match.Entry.EndpointKey,
                ["statusCode"] = context.Response.StatusCode.ToString(CultureInfo.InvariantCulture),
                ["crossPartner"] = crossPartner.ToString().ToLowerInvariant(),
            }), cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);

        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return new EndpointCallResult(context.Response.StatusCode, await reader.ReadToEndAsync(cancellationToken));
    }

    private static EndpointCallResult Error(int status, string code, string detail) =>
        new(status, JsonSerializer.Serialize(new { error = code, detail }));
}
