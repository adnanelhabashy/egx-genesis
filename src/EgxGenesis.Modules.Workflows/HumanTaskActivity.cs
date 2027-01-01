using System.Globalization;
using System.Xml;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Elsa.Extensions;
using Microsoft.Extensions.Logging;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Elsa.Workflows.UIHints;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Waits for a platform-owned Human Task (ADR-0013) and completes with the
/// outcome the person chose. The step's allowed outcomes are its Flowchart ports (#176),
/// chosen per step, so a Creator can route Return back to an earlier step and Reject to the
/// end. The step opens its own Form Version on the Workflow's Business Record, and a resume
/// without an allowed outcome faults instead of completing as Accept.</summary>
[Activity(Category = "Genesis", DisplayName = "Human Task",
    Description = "Waits for a person to act on the step's Form and complete an allowed outcome.")]
public sealed class HumanTaskActivity : Activity
{
    [Input(DisplayName = "Task name", Description = "Shown in the Task Inbox.")]
    public Input<string> TaskName { get; set; } = default!;

    /// <summary>The key of the step's Form in the Application's Release. The task pins the
    /// Version the instance's Release carries, so a later Release never changes it (#176).</summary>
    [Input(DisplayName = "Form", Description = "The key of this step's Form in the Release.")]
    public Input<string> FormKey { get; set; } = default!;

    /// <summary>Whether completing this step freezes a numbered, immutable Form Submission
    /// with a Submission Receipt (ADR-0029, #80).</summary>
    [Input(DisplayName = "Submission point",
        Description = "Whether completing this step freezes a numbered Form Submission.")]
    public Input<bool> IsSubmissionPoint { get; set; } = default!;

    /// <summary>Whether Publish generates a runtime Step Endpoint Definition per allowed outcome
    /// for this Human Task activity (#90).</summary>
    [Input(DisplayName = "Endpoint",
        Description = "Whether Publish exposes this Human Task's outcomes as Step Endpoints.")]
    public Input<bool> Endpoint { get; set; } = default!;

    /// <summary>The outcomes this step allows. Each is a Flowchart port in Elsa Studio
    /// (dynamic outcomes, #176); a completion outside this set is refused.</summary>
    [Input(DisplayName = "Allowed outcomes",
        Description = "The outcomes this step offers; each becomes a Flowchart port.",
        UIHint = InputUIHints.DynamicOutcomes)]
    public Input<string[]> AllowedOutcomes { get; set; } = default!;

    /// <summary>The outcomes that require an Outcome Comment (#382). Empty requires none.</summary>
    [Input(DisplayName = "Comment required outcomes",
        Description = "Outcomes that require an Outcome Comment; leave empty for none.",
        UIHint = InputUIHints.MultiText)]
    public Input<string[]> CommentRequiredOutcomes { get; set; } = default!;

    /// <summary>Per-field access on this step (#400): field key to <c>read</c>, <c>write</c> or
    /// <c>hidden</c>. A field not in the map keeps the Application Role's rights; the step only
    /// ever narrows those rights.</summary>
    [Input(DisplayName = "Field access",
        Description = "Field key to read, write or hidden. Fields not listed keep the role's rights.",
        UIHint = StepFieldAccess.Hint)]
    public Input<Dictionary<string, string>> FieldAccess { get; set; } = default!;

    /// <summary>ADR-0060: whether approving this step requires an e-signature (T8). The
    /// settings are snapshotted on the task at creation like FieldAccess.</summary>
    [Input(DisplayName = "Require signature",
        Description = "Approve requires an e-signature on the step's Attachment field (ADR-0060).")]
    public Input<bool> RequireSignature { get; set; } = default!;

    /// <summary>The Attachment field key on this step's Form whose PDF is signed.</summary>
    [Input(DisplayName = "Signature field",
        Description = "The Attachment field key (PDF only) whose document is signed.")]
    public Input<string> SignatureField { get; set; } = default!;

    /// <summary>Allowed signature capture methods: <c>draw</c> and/or <c>saved-image</c>.
    /// Empty allows both.</summary>
    [Input(DisplayName = "Signature methods",
        Description = "Allowed methods: draw and/or saved-image. Empty allows both.")]
    public Input<string[]> SignatureMethods { get; set; } = default!;

    /// <summary>Signature placement (T8 lead decision): <c>tap</c> (mode 1 the approver taps
    /// where it goes, default box bottom of the last page), <c>fixed</c> (mode 2 the Creator's
    /// page and centre position) or <c>last-page</c> (mode 3 fixed default box last page).</summary>
    [Input(DisplayName = "Signature placement",
        Description = "tap (approver chooses; default last-page box), fixed (Creator page and position) or last-page.")]
    public Input<string> SignaturePlacement { get; set; } = default!;

    /// <summary>Fixed placement page (1-based), used when placement is <c>fixed</c>.</summary>
    [Input(DisplayName = "Signature page",
        Description = "Fixed placement page (1-based); used when placement is fixed.")]
    public Input<int> SignaturePage { get; set; } = default!;

    /// <summary>Fixed placement centre X as a fraction 0..1 of page width.</summary>
    [Input(DisplayName = "Signature X",
        Description = "Fixed placement centre X as a fraction 0..1 of page width.")]
    public Input<double> SignatureX { get; set; } = default!;

    /// <summary>Fixed placement centre Y as a fraction 0..1 of page height.</summary>
    [Input(DisplayName = "Signature Y",
        Description = "Fixed placement centre Y as a fraction 0..1 of page height.")]
    public Input<double> SignatureY { get; set; } = default!;

    /// <summary>ADR-0061: whether the named approver may approve or reject from a link-only
    /// email confirm page (T9). Requires the Signature Step and a named Assignment.</summary>
    [Input(DisplayName = "Email approval",
        Description = "Send a link-only approval email to the named approver (requires email approval TOTP enrollment).")]
    public Input<bool> EmailApproval { get; set; } = default!;

    /// <summary>Lifetime of the Email Approval link in hours (default 24, maximum 72).</summary>
    [Input(DisplayName = "Email approval token hours",
        Description = "Approval link lifetime in hours: 1 to 72 (default 24).")]
    public Input<int> EmailApprovalTokenHours { get; set; } = default!;

    /// <summary>The Business Record the step reads and writes. Empty uses the instance's
    /// <c>RecordId</c> variable, so one Workflow can step through a record's life-cycle.</summary>
    [Input(DisplayName = "Record id", Description = "The Business Record; defaults to the instance's RecordId.")]
    public Input<Guid> RecordId { get; set; } = default!;

    /// <summary>A named Assignment: the user id resolved at creation (ADR-0016).</summary>
    [Input(DisplayName = "Assignee id", Description = "A named Assignment: the user id.")]
    public Input<Guid> AssigneeId { get; set; } = default!;

    /// <summary>A Task Queue Assignment: the Application Role any holder may claim from.</summary>
    [Input(DisplayName = "Assignment role",
        Description = "A Task Queue Assignment: the Application Role any holder may claim.",
        UIHint = InputUIHints.DropDown, UIHandler = typeof(RoleOptionsProvider))]
    public Input<string> AssignmentRole { get; set; } = default!;

    /// <summary>The rule that produced the resolved Assignment: 'user', 'role', or a
    /// resolver such as 'requesters-manager', 'requester' or 'actor-of-step:&lt;id&gt;'
    /// (#166, #176). Defaults from the target's kind.</summary>
    [Input(DisplayName = "Assignment rule",
        Description = "'user', 'role', 'requester', 'actor-of-step:<id>' or 'requesters-manager'.")]
    public Input<string> AssignmentRule { get; set; } = default!;

    /// <summary>Who completed the task (#176): later steps read it, e.g. to assign a
    /// Return to the earlier actor.</summary>
    public Output<Guid> CompletedBy { get; set; } = new();

    /// <summary>The outcome the person completed with (#176).</summary>
    public Output<string> Outcome { get; set; } = new();

    /// <summary>When the task was completed (#176).</summary>
    public Output<DateTimeOffset> CompletedAt { get; set; } = new();

    /// <summary>The Distinct-Actor Rule (ADR-0049): comma- or semicolon-separated ids of
    /// earlier Human Task steps in this Workflow whose actors must not act on this one.
    /// The Creator picks the steps in Elsa Studio; the server resolves who acted on them
    /// and snapshots the result at creation.</summary>
    [Input(DisplayName = "Distinct from",
        Description = "Comma- or semicolon-separated ids of earlier Human Task steps.")]
    public Input<string> DistinctFrom { get; set; } = default!;

    /// <summary>The Application Role that receives the task when the Distinct-Actor Rule
    /// leaves nobody eligible (ADR-0034, ADR-0049). Required when DistinctFrom is set, so
    /// a stranded task is never hidden in silence.</summary>
    [Input(DisplayName = "Escalation role",
        Description = "The Application Role that receives the task when nobody is eligible.",
        UIHint = InputUIHints.DropDown, UIHandler = typeof(RoleOptionsProvider))]
    public Input<string> EscalationRole { get; set; } = default!;

    /// <summary>An ISO-8601 duration added to now (e.g. <c>P2D</c> or <c>PT4H</c>) for the
    /// Due Time (#83). Empty leaves the task with no due time.</summary>
    [Input(DisplayName = "Due after",
        Description = "An ISO-8601 duration added to now, e.g. P2D or PT4H. Optional.")]
    public Input<string> DueAfter { get; set; } = default!;

    /// <summary>The name of a Workflow variable holding an ISO-8601 instant (#83). Wins over
    /// <see cref="DueAfter"/> when set.</summary>
    [Input(DisplayName = "Due from",
        Description = "A Workflow variable holding an ISO-8601 instant. Wins over Due after.")]
    public Input<string> DueFrom { get; set; } = default!;

    /// <summary>Signed minutes before or after the Due Time, comma-separated (#83); a negative
    /// value reminds before it is due.</summary>
    [Input(DisplayName = "Reminder offsets",
        Description = "Comma-separated signed minutes from the Due Time; negative is before.")]
    public Input<string> ReminderOffsets { get; set; } = default!;

    /// <summary>Positive minutes after the Due Time at which the task escalates to its
    /// Escalation Application Role (#83). Empty never escalates.</summary>
    [Input(DisplayName = "Escalate after",
        Description = "Positive minutes after the Due Time; empty never escalates.")]
    public Input<string> EscalationAfter { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        try
        {
            await ExecuteCoreAsync(context);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await IncidentFeeds.OpenActivityFaultAsync(context);
            throw;
        }
    }

    private async ValueTask ExecuteCoreAsync(ActivityExecutionContext context)
    {
        // The Application is a Workflow input on the first execution, but Elsa does not carry
        // the execution input across a resume from an earlier bookmark; the same value is
        // kept as a Workflow variable so a Human Task after any suspend still finds it.
        var applicationId = InstanceGuid(context, "ApplicationId");
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var name = context.Get(TaskName) ?? throw new InvalidOperationException("The Human Task name is required.");
        var role = AssignmentRole is null ? null : context.Get(AssignmentRole);
        var assignee = AssigneeId is null ? Guid.Empty : context.Get(AssigneeId);
        Guid? resolvedAssignee = assignee == Guid.Empty ? null : assignee;
        role = string.IsNullOrWhiteSpace(role) ? null : role;
        var rule = AssignmentRule is null ? null : context.Get(AssignmentRule);
        if (string.IsNullOrWhiteSpace(rule))
            rule = role is null ? "user" : "role";
        var requesterManager = string.Equals(rule, "requesters-manager", StringComparison.Ordinal);
        var requester = string.Equals(rule, "requester", StringComparison.Ordinal);
        var actorOfStep = rule.StartsWith("actor-of-step:", StringComparison.Ordinal);
        if (requesterManager || requester || actorOfStep)
        {
            // These rules resolve the Assignment when the task is created (ADR-0016); a fixed
            // target would silently win over the resolved person.
            if (resolvedAssignee is not null || role is not null)
                throw new InvalidOperationException(
                    $"A Human Task with the '{rule}' rule must leave AssigneeId and AssignmentRole empty.");
        }
        else if ((resolvedAssignee is null) == (role is null))
        {
            throw new InvalidOperationException("A Human Task needs exactly one Assignment: a user or an Application Role.");
        }
        var distinctFrom = ParseActivityIds(DistinctFrom is null ? null : context.Get(DistinctFrom));
        var escalationRole = EscalationRole is null ? null : context.Get(EscalationRole);
        escalationRole = string.IsNullOrWhiteSpace(escalationRole) ? null : escalationRole.Trim();
        if (distinctFrom.Length > 0 && escalationRole is null)
            throw new InvalidOperationException(
                "A Human Task with the Distinct-Actor Rule needs an EscalationRole.");

        // #83: optional Due Time, reminders and escalation. Due from wins over Due after, and
        // a setting without a Due Time fails closed instead of silently never firing.
        var dueAfter = DueAfter is null ? null : context.Get(DueAfter);
        var dueFrom = DueFrom is null ? null : context.Get(DueFrom);
        var reminderOffsets = ParseMinutes(ReminderOffsets is null ? null : context.Get(ReminderOffsets));
        var escalationAfter = ParsePositiveMinutes(
            EscalationAfter is null ? null : context.Get(EscalationAfter));
        DateTimeOffset? dueAt = null;
        if (!string.IsNullOrWhiteSpace(dueFrom))
        {
            dueAt = ParseInstant(context.GetVariable<object>(dueFrom.Trim()))
                ?? throw new InvalidOperationException(
                    $"The Due from variable \"{dueFrom.Trim()}\" holds no ISO-8601 instant.");
        }
        else if (!string.IsNullOrWhiteSpace(dueAfter))
        {
            dueAt = DateTimeOffset.UtcNow + ParseDuration(dueAfter.Trim());
        }
        if (dueAt is null && (reminderOffsets.Length > 0 || escalationAfter is not null))
            throw new InvalidOperationException(
                "A Human Task with reminders or an escalation needs a Due after or Due from.");
        if (escalationAfter is not null && escalationRole is null)
            throw new InvalidOperationException(
                "A Human Task with an escalation needs an EscalationRole.");

        // #176: the step's Form Version is the one the instance's Release pins, never the
        // active Release or a newer Version (ADR-0006).
        var formKey = FormKey is null ? null : context.Get(FormKey);
        if (string.IsNullOrWhiteSpace(formKey))
            throw new InvalidOperationException("The Human Task FormKey is required.");
        var releaseNo = InstanceInt(context, "ReleaseNo")
            ?? throw new InvalidOperationException("The Workflow ReleaseNo input is required.");
        var form = await context.GetRequiredService<IApplications>().GetReleaseDefinitionAsync(applicationId,
            releaseNo, DefinitionKind.Form, formKey.Trim(), context.CancellationToken)
            ?? throw new InvalidOperationException(
                $"Release {releaseNo} has no Form Definition \"{formKey.Trim()}\".");
        var recordId = RecordId is null ? Guid.Empty : context.Get(RecordId);
        if (recordId == Guid.Empty)
            recordId = InstanceGuid(context, "RecordId");
        if (recordId == Guid.Empty)
            throw new InvalidOperationException("The Human Task Business Record (RecordId) is required.");
        var allowedOutcomes = (AllowedOutcomes is null ? null : context.Get(AllowedOutcomes) ?? [])
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome))
            .Select(outcome => outcome.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (allowedOutcomes.Length == 0)
            throw new InvalidOperationException("The Human Task needs at least one allowed outcome.");
        var commentRequiredOutcomes = (CommentRequiredOutcomes is null
                ? []
                : context.Get(CommentRequiredOutcomes) ?? [])
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome))
            .Select(outcome => outcome.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // The resume callback needs the same set after a restart; the input stays on the
        // activity, and the variable survives the bookmark (ADR-0013).
        context.SetDynamicVariable($"step.{context.Activity.Id}.AllowedOutcomes", allowedOutcomes);

        var isSubmissionPoint = IsSubmissionPoint is not null && context.Get(IsSubmissionPoint);
        var fieldAccess = FieldAccess is null ? null : context.Get(FieldAccess);
        var signature = ParseSignature(context);
        // ADR-0060: a Signature Step's Reject always needs an Outcome Comment.
        if (signature.Enabled && !commentRequiredOutcomes.Contains(HumanTaskOutcomes.Reject, StringComparer.Ordinal))
            commentRequiredOutcomes = [.. commentRequiredOutcomes, HumanTaskOutcomes.Reject];
        var emailApproval = ParseEmailApproval(context, signature, role);
        var workflows = context.GetRequiredService<IWorkflows>();
        if (requesterManager)
            resolvedAssignee = await RequesterManagerAsync(context, applicationId);
        else if (requester)
        {
            var requesterId = InstanceGuid(context, "RequesterId");
            resolvedAssignee = requesterId == Guid.Empty ? null : requesterId;
        }
        else if (actorOfStep)
        {
            // #176: the person who completed the named earlier step (the Return target).
            var stepId = rule["actor-of-step:".Length..].Trim();
            if (stepId.Length == 0)
                throw new InvalidOperationException(
                    "An 'actor-of-step' Assignment rule needs the earlier step's Activity id.");
            var earlierActor = InstanceGuid(context, $"step.{stepId}.CompletedBy");
            resolvedAssignee = earlierActor == Guid.Empty ? null : earlierActor;
        }
        Guid taskId;
        if ((requesterManager || requester || actorOfStep) && resolvedAssignee is null)
        {
            // Never the requester: an unresolved Assignment goes to its Escalation Role queue,
            // or faults so #95 surfaces an Incident.
            if (escalationRole is null)
                throw new InvalidOperationException(
                    $"The '{rule}' Assignment could not be resolved; set an EscalationRole so the task stays visible.");
            taskId = await workflows.OpenUnresolvedTask(applicationId, escalationRole, name,
                context.WorkflowExecutionContext.Id, context.Activity.Id, context.Id, rule,
                context.CancellationToken);
        }
        else
        {
            taskId = await workflows.OpenTask(applicationId, resolvedAssignee, role, rule, name,
                context.WorkflowExecutionContext.Id, context.Activity.Id, context.Id,
                formKey.Trim(), form.Version, recordId, allowedOutcomes,
                dueAt, reminderOffsets, escalationAfter, distinctFrom, escalationRole, isSubmissionPoint,
                commentRequiredOutcomes: commentRequiredOutcomes,
                fieldAccess: fieldAccess,
                cancellationToken: context.CancellationToken,
                signature: signature.Enabled ? signature : null,
                emailApproval: emailApproval.Enabled ? emailApproval : null);
        }
        // The Admin's instance list shows the step the instance waits on (#74).
        await workflows.MarkInstanceAsync(applicationId, context.WorkflowExecutionContext.Id,
            currentStep: name, cancellationToken: context.CancellationToken);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = taskId.ToString(),
            Callback = ResumeAsync,
            IncludeActivityInstanceId = false,
            AutoBurn = true,
        });
    }

    // Resolves "the requester's manager" from the raw DN and the requester id the start path
    // puts on the instance (#166, #178). Every failure — no DN, an unknown DN, a manager
    // without Membership, the requester themselves, or an unreachable directory — returns
    // null; the caller escalates or faults and never assigns the work to the requester.
    private static async Task<Guid?> RequesterManagerAsync(ActivityExecutionContext context, Guid applicationId)
    {
        var requesterId = InstanceGuid(context, "RequesterId");
        var managerDn = InstanceString(context, "RequesterManagerDn");
        if (requesterId == Guid.Empty || string.IsNullOrWhiteSpace(managerDn))
            return null;

        Guid? managerId;
        try
        {
            managerId = await context.GetRequiredService<IDirectory>()
                .FindByDistinguishedNameAsync(managerDn, context.CancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !context.CancellationToken.IsCancellationRequested)
        {
            // An outage must reach operators, not only an escalated task, without logging
            // the manager's name or DN (personal data, #186).
            context.GetService<ILogger<HumanTaskActivity>>()?.LogWarning(exception,
                "The directory lookup for the requester's manager failed; the task will escalate.");
            return null;
        }
        if (managerId is null || managerId == requesterId)
            return null;

        // Membership is Admission (GLOSSARY): a manager outside the Application cannot act
        // on its tasks, so assigning there would strand the task in silence.
        var membership = await context.GetRequiredService<IAccess>()
            .GetMembershipAsync(applicationId, managerId.Value, context.CancellationToken);
        return membership is null ? null : managerId;
    }

    // Workflow variables are persisted as JSON, so an id comes back as a string; the first
    // execution may carry it as the Workflow input instead.
    private static Guid InstanceGuid(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input) && input is Guid inputId)
            return inputId;
        return context.GetVariable<object>(name) switch
        {
            Guid stored => stored,
            string stored when Guid.TryParse(stored, out var parsed) => parsed,
            _ => Guid.Empty,
        };
    }

    private static string? InstanceString(ActivityExecutionContext context, string name) =>
        context.WorkflowInput.TryGetValue(name, out var input) && input is string inputValue
            ? inputValue
            : context.GetVariable<object>(name) as string;

    private static int? InstanceInt(ActivityExecutionContext context, string name) =>
        context.WorkflowInput.TryGetValue(name, out var input) && input is int inputValue
            ? inputValue
            : context.GetVariable<object>(name) switch
            {
                int stored => stored,
                long stored => (int)stored,
                string stored when int.TryParse(stored, out var parsed) => parsed,
                _ => null,
            };

    // The Studio property is a single text input, so the Creator lists the earlier
    // Activity ids separated by commas or semicolons.
    private static string[] ParseActivityIds(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

    // #83: the same single-text-input shape for signed minutes and for the delay.
    private static int[] ParseMinutes(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var minutes)
                    ? minutes
                    : throw new InvalidOperationException($"\"{part}\" is not a whole number of minutes."))
                .Distinct()
                .ToArray();

    private static int? ParsePositiveMinutes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes <= 0)
            throw new InvalidOperationException(
                "Escalate after is a positive whole number of minutes.");
        return minutes;
    }

    private static TimeSpan ParseDuration(string value)
    {
        try
        {
            return XmlConvert.ToTimeSpan(value);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"Due after \"{value}\" is not an ISO-8601 duration.");
        }
    }

    private static DateTimeOffset? ParseInstant(object? value) => value switch
    {
        DateTimeOffset instant => instant,
        DateTime date => new DateTimeOffset(date),
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var parsed) => parsed,
        _ => null,
    };

    // T8: read the Signature Step settings the Creator set on this Human Task. The same
    // rules are enforced at Publish (DefinitionValidator); a hand-written Draft that slips
    // through still fails closed here instead of opening an unusable step.
    private SignatureStepSnapshot ParseSignature(ActivityExecutionContext context)
    {
        var required = RequireSignature is not null && context.Get(RequireSignature);
        if (!required) return SignatureStepSnapshot.Disabled;
        var field = string.IsNullOrWhiteSpace(SignatureField is null ? null : context.Get(SignatureField))
            ? throw new InvalidOperationException("A Signature Step needs a Signature field.")
            : context.Get(SignatureField).Trim();
        var methods = (SignatureMethods is null ? [] : context.Get(SignatureMethods) ?? [])
            .Where(method => !string.IsNullOrWhiteSpace(method))
            .Select(method => method.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (methods.Length == 0) methods = [.. EgxGenesis.Modules.Records.SignatureMethods.All];
        if (methods.Any(method => !EgxGenesis.Modules.Records.SignatureMethods.IsValid(method)))
            throw new InvalidOperationException("A Signature Step allows only the draw and saved-image methods.");
        var placement = (SignaturePlacement is null ? null : context.Get(SignaturePlacement))?.Trim();
        if (string.IsNullOrWhiteSpace(placement)) placement = SignaturePlacements.Tap;
        if (!SignaturePlacements.IsValidMode(placement))
            throw new InvalidOperationException(
                "Signature placement must be tap, fixed or last-page.");
        int? page = SignaturePage is null ? null : context.Get(SignaturePage);
        double? x = SignatureX is null ? null : context.Get(SignatureX);
        double? y = SignatureY is null ? null : context.Get(SignatureY);
        if (placement == SignaturePlacements.Fixed)
        {
            if (page is not > 0 || x is not { } fixedX || y is not { } fixedY
                || double.IsNaN(fixedX) || fixedX is < 0 or > 1 || double.IsNaN(fixedY)
                || fixedY is < 0 or > 1)
                throw new InvalidOperationException(
                    "A fixed Signature placement needs a page (1 or more) and X/Y fractions between 0 and 1.");
        }
        else
        {
            page = null;
            x = null;
            y = null;
        }
        return new SignatureStepSnapshot(true, field, methods, placement, page, x, y);
    }

    // T9: read the Email Approval settings. A role queue cannot use it, and it needs the
    // Signature Step for Approve; a hand-written Draft that slips past Publish fails closed.
    private EmailApprovalStepSnapshot ParseEmailApproval(ActivityExecutionContext context,
        SignatureStepSnapshot signature, string? role)
    {
        var enabled = EmailApproval is not null && context.Get(EmailApproval);
        if (!enabled) return EmailApprovalStepSnapshot.Disabled;
        if (!signature.Enabled)
            throw new InvalidOperationException("Email Approval needs the Signature Step for Approve.");
        if (!string.IsNullOrWhiteSpace(role))
            throw new InvalidOperationException("Email Approval needs a named Assignment, not a Task Queue.");
        var hours = EmailApprovalTokenHours is null ? 0 : context.Get(EmailApprovalTokenHours);
        if (hours == 0) hours = EmailApprovalStepSnapshot.DefaultTokenHours;
        if (hours is < EmailApprovalStepSnapshot.MinTokenHours or > EmailApprovalStepSnapshot.MaxTokenHours)
            throw new InvalidOperationException("Email Approval token lifetime must be 1 to 72 hours.");
        return new EmailApprovalStepSnapshot(true, hours);
    }

    // The worker resumes the bookmark with the outcome the person chose, plus who and when.
    // A missing or unknown outcome faults the Activity (#176): it never completes as Accept,
    // and the reconcile pass raises an Incident after three failed attempts (#95, ADR-0040).
    private static async ValueTask ResumeAsync(ActivityExecutionContext context)
    {
        var outcome = context.WorkflowInput.TryGetValue("Outcome", out var value) ? value?.ToString() : null;
        if (string.IsNullOrWhiteSpace(outcome))
            throw new InvalidOperationException(
                "The Human Task resume carries no Outcome; it never completes as Accept.");
        var activity = (HumanTaskActivity)context.Activity;
        var allowed = AllowedOutcomesOf(context, activity);
        if (allowed.Length > 0 && !allowed.Contains(outcome, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"The outcome \"{outcome}\" is not one of the step's allowed outcomes.");

        var completedBy = context.WorkflowInput.TryGetValue("CompletedBy", out var by) && by is Guid actor
            ? actor
            : (Guid?)null;
        var completedAt = context.WorkflowInput.TryGetValue("CompletedAt", out var at) ? at switch
        {
            DateTimeOffset timestamp => timestamp,
            DateTime timestamp => new DateTimeOffset(timestamp),
            string text when DateTimeOffset.TryParse(text, out var parsed) => parsed,
            _ => (DateTimeOffset?)null,
        } : null;
        // Later steps read step.<activityId>.*; an 'actor-of-step' Assignment resolves here.
        // Dynamic variables belong to the enclosing Flowchart and survive a restart.
        if (completedBy is { } completedActor)
            context.SetDynamicVariable($"step.{context.Activity.Id}.CompletedBy", completedActor);
        context.SetDynamicVariable($"step.{context.Activity.Id}.Outcome", outcome);
        if (completedAt is { } completedTime)
            context.SetDynamicVariable($"step.{context.Activity.Id}.CompletedAt", completedTime);
        if (completedBy is { } actorId)
            context.Set(activity.CompletedBy, actorId);
        context.Set(activity.Outcome, outcome);
        if (completedAt is { } time)
            context.Set(activity.CompletedAt, time);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    private static string[] AllowedOutcomesOf(ActivityExecutionContext context, HumanTaskActivity activity)
    {
        if (context.GetVariable<object>($"step.{context.Activity.Id}.AllowedOutcomes") is string[] stored
            && stored.Length > 0)
            return stored;
        if (activity.AllowedOutcomes is null)
            return [];
        return (context.Get(activity.AllowedOutcomes) ?? [])
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome))
            .ToArray();
    }
}
