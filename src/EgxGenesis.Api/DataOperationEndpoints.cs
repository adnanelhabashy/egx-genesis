using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// The Data Operation Test action (#93, ADR-0024): a Creator defines a Data Operation, saves
/// its Draft with kind <see cref="DefinitionKind.DataOperation"/>, and runs it against a
/// non-production Data Source. The route is not under PlatformAdminPolicy: any authenticated
/// Admin, Creator or Reviewer of the Application may test, anyone else is refused with
/// <c>creator_required</c>; a production Data Source is refused.
/// </summary>
public static class DataOperationEndpoints
{
    public sealed record RunRequest(Dictionary<string, JsonElement>? Inputs);

    public static IEndpointRouteBuilder MapDataOperationEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapPost("/api/admin/applications/{applicationId:guid}/data-operations/{key}/run",
            async (Guid applicationId, string key, RunRequest? body, HttpContext context,
                IApplications applications, IAccess access, IDataSources dataSources, IAudit audit,
                IConnectorPlugins connectorPlugins, IServiceProvider services) =>
            {
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (!await ActorAuthorization.MayAsync(context, access, applicationId, actorId,
                        membership => membership.Creator || membership.Reviewer))
                    return Results.Json(new { code = "creator_required" },
                        statusCode: StatusCodes.Status403Forbidden);

                var draft = await applications.GetDraftAsync(applicationId,
                    new DefinitionKey(DefinitionKind.DataOperation, key), context.RequestAborted);
                var content = draft?.Content
                    ?? (await applications.GetActiveDefinitionAsync(applicationId,
                        DefinitionKind.DataOperation, key, context.RequestAborted))?.Content;
                if (content is null)
                    return Results.NotFound(new { code = "unknown_data_operation" });
                if (!DataOperationDefinition.TryParse(content, out var operation, out var parseError))
                    return Results.BadRequest(new
                    {
                        code = "invalid_definition",
                        field = "definition",
                        message = parseError ?? "Data Operation is invalid.",
                    });

                var source = await dataSources.FindAsync(applicationId, operation!.DataSource,
                    context.RequestAborted);
                if (source is null)
                    return Results.BadRequest(new
                    {
                        code = "unknown_data_source",
                        field = "dataSource",
                        message = $"Data Source \"{operation.DataSource}\" does not exist.",
                    });
                if (source.IsProduction)
                    return Results.Json(new { code = "production_source_refused" },
                        statusCode: StatusCodes.Status409Conflict);

                var errors = DataOperationValidator.Validate(operation, "test",
                    source.Mode == "read_write");
                if ((errors.Count > 0 ? errors[0] : await connectorPlugins.CheckOperationAsync(source, operation,
                        context.RequestAborted)) is { } error)
                {
                    return Results.BadRequest(new { code = error.Code, field = error.Field, message = error.Message });
                }

                var inputs = (body?.Inputs ?? []).ToDictionary(pair => pair.Key,
                    pair => JsonValue(pair.Value), StringComparer.Ordinal);
                var capped = operation with { MaxRows = Math.Min(operation.MaxRows, 20) };
                var connector = services.GetRequiredKeyedService<IDataSourceConnector>(capped.Kind);
                var result = await connector.ExecuteAsync(applicationId, capped, inputs,
                    context.RequestAborted);

                var rows = result.Outcome == OperationOutcome.Ok
                    ? result.Rows.Take(capped.MaxRows).ToArray()
                    : [];
                var truncated = result.Outcome == OperationOutcome.Ok && result.Rows.Count > capped.MaxRows;

                var details = new Dictionary<string, string?>
                {
                    ["application"] = applicationId.ToString(),
                    ["key"] = key,
                    ["actor"] = actorId.ToString(),
                    ["mode"] = source.Mode,
                    ["sourceMode"] = "test",
                    ["inputs"] = string.Join(",", inputs.Keys.OrderBy(name => name, StringComparer.Ordinal)),
                    ["outcome"] = result.Outcome.ToString(),
                };
                await using (var scope = await applications.BeginAsync(applicationId, context.RequestAborted))
                {
                    await audit.RecordAsync(scope.Connection, scope.Transaction,
                        new AuditEvent("data_operation.tested", actorId.ToString(), details),
                        context.RequestAborted);
                    await scope.Transaction.CommitAsync(context.RequestAborted);
                }

                var payload = new Dictionary<string, object?>
                {
                    ["outcome"] = result.Outcome.ToString(),
                    ["rows"] = rows,
                    ["rowCount"] = rows.Length,
                    ["truncated"] = truncated,
                };
                if (result.ErrorCode is not null) payload["errorCode"] = result.ErrorCode;
                if (result.Message is not null) payload["message"] = result.Message;
                return Results.Ok(payload);
            }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static object? JsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDecimal(),
        _ => value.GetRawText(),
    };
}
