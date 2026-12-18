using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Reporting;
using EgxGenesis.Themes;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

// Issue #401: the guided Report authoring flow inside Studio. A Report reads only Reporting Views
// the Creator holds the role for; the server generates the starter .trdx and saves the Draft.
public static class ReportAuthoringEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record CreateReportRequest(string View, string Template, string Title, string Key,
        bool RightToLeft, IReadOnlyList<ReportParameter>? Parameters = null);
    public sealed record DuplicateReportRequest(string Key, string? Title = null);
    public sealed record PreviewReportRequest(string? Format, Dictionary<string, string?>? Parameters = null);

    public static IEndpointRouteBuilder MapReportAuthoringEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var design = app.MapGroup("/api/design/applications/{slug}").RequireAuthorization(sessionRequired);

        design.MapGet("/reporting-views", async (string slug, HttpContext context,
            IApplications applications, IReportingViews reportingViews, IRecords records, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null) return failure;
            var groups = Groups(context);
            var views = new List<object>();
            foreach (var view in await applications.GetActiveDefinitionsAsync(application.Id,
                         DefinitionKind.ReportingView, context.RequestAborted))
            {
                var resolved = await reportingViews.ResolveAsync(application.Id, actorId, groups, view.Key,
                    context.RequestAborted);
                if (resolved.Outcome != ReportingViewOutcome.Ok) continue;
                var fields = await FieldsAsync(application.Id, view.Content, resolved.Columns!, records,
                    context.RequestAborted);
                ReportingViewDefinition.Validate(view.Content, out var definition);
                views.Add(new { key = view.Key, entity = definition!.Entity, role = definition.Role, fields });
            }
            var roles = await access.ListRoleNamesAsync(application.Id, context.RequestAborted);
            return Results.Ok(new { views, roles });
        });

        design.MapPost("/reports", async (string slug, CreateReportRequest body, HttpContext context,
            IApplications applications, IReportingViews reportingViews, IRecords records, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null) return failure;
            if (!ReportDefinitionParser.IsReportingViewKey(body.Key)
                || string.IsNullOrWhiteSpace(body.Title) || body.Title.Length > 200
                || !Enum.TryParse<ReportTemplate>(body.Template, ignoreCase: true, out var template))
                return Results.BadRequest(new { error = "report_invalid_definition" });

            var resolved = await reportingViews.ResolveAsync(application.Id, actorId, Groups(context),
                body.View, context.RequestAborted);
            if (resolved.Outcome != ReportingViewOutcome.Ok)
                return Results.NotFound(new { error = "reporting_view_unknown" });

            var view = await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.ReportingView,
                body.View, context.RequestAborted);
            var fields = await FieldsAsync(application.Id, view!.Content, resolved.Columns!, records,
                context.RequestAborted);
            var themeDefinition = await LoadThemeAsync(application.Id, applications, context.RequestAborted);
            var layout = ReportTemplates.Generate(template, body.View, fields,
                ReportTheme.FromDefinition(themeDefinition, body.RightToLeft));
            var content = JsonSerializer.Serialize(new
            {
                title = body.Title.Trim(),
                view = body.View,
                parameters = body.Parameters ?? [],
                layout,
            });
            if (ReportDefinitionParser.Parse(content) is null)
                return Results.BadRequest(new { error = "report_invalid_definition" });

            Draft saved;
            try
            {
                saved = await applications.SaveDraftAsync(application.Id, actorId, DefinitionKind.Report,
                    body.Key, content, 0, context.RequestAborted);
            }
            catch (RevisionConflictException)
            {
                return Results.Conflict(new { error = "report_exists" });
            }

            await BffEndpoints.RecordAuditAsync(context, context.User, "definition.draft_saved",
                new Dictionary<string, string?> { ["kind"] = "Report", ["key"] = body.Key });
            return Results.Ok(new { key = body.Key, revision = saved.Revision });
        });

        design.MapGet("/reports", async (string slug, HttpContext context,
            IApplications applications, IDefinitions definitions, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator || membership.Reviewer);
            if (failure is not null) return failure;

            var summaries = await definitions.ListDraftsAsync(application.Id, DefinitionKind.Report,
                context.RequestAborted);
            var active = (await applications.GetActiveDefinitionsAsync(application.Id, DefinitionKind.Report,
                context.RequestAborted)).ToDictionary(d => d.Key, StringComparer.Ordinal);
            var review = await applications.GetReviewAsync(application.Id, context.RequestAborted);
            var inReview = review.SubmittedAt is not null;
            var canEdit = DesignTimeAuthorization.IsAdmin(context.User)
                || (await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted))?.Creator == true;
            var rolesByView = (await applications.GetActiveDefinitionsAsync(application.Id,
                    DefinitionKind.ReportingView, context.RequestAborted))
                .Select(v => (v.Key, Role: ReportingViewRole(v.Content)))
                .Where(v => v.Role is not null)
                .ToDictionary(v => v.Key, v => v.Role!, StringComparer.Ordinal);

            var reports = new List<object>();
            foreach (var summary in summaries)
            {
                var key = summary.Key.Key;
                var draft = await definitions.GetDraftAsync(application.Id, summary.Key, context.RequestAborted);
                active.TryGetValue(key, out var published);
                var parsed = ReportDefinitionParser.Parse(draft?.Content ?? published?.Content ?? "");
                if (parsed is null) continue;
                var state = published is null ? "draft"
                    : inReview && draft is not null ? "inReview"
                    : !summary.DiffersFromActive ? "published"
                    : "draft";
                reports.Add(new
                {
                    key,
                    title = parsed.Title,
                    view = parsed.View,
                    roles = rolesByView.TryGetValue(parsed.View, out var role) ? new[] { role } : [],
                    state,
                    draftRevision = summary.DraftRevision,
                    activeVersion = summary.ActiveVersion,
                });
            }
            return Results.Ok(new { reports, canEdit });
        });

        design.MapPost("/reports/{key}/duplicate", async (string slug, string key, DuplicateReportRequest body,
            HttpContext context, IApplications applications, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null) return failure;
            if (!ReportDefinitionParser.IsReportingViewKey(body.Key))
                return Results.BadRequest(new { error = "report_invalid_definition" });

            var draft = await applications.GetDraftAsync(application.Id,
                new DefinitionKey(DefinitionKind.Report, key), context.RequestAborted);
            var sourceContent = draft?.Content ?? (await applications.GetActiveDefinitionAsync(application.Id,
                DefinitionKind.Report, key, context.RequestAborted))?.Content;
            var parsed = sourceContent is null ? null : ReportDefinitionParser.Parse(sourceContent);
            if (parsed is null)
                return Results.NotFound(new { error = "report_not_found" });

            var content = JsonSerializer.Serialize(new
            {
                title = string.IsNullOrWhiteSpace(body.Title) ? parsed.Title + " (copy)" : body.Title.Trim(),
                view = parsed.View,
                parameters = parsed.Parameters,
                layout = parsed.Layout,
            });
            Draft saved;
            try
            {
                saved = await applications.SaveDraftAsync(application.Id, actorId, DefinitionKind.Report,
                    body.Key, content, 0, context.RequestAborted);
            }
            catch (RevisionConflictException)
            {
                return Results.Conflict(new { error = "report_exists" });
            }
            return Results.Ok(new { key = body.Key, revision = saved.Revision });
        });

        design.MapPost("/reports/{key}/preview", async (string slug, string key, PreviewReportRequest body,
            HttpContext context, IApplications applications, TelerikReportingAdapter reports, IAccess access) =>
        {
            var (application, actorId, failure) = await AuthorizeAsync(context, slug, applications, access,
                membership => membership.Creator);
            if (failure is not null) return failure;
            if (body.Format is not ("pdf" or "xlsx"))
                return Results.BadRequest(new { error = "report_format_invalid" });

            var result = await reports.RunDraftAsync(application.Id, actorId, Groups(context), key,
                body.Parameters ?? new Dictionary<string, string?>(),
                body.Format == "pdf" ? ReportFormat.Pdf : ReportFormat.Xlsx, context.RequestAborted);
            return result.Outcome switch
            {
                ReportRunOutcome.Ok => Results.File(result.Content!,
                    body.Format == "pdf" ? "application/pdf"
                        : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{key}.{body.Format}"),
                ReportRunOutcome.NotFound => Results.NotFound(new { error = "report_not_found" }),
                _ => Results.BadRequest(new { error = result.Error }),
            };
        });

        return app;
    }

    public static string? ValidateReportContent(string content)
    {
        if (ReportDefinitionParser.Parse(content) is not { } report)
            return "report_invalid_definition";
        return ReportLayoutValidator.Validate(report.Layout);
    }

    private static string? ReportingViewRole(string content) =>
        ReportingViewDefinition.Validate(content, out var definition) is null ? definition!.Role : null;

    private static async Task<IReadOnlyList<ViewField>> FieldsAsync(Guid applicationId, string viewContent,
        IReadOnlyList<string> columns, IRecords records, CancellationToken cancellationToken)
    {
        ReportingViewDefinition.Validate(viewContent, out var view);
        var model = await records.GetFieldDefinitionsAsync(applicationId, view!.Entity, cancellationToken) ?? [];
        var types = model.ToDictionary(field => field.Name, field => field.Type, StringComparer.Ordinal);
        return columns.Select(name => new ViewField(name, types.GetValueOrDefault(name, "string"))).ToArray();
    }

    private static async Task<ThemeDefinition> LoadThemeAsync(Guid applicationId, IApplications applications,
        CancellationToken cancellationToken)
    {
        var active = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Theme, "theme",
            cancellationToken);
        return active is null
            ? ThemeDefinition.Default
            : JsonSerializer.Deserialize<ThemeDefinition>(active.Content, ThemeDefinition.JsonOptions)
              ?? ThemeDefinition.Default;
    }

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();

    private static async Task<(ApplicationInfo? Application, Guid ActorId, IResult? Failure)> AuthorizeAsync(
        HttpContext context, string slug, IApplications applications, IAccess access,
        Func<Membership, bool> role)
    {
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return (null, Guid.Empty, Results.Forbid());
        var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
        if (application is null)
            return (null, actorId, Results.NotFound(new { error = "unknown_application" }));
        if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, role))
            return (application, actorId, Results.Forbid());
        return (application, actorId, null);
    }
}
