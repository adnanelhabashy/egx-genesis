using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Export;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Record Store Entities through Records (ADR-0009, ADR-0047, issue #63). Runtime, on the
/// Application's own subdomain (ADR-0020): Business Records are created and queried through
/// <see cref="IRecords"/> — the only path to Business Records — which validates against the
/// active Release's pinned Data Model Version and applies field permissions. Constraint
/// violations come back as RFC 9457 validation problems; unwritable fields are rejected;
/// unreadable fields never leave the server. Publishing a Data Model is a Release Publish.
/// </summary>
public static class RecordsEndpoints
{
    private const int ExportLimit = 10_000;

    public sealed record WithdrawRequest(string? Reason);

    public static IEndpointRouteBuilder MapRecordsEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapPost("/api/records/{entity}",
            async (string entity, JsonElement body, HttpContext context,
                IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                // ADR-0006/#211: the active Release pins the Data Model Version the write is
                // validated against; there is no published entity without a Release.
                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                // ADR-0007: the server re-evaluates the active Release's Rules, so hidden
                // fields and calculations never rely on the browser. #235: Lookup values are
                // checked against that same Release's pinned Lookup and Data Operation.
                var form = await PinnedFormContentAsync(applications, application.Id, entity, context.RequestAborted);
                var release = await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted);
                var result = await records.CreateAsync(application.Id, actorId, Groups(context), entity,
                    model.Version, body.GetRawText(), form, cancellationToken: context.RequestAborted,
                    releaseNo: release?.ReleaseNo);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Created($"/api/records/{entity}/{result.Id}",
                        new { id = result.Id, dataModelVersion = result.DataModelVersion }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.Denied when result.UnwritableFields is { Count: > 0 } fields => Results.Json(
                        new { error = "unwritable_fields", fields }, statusCode: StatusCodes.Status403Forbidden),
                    RecordOutcome.Denied => Results.Forbid(),
                    RecordOutcome.PartnerOwnerNotSettable => Results.BadRequest(new { error = "partner_owner_not_settable" }),
                    _ => Results.ValidationProblem(result.Errors!
                        .GroupBy(error => error.Field)
                        .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray())),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapGet("/api/records/{entity}",
            async (string entity, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                // ADR-0006/#211: reads use the same Release-pinned Version as writes.
                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                var (query, queryError) = ParseRecordQuery(context.Request.Query);
                if (queryError is not null)
                    return queryError;
                var result = await records.QueryAsync(application.Id, actorId, Groups(context), entity,
                    model.Version, query!, context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => QueryOk(context, result),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.Invalid => QueryError(result.Error ?? "invalid_filter", result.ErrorField),
                    _ => Results.Forbid(),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapGet("/api/records/{entity}/aggregate",
            async (string entity, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                var values = context.Request.Query;
                var function = values["function"].ToString();
                if (!RecordQueryBuilder.AggregateFunctions.Contains(function, StringComparer.Ordinal))
                    return QueryError("invalid_aggregate", null);
                if (TryParseFilters(values, out var filters) is { } filterError)
                    return filterError;
                var groupBy = values["groupBy"].ToString();
                var valueField = values["valueField"].ToString();
                var result = await records.AggregateAsync(application.Id, actorId, Groups(context), entity,
                    new RecordAggregate(function,
                        string.IsNullOrWhiteSpace(groupBy) ? null : groupBy,
                        string.IsNullOrWhiteSpace(valueField) ? null : valueField,
                        filters.Count == 0 ? null : filters,
                        values["q"].ToString()),
                    context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Ok(new
                    {
                        groups = result.Rows!.Select(row => new { group = row.Group, value = row.Value }),
                    }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.Invalid => QueryError(result.Error ?? "invalid_aggregate", result.ErrorField),
                    _ => Results.Forbid(),
                };
            })
            .RequireAuthorization(sessionRequired);

        // #102: CSV/XLSX export through Records with the query's filters and sort, the
        // same field permissions and Partner scope, and a hard row cap.
        app.MapGet("/api/records/{entity}/export",
            async (string entity, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var format = context.Request.Query["format"].ToString();
                if (format is not ("csv" or "xlsx"))
                    return QueryError("invalid_format", null);

                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });

                if (TryParseFilters(context.Request.Query, out var filters) is { } filterError)
                    return filterError;
                if (TryParseSorts(context.Request.Query, out var sorts) is { } sortError)
                    return sortError;
                var search = context.Request.Query.TryGetValue("q", out var searchValues)
                    && searchValues.Count > 0
                    ? searchValues[0]
                    : null;
                var query = new RecordQuery(
                    filters.Count == 0 ? null : filters,
                    sorts.Count == 0 ? null : sorts,
                    RecordQueryBuilder.DefaultTake,
                    0,
                    string.IsNullOrWhiteSpace(search) ? null : search);
                var result = await records.ExportAsync(application.Id, actorId, Groups(context), entity, query,
                    ExportLimit, context.RequestAborted);
                switch (result.Outcome)
                {
                    case RecordOutcome.Ok:
                    {
                        var fields = result.Fields ?? [];
                        var headers = new List<string>(fields.Count + 1) { "id" };
                        headers.AddRange(fields);
                        var rows = new List<string?[]>();
                        foreach (var record in result.Records!)
                        {
                            var row = new string?[fields.Count + 1];
                            row[0] = record.Id.ToString();
                            for (var index = 0; index < fields.Count; index++)
                                row[index + 1] = record.Data.TryGetPropertyValue(fields[index], out var value)
                                    ? ExportText(value)
                                    : null;
                            rows.Add(row);
                        }
                        byte[] bytes;
                        string contentType;
                        if (format == "csv")
                        {
                            bytes = CsvExport.ToCsv(headers, rows);
                            contentType = "text/csv; charset=utf-8";
                        }
                        else
                        {
                            bytes = ExcelExport.ToXlsxText(ExportTable(headers, rows), entity);
                            contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                        }
                        context.Response.Headers.ContentDisposition =
                            $"attachment; filename=\"{entity}.{format}\"";
                        return Results.File(bytes, contentType);
                    }
                    case RecordOutcome.UnknownEntity:
                        return Results.NotFound(new { error = "unknown_entity" });
                    case RecordOutcome.TooMany:
                        return Results.Json(new { error = "export_too_large", limit = ExportLimit },
                            statusCode: StatusCodes.Status400BadRequest);
                    case RecordOutcome.Invalid:
                        return QueryError(result.Error ?? "invalid_filter", result.UnreadableField);
                    default:
                        return Results.Forbid();
                }
            })
            .RequireAuthorization(sessionRequired);

        app.MapGet("/api/records/{entity}/{id:guid}",
            async (string entity, Guid id, HttpContext context, IApplications applications, IRecords records) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var result = await records.GetAsync(application.Id, actorId, Groups(context), entity, id,
                    context.RequestAborted);
                return result.Outcome switch
                {
                    RecordOutcome.Ok when result.Record is { } record => Results.Ok(
                        new { id = record.Id, entity, data = record.Data, revision = record.Revision, dataModelVersion = record.DataModelVersion }),
                    RecordOutcome.NotFound => Results.NotFound(new { error = "record_not_found" }),
                    _ => Results.Forbid(),
                };
            })
            .RequireAuthorization(sessionRequired);

        app.MapPut("/api/records/{entity}/{id:guid}",
            async (string entity, Guid id, JsonElement body, HttpContext context,
                IApplications applications, IRecords records, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                // Foreign partners or missing records must see 404 rather than leaking 409 (#85).
                var visible = await records.GetAsync(application.Id, actorId, Groups(context), entity, id,
                    context.RequestAborted);
                if (visible.Outcome == RecordOutcome.NotFound)
                    return Results.NotFound(new { error = "record_not_found" });
                if (visible.Outcome == RecordOutcome.UnknownEntity)
                    return Results.NotFound(new { error = "unknown_entity" });

                // #176: a record a Workflow owns changes only through a Human Task step, a
                // Step Endpoint or an Endpoint — while the instance runs and after it ends.
                if (await workflows.HasOpenTaskForRecordAsync(application.Id, id, actorId,
                        context.RequestAborted))
                    return Results.Conflict(new { error = "record_in_workflow" });
                if (!body.TryGetProperty("revision", out var revisionElement)
                    || revisionElement.ValueKind != JsonValueKind.Number
                    || !revisionElement.TryGetInt32(out var revision))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["revision"] = ["Required integer."] });
                if (!body.TryGetProperty("data", out var data))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["data"] = ["Required object."] });

                // ADR-0006/#211: updates validate against the Release-pinned Version and Form.
                var model = await applications.GetActiveDefinitionAsync(
                    application.Id, DefinitionKind.DataModel, entity, context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "unknown_entity" });
                var form = await PinnedFormContentAsync(applications, application.Id, entity, context.RequestAborted);
                var release = await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted);
                var result = await records.UpdateAsync(application.Id, actorId, Groups(context), entity, id,
                    revision, data.GetRawText(), model.Version, form,
                    cancellationToken: context.RequestAborted, releaseNo: release?.ReleaseNo);
                return result.Outcome switch
                {
                    RecordOutcome.Ok => Results.Ok(new { revision = result.Record!.Revision }),
                    RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                    RecordOutcome.NotFound => Results.NotFound(new { error = "record_not_found" }),
                    RecordOutcome.StaleRevision => Results.Json(
                        new { title = "stale_revision", status = 409, error = "stale_revision", currentRevision = result.CurrentRevision },
                        contentType: "application/problem+json", statusCode: StatusCodes.Status409Conflict),
                    RecordOutcome.Denied when result.UnwritableFields is { Count: > 0 } fields => Results.Json(
                        new { title = "unwritable_fields", status = 403, error = "unwritable_fields", fields },
                        contentType: "application/problem+json", statusCode: StatusCodes.Status403Forbidden),
                    RecordOutcome.Denied => Results.Forbid(),
                    RecordOutcome.PartnerOwnerNotSettable => Results.BadRequest(new { error = "partner_owner_not_settable" }),
                    _ => Results.ValidationProblem(result.Errors!
                        .GroupBy(error => error.Field)
                        .ToDictionary(group => group.Key, group => group.Select(e => e.Message).ToArray())),
                };
            })
            .RequireAuthorization(sessionRequired);

        // #80: one frozen Form Submission and its Receipt. The submitter or a caller who
        // may read the Business Record gets it; another Partner, an unreadable record or a
        // missing number is the same 404.
        app.MapGet("/api/records/{entity}/{id:guid}/submissions/{submissionNo:int}",
            async (string entity, Guid id, int submissionNo, HttpContext context,
                IApplications applications, ISubmissions submissions, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                var receipt = await submissions.GetAsync(application.Id, actorId, Groups(context), entity, id,
                    submissionNo, context.RequestAborted);
                if (receipt is null)
                    return Results.NotFound(new { error = "submission_not_found" });
                if (receipt.HumanTaskId is { } stepId)
                    receipt = receipt.WithoutFields(await workflows.StepHiddenFieldsAsync(application.Id,
                        stepId, context.RequestAborted));
                return Results.Ok(receipt);
            })
            .RequireAuthorization(sessionRequired);

        // #74, ADR-0054: the requester withdraws their own run; audited. Once a Submission
        // Point has frozen a Submission, withdrawing is refused (#80).
        app.MapPost("/api/runtime/records/{entity}/{id:guid}/withdraw",
            async (string entity, Guid id, WithdrawRequest? body, HttpContext context,
                IApplications applications, ISubmissions submissions, IWorkflows workflows) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (await submissions.HasSubmissionsAsync(application.Id, actorId, Groups(context), id,
                        context.RequestAborted))
                    return Results.Json(new { error = "withdraw_after_submission" },
                        statusCode: StatusCodes.Status409Conflict);
                var outcome = await workflows.WithdrawAsync(application.Id, actorId, entity, id,
                    body?.Reason?.Trim() ?? "", context.RequestAborted);
                return outcome switch
                {
                    // Unknown record and another caller's run are indistinguishable.
                    InstanceActionOutcome.Withdrawn => Results.Json(new { state = "withdrawn" },
                        statusCode: StatusCodes.Status202Accepted),
                    _ => Results.NotFound(new { error = "record_not_found" }),
                };
            })
            .RequireAuthorization(sessionRequired);

        // #85: Partner-scoped Disclosure summary feed — never returns cross-partner totals or
        // examinerNotes, and ignores any partner query parameter in favour of RLS PartnerScope.
        app.MapGet("/api/records/disclosure/mine",
            async (HttpContext context, IApplications applications, IPartnerScope partnerScope,
                IRecords records, ISubmissions submissions) =>
            {
                if (await RuntimeApplicationAsync(context, applications) is not { } application)
                    return Results.NotFound(new { error = "not_an_application_host" });
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();

                var groups = Groups(context);
                var scope = await partnerScope.ResolveAsync(application.Id, actorId, groups,
                    context.RequestAborted);
                if (scope.Mode != "partner" || scope.PartnerId is null)
                    return Results.Json(new { error = "partner_only" },
                        statusCode: StatusCodes.Status403Forbidden);

                if (!TryParseBounds(context.Request.Query, "take", 10, 1, 25, out var take)
                    || !TryParseBounds(context.Request.Query, "skip", 0, 0, 25, out var skip))
                    return Results.Json(new { error = "range_out_of_bounds", max = 25 },
                        statusCode: StatusCodes.Status400BadRequest);

                var model = await applications.GetActiveDefinitionAsync(application.Id,
                    DefinitionKind.DataModel, "Disclosure", context.RequestAborted);
                if (model is null)
                    return Results.NotFound(new { error = "entity_not_found" });

                var result = await records.QueryAsync(
                    application.Id,
                    actorId,
                    groups,
                    "Disclosure",
                    model.Version,
                    new RecordQuery(
                        Sort: [new RecordSort("submittedAt", Descending: true)],
                        Take: take + skip),
                    context.RequestAborted);

                if (result.Outcome != RecordOutcome.Ok)
                    return result.Outcome switch
                    {
                        RecordOutcome.UnknownEntity => Results.NotFound(new { error = "unknown_entity" }),
                        RecordOutcome.Invalid => QueryError(result.Error ?? "query_failed", result.ErrorField),
                        _ => Results.Forbid(),
                    };

                var items = new List<object>();
                foreach (var record in result.Records!.Skip(skip))
                {
                    var receipts = await submissions.ListAsync(application.Id, actorId, groups,
                        "Disclosure", record.Id, take: 1, context.RequestAborted);
                    var latest = receipts.FirstOrDefault();
                    var submittedAt = ReadDisclosureTimestamp(record.Data, "submittedAt")
                        ?? latest?.SubmittedAt.UtcDateTime;

                    items.Add(new
                    {
                        id = record.Id,
                        reference = ReadDisclosureText(record.Data, "reference")
                            ?? latest?.ReceiptRef ?? record.Id.ToString(),
                        title = ReadDisclosureText(record.Data, "title") ?? "",
                        submittedAt,
                        status = ReadDisclosureText(record.Data, "status") ?? "Draft",
                        receipt = latest is null ? null : new
                        {
                            submissionNo = latest.SubmissionNo,
                            submittedAt = latest.SubmittedAt.UtcDateTime,
                            contentHash = $"sha256:{latest.ContentSha256}",
                        },
                        returnNote = ReadDisclosureText(record.Data, "returnNote"),
                    });
                }

                return Results.Ok(new { items });
            })
            .RequireAuthorization(sessionRequired);

        return app;
    }

    // Runtime records APIs live on the Application's own subdomain (ADR-0020); the host
    // middleware already rejected unregistered slugs, so the platform domain itself is the
    // only host without an Application here.
    internal static async Task<ApplicationInfo?> RuntimeApplicationAsync(
        HttpContext context, IApplications applications)
    {
        var slug = ApplicationHost.SlugOf(context);
        return slug is null ? null : await applications.FindBySlugAsync(slug, context.RequestAborted);
    }

    // ADR-0007/#211: only the active Release's pinned Form bound to this Entity applies;
    // another Entity's Form must never filter this payload.
    private static async Task<string?> PinnedFormContentAsync(
        IApplications applications, Guid applicationId, string entity, CancellationToken cancellationToken) =>
        (await applications.GetActiveDefinitionsAsync(applicationId, DefinitionKind.Form, cancellationToken))
        .FirstOrDefault(definition => string.Equals(
            FormioSchema.Binding(definition.Content).Entity, entity, StringComparison.Ordinal))
        ?.Content;

    internal static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();

    // #101: take (1-100, default 50), skip (0+, default 0), repeatable sort=field[:desc],
    // repeatable filter=field:op:value, and q. Unknown ops and fields are checked by Records
    // against the Release-pinned Data Model, so this only parses the query string.
    private static (RecordQuery? Query, IResult? Error) ParseRecordQuery(IQueryCollection values)
    {
        var take = RecordQueryBuilder.DefaultTake;
        if (values.TryGetValue("take", out var takeValues) && takeValues.Count > 0
            && !string.IsNullOrWhiteSpace(takeValues[0]))
        {
            if (!int.TryParse(takeValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out take))
                return (null, QueryError("take_out_of_range", null));
        }
        var skip = 0;
        if (values.TryGetValue("skip", out var skipValues) && skipValues.Count > 0
            && !string.IsNullOrWhiteSpace(skipValues[0]))
        {
            if (!int.TryParse(skipValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out skip) || skip < 0)
                return (null, QueryError("invalid_filter", "skip"));
        }

        if (TryParseSorts(values, out var sorts) is { } sortError)
            return (null, sortError);
        if (TryParseFilters(values, out var filters) is { } filterError)
            return (null, filterError);

        var search = values.TryGetValue("q", out var searchValues) && searchValues.Count > 0
            ? searchValues[0]
            : null;
        return (new RecordQuery(
            filters.Count == 0 ? null : filters,
            sorts.Count == 0 ? null : sorts,
            take,
            skip,
            string.IsNullOrWhiteSpace(search) ? null : search), null);
    }

    private static IResult? TryParseFilters(IQueryCollection values, out List<RecordFilter> filters)
    {
        filters = [];
        foreach (var raw in values["filter"])
        {
            if (string.IsNullOrWhiteSpace(raw))
                return QueryError("invalid_filter", null);
            var parts = raw.Split(':', 3);
            if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
                return QueryError("invalid_filter", parts[0].Length == 0 ? null : parts[0]);
            filters.Add(new RecordFilter(parts[0], parts[1], parts[2]));
        }
        return null;
    }

    private static IResult? TryParseSorts(IQueryCollection values, out List<RecordSort> sorts)
    {
        sorts = [];
        foreach (var raw in values["sort"])
        {
            if (string.IsNullOrWhiteSpace(raw))
                return QueryError("invalid_sort", null);
            var parts = raw.Split(':');
            if (parts.Length > 2 || parts[0].Length == 0)
                return QueryError("invalid_sort", parts[0]);
            if (parts.Length == 2 && parts[1] is not ("asc" or "desc"))
                return QueryError("invalid_sort", parts[0]);
            sorts.Add(new RecordSort(parts[0], parts.Length == 2 && parts[1] == "desc"));
        }
        return null;
    }

    private static string? ExportText(JsonNode? value)
    {
        if (value is null) return null;
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text)) return text;
        return value.ToJsonString();
    }

    private static DataTable ExportTable(IReadOnlyList<string> headers, IEnumerable<string?[]> rows)
    {
        var table = new DataTable();
        foreach (var header in headers)
            table.Columns.Add(header, typeof(string));
        foreach (var row in rows)
            table.Rows.Add(row.Select(cell => (object?)cell ?? DBNull.Value).ToArray());
        return table;
    }

    private static IResult QueryOk(HttpContext context, RecordQueryResult result)
    {
        context.Response.Headers["X-Total-Count"] = result.Total.ToString(CultureInfo.InvariantCulture);
        return Results.Ok(result.Records!.Select(record =>
            new { id = record.Id, dataModelVersion = record.DataModelVersion, data = record.Data }));
    }

    private static IResult QueryError(string error, string? field)
    {
        var body = new Dictionary<string, object?> { ["error"] = error };
        if (field is not null)
            body["field"] = field;
        return Results.Json(body, statusCode: StatusCodes.Status400BadRequest);
    }

    private static bool TryParseBounds(
        IQueryCollection values, string key, int defaultValue, int min, int max, out int result)
    {
        result = defaultValue;
        if (!values.TryGetValue(key, out var raw) || raw.Count == 0 || string.IsNullOrWhiteSpace(raw[0]))
            return true;
        return int.TryParse(raw[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
            && result >= min && result <= max;
    }

    private static string? ReadDisclosureText(JsonObject data, string key)
    {
        if (!data.TryGetPropertyValue(key, out var node) || node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return string.IsNullOrWhiteSpace(text) ? null : text;
        if (node is JsonObject obj)
        {
            foreach (var lang in new[] { "en", "ar" })
                if (obj.TryGetPropertyValue(lang, out var localized) && localized is JsonValue lv
                    && lv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    return s;
        }
        return null;
    }

    private static DateTime? ReadDisclosureTimestamp(JsonObject data, string key)
    {
        var raw = ReadDisclosureText(data, key);
        return raw is not null && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : null;
    }
}
