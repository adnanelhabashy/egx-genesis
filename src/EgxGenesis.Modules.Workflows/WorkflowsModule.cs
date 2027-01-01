using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Plugins;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Workflows;

// Assignment is stored resolved at creation (ADR-0016): a user id or an Application Role
// (Task Queue), plus the rule that produced it. Issue #166 adds the 'requesters-manager'
// rule through the same columns; #176 adds 'requester' and 'actor-of-step:<activityId>'.
// The Distinct-Actor Rule (ADR-0049) is snapshotted at creation too: excluded_actor_ids
// names the people who acted on the earlier steps the Creator marked, and escalation_role
// is the Application Role that receives the task when the rule leaves nobody eligible.
// A step also owns its Form Version, its Business Record and the outcomes it allows (#176).
public sealed record HumanTaskInfo(Guid Id, Guid ApplicationId, string Name, int Revision, string State,
    string AssignmentRule, Guid? AssigneeId, string? AssignmentRole, Guid? ClaimedBy,
    Guid? RecordId = null, string? Entity = null, Guid? OnBehalfOf = null,
    DateTimeOffset? DueAt = null);

/// <summary>The role and eligible holders a Reassign picker offers for one task: the task's
/// own role, the effective role queried (falling back to <paramref name="TaskRole"/>), and the
/// holders minus the current assignee, claimant and Distinct-Actor exclusions.</summary>
public sealed record AssignableRoleHolders(string? TaskRole, string? Role, IReadOnlyList<Guid> Holders);

/// <summary>A Human Task step's task row (#176): its Form Version, its Business Record and
/// the outcomes it allows.</summary>
public sealed record HumanTaskStepInfo(Guid Id, Guid ApplicationId, string Name, int Revision, string State,
    string AssignmentRule, Guid? AssigneeId, string? AssignmentRole, Guid? ClaimedBy,
    string FormKey, int FormVersion, Guid RecordId, IReadOnlyList<string> AllowedOutcomes,
    IReadOnlyList<string> CommentRequiredOutcomes, SignatureStepSnapshot? Signature = null,
    EmailApprovalStepSnapshot? EmailApproval = null);

/// <summary>T9: the receipt shown after an Email Approval decision; no document bytes and no
/// Outcome Comment free text (the comment stays in the authorized task history).</summary>
public sealed record EmailApprovalReceipt(Guid ApplicationId, Guid HumanTaskId, string Outcome,
    string Decision, DateTimeOffset CompletedAt, Guid ApproverId, string? Method,
    string? OriginalSha256, string? SignedSha256, long? SignedDocumentId, long? SignedFileId,
    string? CommentRef);

/// <summary>T23 (ADR-0061): the Admin started a pending enrollment; the setup link went only
/// to the approver's directory email, so no code, token or seed is returned here.</summary>
public sealed record AdminEnrollmentStarted(int Revision, DateTimeOffset ExpiresAt);

/// <summary>T9: the decision context passed into CompleteTask so the token is consumed and
/// the ticket invalidated in the same transaction as the outcome and resume outbox.</summary>
public sealed record EmailApprovalDecision(Guid TokenId, string TokenHash, Guid TicketId,
    Guid ApproverId, int AssignmentRevision, EmailApprovalBinding Binding);

/// <summary>T8: the Signature Step's readiness on the step read. A non-PDF Attachment is
/// reported here so the approver sees no signature UI; the server refuses the completion too.</summary>
public sealed record SignatureStepState(Guid? AttachmentId, string State, int? PageCount = null,
    string? Error = null, string? SignedSha256 = null, long? SignedDocumentId = null);

public sealed record SignaturePageResult(AttachmentOutcome Outcome, byte[]? Bytes = null,
    string? ContentType = null, Guid? IntentId = null);

/// <summary>Who completed a Human Task, with which outcome and when (#176): later steps read
/// it, e.g. to assign the work back to the earlier actor.</summary>
public sealed record HumanTaskCompletedFacts(Guid CompletedBy, string Outcome, DateTimeOffset CompletedAt);

/// <summary>The previous completed step of this Workflow Instance (#382): a Returned task
/// shows the outcome and Outcome Comment that sent it back.</summary>
public sealed record HumanTaskPreviousCompletion(string Outcome, string? Comment);

/// <summary>The step a person opens (#176): the pinned Form Version's schema, the Business
/// Record with unreadable fields stripped, the caller's writable fields, and the completion
/// facts once the task is done.</summary>
public sealed record HumanTaskStep(HumanTaskStepInfo Task, string FormSchema, BusinessRecord Record,
    string Entity, IReadOnlyList<string> WritableFields, HumanTaskCompletedFacts? CompletedFacts,
    bool Processing, HumanTaskPreviousCompletion? PreviousCompletion = null,
    SignatureStepState? SignatureState = null);

public enum TaskCompletionStatus
{
    Completed, NotFound, Denied, StaleRevision, Excluded,
    /// <summary>The outcome is outside the step's allowed outcomes (#176).</summary>
    OutcomeNotAllowed,
    /// <summary>The outcome requires an Outcome Comment and none was given (#382).</summary>
    CommentRequired,
    /// <summary>The Outcome Comment exceeds the 2000-character bound (#382).</summary>
    CommentTooLong,
    /// <summary>A submitted field is not a bound component of the pinned Form Version (#176).</summary>
    FieldNotOnForm,
    /// <summary>A submitted field is not writable for the caller at this step (#400).</summary>
    FieldNotWritable,
    /// <summary>The submitted data violates the Form, the Data Model or field permissions.</summary>
    Invalid,
    /// <summary>The Business Record changed since the step read it; reload and retry.</summary>
    RecordConflict,
    /// <summary>A Signature Step approval was submitted without a signature.</summary>
    SignatureRequired,
    /// <summary>The signature was refused (non-PDF, encrypted, active content, hidden field,
    /// wrong method/image, changed source); the task stays open.</summary>
    SignatureRefused,
    /// <summary>The document store (Mayan) is unreachable; retry later, nothing was signed.</summary>
    SignatureUnavailable,
    /// <summary>T9: the Email Approval token/ticket was refused or expired; the task stays open.</summary>
    EmailApprovalRefused,
}

public sealed record HumanTaskCompletion(TaskCompletionStatus Status, int Revision, string? Outcome = null,
    string? Field = null, IReadOnlyList<RecordError>? Errors = null, SubmissionReceipt? Receipt = null,
    string[]? AllowedOutcomes = null, IReadOnlyDictionary<string, string[]>? FieldErrors = null,
    string? Error = null);

public sealed record StepTaskMatch(Guid TaskId, int Revision, string ActivityId,
    string[] AllowedOutcomes, bool IsOpen, bool MatchesActivity, Guid? RecordId);

public enum TaskActionStatus { Applied, NotFound, Denied, StaleRevision, Invalid, Excluded, FieldNotOnForm, FieldNotWritable, RecordConflict }
public sealed record HumanTaskActionResult(TaskActionStatus Status, int Revision, string? Field = null,
    IReadOnlyList<RecordError>? Errors = null, string? State = null);

/// <summary>A running Workflow Instance as the Admin lists it by Release and step (#74):
/// its pinned Release, the step it waits on and how it finished.</summary>
public sealed record WorkflowInstanceRow(
    string InstanceId, int ReleaseNo, string? CurrentStep, string State,
    Guid RecordId, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    DateTimeOffset? CancelledAt, Guid? CancelledBy);

/// <summary>What a bulk Admin action did to one instance (#74).</summary>
public enum InstanceActionOutcome { Cancelled, Started, Withdrawn, NotFound, AlreadyFinished }

public sealed record InstanceActionResult(string InstanceId, InstanceActionOutcome Outcome, Guid? StartId = null);

/// <summary>The conventional outcomes (#67). A step configures its own set (#176); these
/// names remain the defaults a Creator usually wires.</summary>
public static class HumanTaskOutcomes
{
    public const string Accept = "Accept";
    public const string Submit = "Submit";
    public const string Return = "Return";
    public const string Reject = "Reject";
    public static readonly string[] All = [Accept, Submit, Return, Reject];
}

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IWorkflows
{
    Task<Guid> Start(string definitionId, Guid actorId);

    /// <summary>Stores the Human Task with its already-resolved Assignment, its pinned Form
    /// Version, its Business Record and its allowed outcomes, and returns the stored id.
    /// Replaying the same Workflow Instance and Activity (a crash between this row and
    /// Elsa's bookmark) updates the activity instance instead of creating a second task —
    /// the duplicate in #66's finding. <paramref name="distinctFromActivityIds"/> resolves
    /// the Distinct-Actor Rule against completed earlier steps of the same instance and
    /// snapshots the result on the task; when the rule leaves nobody eligible, the task
    /// starts Escalated and <paramref name="escalationRole"/> receives it. An empty outcome
    /// set or a blank Form is refused: a step that offers nothing fails closed (#176).</summary>
    Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole, string assignmentRule,
        string name, string workflowInstanceId, string activityId, string activityInstanceId,
        string formKey, int formVersion, Guid recordId, IReadOnlyCollection<string> allowedOutcomes,
        DateTimeOffset? dueAt = null, IReadOnlyList<int>? reminderOffsetsMinutes = null,
        int? escalationAfterMinutes = null, IReadOnlyCollection<string>? distinctFromActivityIds = null,
        string? escalationRole = null, bool isSubmissionPoint = false,
        IReadOnlyCollection<string>? commentRequiredOutcomes = null,
        IReadOnlyDictionary<string, string>? fieldAccess = null,
        CancellationToken cancellationToken = default,
        SignatureStepSnapshot? signature = null,
        EmailApprovalStepSnapshot? emailApproval = null);

    /// <summary>Stores a Human Task whose Assignment could not be resolved — no manager, an
    /// unknown DN, a manager without Membership, a failed directory call, a missing Requester
    /// or an actor-of-step with no earlier actor (#166, #176). It starts <c>Escalated</c> in
    /// its Escalation Application Role queue, with no assignee, and its history records
    /// <c>assignment_unresolved</c>, so the outcome is visible, never silent. Replaying the
    /// same Activity updates the stored task instead of creating a second one.</summary>
    Task<Guid> OpenUnresolvedTask(Guid applicationId, string escalationRole, string name,
        string workflowInstanceId, string activityId, string activityInstanceId,
        string assignmentRule = "requesters-manager", CancellationToken cancellationToken = default);

    /// <summary>Queued task: one eligible holder of its Application Role wins the claim.
    /// The authorization and the state change are the same SQL statement (#67). A holder
    /// the Distinct-Actor Rule excludes is refused and the attempt is kept (#68).</summary>
    Task<HumanTaskActionResult> ClaimTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default);

    /// <summary>Returns a claimed queue task to its queue; recorded in the task history.</summary>
    Task<HumanTaskActionResult> ReleaseTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, CancellationToken cancellationToken = default);

    /// <summary>Explicit reassignment (ADR-0016): stores the new resolved Assignment and
    /// keeps the previous one in the task history. The caller decides who may reassign;
    /// a target the Distinct-Actor Rule excludes is refused.</summary>
    Task<HumanTaskActionResult> ReassignTask(Guid applicationId, Guid taskId, Guid actorId,
        Guid? assigneeId, string? assignmentRole, string assignmentRule, int revision,
        CancellationToken cancellationToken = default);

    /// <summary>One step for its assignee or claimer (#176): the pinned Form Version's schema,
    /// the Business Record with unreadable fields stripped, the fields the caller may write,
    /// the allowed outcomes and the completion facts. A holder of an Escalated task's
    /// Escalation Application Role may open it too (#447). Null (a 404) for anyone else, so an
    /// unknown task and a task the caller may not see are indistinguishable.</summary>
    Task<HumanTaskStep?> GetTaskAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>Pins a task-scoped Attachment request to the task's actual Record, field and
    /// effective step field access (ADR-0059, T5 gate): the caller must see the task and hold
    /// read on the field under its role, and the step snapshot must not hide the field. The
    /// Attachment must belong to the task's Record; anything else is null (uniform 404).</summary>
    Task<TaskAttachmentPin?> ResolveTaskAttachmentAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, CancellationToken cancellationToken = default);

    /// <summary>The task-scoped Record and hidden-field pin for a search (no single Attachment):
    /// every hit is still re-authorized by AttachmentsModule, and a field the step hides is
    /// excluded. Null (a uniform empty/404) for anyone who may not see the task.</summary>
    Task<TaskAttachmentPin?> ResolveTaskScopeAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>T8: one server-authorized page image of the Signature Step's PDF, through the
    /// same task pin and Mayan proxy as a preview; never a Mayan URL.</summary>
    Task<SignaturePageResult> GetSignaturePageAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int pageNumber, CancellationToken cancellationToken = default,
        EmailApprovalBinding? expectedBinding = null);

    /// <summary>T8: the Signed Copy is reachable only after the task committed (never before),
    /// and only to a person who may open the task; bytes are hash-verified on read.</summary>
    Task<SignedCopyBytes> GetSignedCopyAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>Whether the caller is a Member holding the Escalation Application Role of an
    /// Escalated task (#447); such a holder may open and reassign that task without the
    /// 'reassign' permission.</summary>
    Task<bool> IsEscalationRoleHolderAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>The keys marked <c>hidden</c> on a step (#400), so the Receipt route can omit
    /// them from the frozen Submission snapshot after Records has authorized the caller.</summary>
    Task<IReadOnlySet<string>> StepHiddenFieldsAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>Completes the step: the task's <c>Completed</c> state, its resume request and
    /// the Business Record write commit in one PostgreSQL transaction (ADR-0013, ADR-0053).
    /// <paramref name="data"/> is validated against the pinned Form Version and the record's
    /// Data Model Version; a field that is not a bound component is refused (#176).</summary>
    /// <paramref name="comment"/> is the Outcome Comment for this outcome; it is trimmed,
    /// required when the step requires one for the outcome, and bounded to 2000 characters
    /// (#382).</summary>
    Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, string outcome, JsonElement? data = null,
        string? comment = null, CancellationToken cancellationToken = default,
        ApplicationTransaction? transaction = null, SignatureSubmission? signature = null,
        string? actorDisplayName = null, EmailApprovalDecision? emailApproval = null);

    /// <summary>T9: (re)issues the Email Approval token for the named assignee and queues the
    /// link-only email; any old active token and its sealed delivery are superseded. The raw
    /// token is never returned.</summary>
    Task<EmailApprovalIssueResult> IssueEmailApprovalAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>T9: the token binding is still the task's open assignment and exact source.</summary>
    Task<EmailApprovalSourceStatus> ValidateEmailApprovalAsync(Guid applicationId, Guid taskId,
        Guid approverId, int assignmentRevision, EmailApprovalBinding binding,
        CancellationToken cancellationToken = default);

    /// <summary>T23: Admin starts a two-party enrollment; the system sends a single-use setup
    /// link to the approver's directory email through the outbox and returns no secret/code.</summary>
    Task<AdminEnrollmentStarted> StartAdminTotpEnrollmentAsync(Guid applicationId, Guid userId,
        Guid adminId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null);

    /// <summary>T9: the completed task's receipt for the named approver (no document bytes).</summary>
    Task<EmailApprovalReceipt?> GetEmailApprovalReceiptAsync(Guid applicationId, Guid taskId,
        Guid approverId, CancellationToken cancellationToken = default);

    /// <summary>Looks up the task for a Business Record and activity inside the caller's Partner
    /// scope (#90), returning null when no visible task exists for that record.</summary>
    Task<StepTaskMatch?> FindStepTaskAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid recordId, string activityId,
        CancellationToken cancellationToken = default);

    /// <summary>Saves progress without completing: the record update and the task revision
    /// commit together and no resume request is written (#176).</summary>
    Task<HumanTaskActionResult> SaveTaskProgress(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, JsonElement data,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the Business Record belongs to a Workflow — any Human Task names it,
    /// open or completed. Such a record changes only through a step, never a direct write
    /// (#176).</summary>
    Task<bool> HasOpenTaskForRecordAsync(Guid applicationId, Guid recordId, Guid actorId,
        CancellationToken cancellationToken = default);

    /// <summary>The cross-Application Task Inbox (ADR-0012). On an Application host the
    /// caller passes that Application's id, so only its tasks are read (#177);
    /// <paramref name="state"/> is one of Pending, Queued, Claimed, Escalated.</summary>
    Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        Guid? applicationId = null, int take = 50, int skip = 0, string? state = null,
        CancellationToken cancellationToken = default);

    /// <summary>The Admin view of an Application's tasks (#177): the caller has already
    /// authorized it (platform Admin or the 'reassign' permission). It carries no Form,
    /// record or record data — only the assignment and state needed to find a leaver's work.</summary>
    Task<IReadOnlyList<HumanTaskInfo>> ListTasksAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid? assigneeId, string? state,
        IReadOnlyCollection<Guid>? taskIds = null, CancellationToken cancellationToken = default);

    /// <summary>The Reassign picker's data (#177): the task's Assignment Role and the holders
    /// of <paramref name="role"/> (or of the task's own role when null), excluding its current
    /// assignee, claimant and Distinct-Actor exclusions. Null when the task is not in
    /// <paramref name="applicationId"/>.</summary>
    Task<AssignableRoleHolders?> ListAssignableHoldersAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, string? role,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a claimed task to its queue on an Admin's behalf (#177); the history
    /// records the actor, the reason is audited by the caller.</summary>
    Task<HumanTaskActionResult> ForceReleaseTaskAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default);

    /// <summary>The Admin's instance list (#74), filtered by Release, step and state and paged
    /// by <paramref name="take"/><paramref name="skip"/>.</summary>
    Task<IReadOnlyList<WorkflowInstanceRow>> ListInstancesAsync(Guid applicationId, int? release,
        string? step, string? state, int take, int skip, CancellationToken cancellationToken = default);

    /// <summary>Records the step the instance waits on (#74), and on finish or cancel its
    /// end state. Cancelling also closes every open Human Task of the instance with one
    /// history event each (ADR-0054).</summary>
    Task MarkInstanceAsync(Guid applicationId, string instanceId, string? currentStep = null,
        string? state = null, Guid? cancelledBy = null, DateTimeOffset? finishedAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>Writes one Pending cancel request per running instance (#74); the worker
    /// claims it and performs the Elsa cancel. A finished instance reports
    /// <c>AlreadyFinished</c>, an unknown or other-Application id <c>NotFound</c>, and the
    /// batch continues.</summary>
    Task<IReadOnlyList<InstanceActionResult>> CancelInstancesAsync(Guid applicationId, Guid actorId,
        IReadOnlyList<string> instanceIds, string reason, CancellationToken cancellationToken = default);

    /// <summary>Starts one new run per source instance on the active Release (#74). The
    /// ledger makes a retried request return the same start ids and start nothing twice.</summary>
    Task<IReadOnlyList<InstanceActionResult>> RestartInstancesAsync(Guid applicationId, Guid actorId,
        IReadOnlyList<string> instanceIds, string reason, string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>Withdraws a record's run on the requester's own request (#74, ADR-0054); a
    /// caller who did not start it is refused, and the withdrawal is audited.</summary>
    Task<InstanceActionOutcome> WithdrawAsync(Guid applicationId, Guid actorId, string entity,
        Guid recordId, string reason, CancellationToken cancellationToken = default);
}

internal sealed partial class WorkflowsModule(Func<string> connectionString, IRecords? records = null,
    IApplications? applications = null, IAccess? access = null, Func<string?>? appConnectionString = null,
    IPartnerScope? partnerScope = null, TimeProvider? timeProvider = null, IOutbox? outbox = null,
    IAudit? audit = null, ISubmissions? submissions = null, Func<IAttachments?>? attachments = null,
    Func<ISignatures?>? signatures = null, EmailApprovals? emailApprovals = null,
    ApprovalEmailSender? approvalEmailSender = null, Func<string?>? approvalBaseUrl = null,
    Func<IUserPreferencesStore?>? preferences = null)
    : IWorkflows
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private string? resolved;

    public Task<Guid> Start(string definitionId, Guid actorId) => throw new NotImplementedException();

    public async Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole,
        string assignmentRule, string name, string workflowInstanceId, string activityId,
        string activityInstanceId, string formKey, int formVersion, Guid recordId,
        IReadOnlyCollection<string> allowedOutcomes, DateTimeOffset? dueAt = null,
        IReadOnlyList<int>? reminderOffsetsMinutes = null, int? escalationAfterMinutes = null,
        IReadOnlyCollection<string>? distinctFromActivityIds = null,
        string? escalationRole = null, bool isSubmissionPoint = false,
        IReadOnlyCollection<string>? commentRequiredOutcomes = null,
        IReadOnlyDictionary<string, string>? fieldAccess = null,
        CancellationToken cancellationToken = default,
        SignatureStepSnapshot? signature = null,
        EmailApprovalStepSnapshot? emailApproval = null)
    {
        assignmentRole = string.IsNullOrWhiteSpace(assignmentRole) ? null : assignmentRole;
        if ((assigneeId is null) == (assignmentRole is null))
            throw new ArgumentException("Exactly one Assignment target (user or Application Role) is required.");
        if (string.IsNullOrWhiteSpace(assignmentRule) || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(workflowInstanceId) || string.IsNullOrWhiteSpace(activityId))
            throw new ArgumentException("Assignment rule, name, Workflow Instance and Activity are required.");
        // #176: a step that offers no outcome, names no Form or no record fails closed.
        if (string.IsNullOrWhiteSpace(formKey))
            throw new ArgumentException("A Human Task step needs its Form key.", nameof(formKey));
        if (formVersion <= 0)
            throw new ArgumentException("A Human Task step needs a pinned Form Version.", nameof(formVersion));
        if (recordId == Guid.Empty)
            throw new ArgumentException("A Human Task step needs its Business Record.", nameof(recordId));
        var outcomes = (allowedOutcomes ?? [])
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome))
            .Select(outcome => outcome.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (outcomes.Length == 0)
            throw new ArgumentException("A Human Task step needs at least one allowed outcome.",
                nameof(allowedOutcomes));
        var commentRequired = (commentRequiredOutcomes ?? [])
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome))
            .Select(outcome => outcome.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var signatureSnapshot = signature is { Enabled: true }
            ? signature with
            {
                Field = signature.Field?.Trim(),
                Methods = signature.Methods.Where(SignatureMethods.IsValid).Distinct(StringComparer.Ordinal).ToArray(),
            }
            : SignatureStepSnapshot.Disabled;
        if (signatureSnapshot.Enabled && (string.IsNullOrWhiteSpace(signatureSnapshot.Field)
            || signatureSnapshot.Methods.Length == 0
            || !SignaturePlacements.IsValidMode(signatureSnapshot.PlacementMode)))
            throw new ArgumentException("A Signature Step needs a field, allowed methods and a placement mode.",
                nameof(signature));
        // ADR-0060: a Signature Step's Reject always requires an Outcome Comment.
        if (signatureSnapshot.Enabled)
            commentRequired = commentRequired
                .Append(HumanTaskOutcomes.Reject)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        // ADR-0061: Email Approval needs a named Assignment (never a Task Queue), the
        // Signature Step for Approve, and a token lifetime between 1 and 72 hours.
        var emailApprovalSnapshot = emailApproval is { Enabled: true }
            ? new EmailApprovalStepSnapshot(true, emailApproval.TokenHours)
            : EmailApprovalStepSnapshot.Disabled;
        if (emailApprovalSnapshot.Enabled)
        {
            if (assigneeId is null || assignmentRole is not null)
                throw new ArgumentException("Email Approval needs a named Assignment, not a Task Queue.",
                    nameof(emailApproval));
            if (!signatureSnapshot.Enabled)
                throw new ArgumentException("Email Approval needs the Signature Step for Approve.",
                    nameof(emailApproval));
            if (emailApprovalSnapshot.TokenHours is < EmailApprovalStepSnapshot.MinTokenHours
                or > EmailApprovalStepSnapshot.MaxTokenHours)
                throw new ArgumentException("Email Approval token lifetime must be 1 to 72 hours.",
                    nameof(emailApproval));
        }

        var distinctFrom = (distinctFromActivityIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        escalationRole = string.IsNullOrWhiteSpace(escalationRole) ? null : escalationRole.Trim();
        // ADR-0049: the rule must escalate, never strand the task in silence.
        if (distinctFrom.Length > 0 && escalationRole is null)
            throw new ArgumentException("A step with the Distinct-Actor Rule needs an escalation Application Role.",
                nameof(escalationRole));
        // #83: all three timer settings are off unless configured, and never half-configured.
        var reminderOffsets = (reminderOffsetsMinutes ?? []).Distinct().ToArray();
        if ((reminderOffsets.Length > 0 || escalationAfterMinutes is not null) && dueAt is null)
            throw new ArgumentException("Reminders and escalation need a Due Time.", nameof(dueAt));
        if (escalationAfterMinutes is <= 0)
            throw new ArgumentException("An escalation delay is positive minutes after the Due Time.",
                nameof(escalationAfterMinutes));
        if (escalationAfterMinutes is not null && escalationRole is null)
            throw new ArgumentException("An escalation needs an Escalation Application Role.",
                nameof(escalationRole));

        var owner = records is null
            ? null
            : await Records().GetPartnerOwnerAsync(applicationId, recordId, cancellationToken);
        // #82: the payload carries only these facts, never a record value (ADR-0037).
        var applicationName = outbox is null || applications is null
            ? ""
            : (await applications.GetAsync(applicationId, cancellationToken))?.Name ?? "";
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var taskId = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            // ADR-0048: only an open task opening looks; a task already assigned never moves.
            var delegation = assigneeId is null
                ? null
                : await ActiveDelegationAsync(conn, applicationId, assigneeId.Value, today, cancellationToken);
            var target = delegation?.DelegateId ?? assigneeId;
            var rule = delegation is null ? assignmentRule : "delegation";
            var onBehalfOf = delegation?.DelegatorId;
            var excluded = distinctFrom.Length == 0
                ? []
                : await ActorsOfEarlierStepsAsync(conn, applicationId, workflowInstanceId, distinctFrom,
                    cancellationToken);
            var state = target is not null
                ? (excluded.Contains(target.Value) ? "Escalated" : "Pending")
                : (excluded.Length > 0
                    && !await RoleHasKnownEligibleHolderAsync(conn, applicationId, assignmentRole!, excluded,
                        cancellationToken)
                    ? "Escalated"
                    : "Queued");

            await using var cmd = new NpgsqlCommand(
                """
                WITH upsert AS (
                    INSERT INTO workflows.human_tasks
                        (id, application_id, assignee_id, assignment_role, assignment_rule, name,
                         workflow_instance_id, activity_id, activity_instance_id, state,
                         excluded_actor_ids, escalation_role, form_key, form_version, record_id,
                         allowed_outcomes, partner_owner_id, on_behalf_of, due_at,
                         reminder_offsets_minutes, escalation_after_minutes, submission_point,
                         comment_required_outcomes, field_access, signature, email_approval)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18,
                            $19, $20, $21, $22, $23, $24, $25, $26)
                    ON CONFLICT (application_id, workflow_instance_id, activity_id)
                        WHERE state IN ('Pending', 'Queued', 'Claimed', 'Escalated')
                    DO UPDATE SET activity_instance_id = EXCLUDED.activity_instance_id,
                                  submission_point = EXCLUDED.submission_point
                    RETURNING application_id, id, (xmax = 0) AS inserted
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, to_assignee_id, to_role, to_rule)
                    SELECT application_id, id, 'created', $3, $4, $5 FROM upsert WHERE inserted
                    RETURNING 1
                ), delegated AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, from_assignee_id, to_assignee_id,
                         from_rule, to_rule)
                    SELECT application_id, id, 'delegated', $18::uuid, $3, 'user', 'delegation'
                    FROM upsert WHERE inserted AND $18::uuid IS NOT NULL
                    RETURNING 1
                ), escalated AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, to_role)
                    SELECT application_id, id, 'escalated', $12 FROM upsert
                    WHERE inserted AND $10 = 'Escalated'
                    RETURNING 1
                )
                SELECT id FROM upsert
                """, conn);
            cmd.Parameters.AddWithValue(Guid.NewGuid());
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(target is null ? DBNull.Value : target.Value);
            cmd.Parameters.AddWithValue(assignmentRole is null ? DBNull.Value : assignmentRole);
            cmd.Parameters.AddWithValue(rule);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(workflowInstanceId);
            cmd.Parameters.AddWithValue(activityId);
            cmd.Parameters.AddWithValue(activityInstanceId);
            cmd.Parameters.AddWithValue(state);
            cmd.Parameters.AddWithValue(excluded);
            cmd.Parameters.AddWithValue(escalationRole is null ? DBNull.Value : escalationRole);
            cmd.Parameters.AddWithValue(formKey.Trim());
            cmd.Parameters.AddWithValue(formVersion);
            cmd.Parameters.AddWithValue(recordId);
            cmd.Parameters.AddWithValue(outcomes);
            cmd.Parameters.AddWithValue(owner is { } partnerId ? partnerId : DBNull.Value);
            cmd.Parameters.AddWithValue(onBehalfOf is { } delegator ? delegator : DBNull.Value);
            cmd.Parameters.AddWithValue(dueAt is { } due ? due : DBNull.Value);
            cmd.Parameters.AddWithValue(reminderOffsets.Length == 0 ? DBNull.Value : reminderOffsets);
            cmd.Parameters.AddWithValue(escalationAfterMinutes is { } escalationDelay
                ? escalationDelay
                : DBNull.Value);
            cmd.Parameters.AddWithValue(isSubmissionPoint);
            cmd.Parameters.AddWithValue(commentRequired);
            cmd.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(fieldAccess ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>()),
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            });
            cmd.Parameters.Add(new NpgsqlParameter
            {
                Value = JsonSerializer.Serialize(signatureSnapshot, SignatureJson.Options),
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            });
            cmd.Parameters.Add(new NpgsqlParameter
            {
                Value = EmailApprovalJson.Serialize(emailApprovalSnapshot),
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            });
            var taskId = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            // #83: one timer per configured reminder and one for the escalation, in the same
            // transaction as the task. A replayed Activity inserts the same rows and no more.
            if (reminderOffsets.Length > 0)
                foreach (var offset in reminderOffsets)
                    await InsertTimerAsync(conn, applicationId, taskId, "reminder",
                        dueAt!.Value.AddMinutes(offset), cancellationToken);
            if (escalationAfterMinutes is { } escalation)
                await InsertTimerAsync(conn, applicationId, taskId, "escalation",
                    dueAt!.Value.AddMinutes(escalation), cancellationToken);
            if (outbox is not null)
            {
                var link = $"/tasks/{taskId}";
                // ADR-0048 / #84: the task belongs to the delegate when a delegation moved it.
                if (state == "Pending" && target is { } assigned)
                    await outbox.Enqueue(NotificationTemplates.TaskAssigned,
                        new { userId = assigned, applicationName, link, language = "en", escalated = false },
                        $"task:{taskId}:assigned");
                else if (state == "Queued" && assignmentRole is not null)
                    foreach (var holder in await RoleHolderIdsAsync(conn, applicationId, assignmentRole,
                                 excluded, cancellationToken))
                        // One dedup key per holder: a replayed Activity still notifies each once.
                        // A queued task is not readable until claimed, so its link opens My tasks.
                        await outbox.Enqueue(NotificationTemplates.TaskQueued,
                            new { userId = holder, applicationName, link = "/tasks", language = "en", escalated = false },
                            $"task:{taskId}:queued:{holder}");
            }
            return taskId;
        });
        // T9: the Email Approval link is issued after the task transaction commits (the source
        // read uses the committed Record/Attachment); an ineligible approver leaves the task
        // in the in-app inbox and never blocks creation.
        if (emailApprovalSnapshot.Enabled && taskId != Guid.Empty)
            await TryAutoIssueEmailApprovalAsync(applicationId, taskId, cancellationToken);
        return taskId;
    }

    public async Task<Guid> OpenUnresolvedTask(Guid applicationId, string escalationRole, string name,
        string workflowInstanceId, string activityId, string activityInstanceId,
        string assignmentRule = "requesters-manager", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(escalationRole) || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(workflowInstanceId) || string.IsNullOrWhiteSpace(activityId))
            throw new ArgumentException(
                "The escalation Application Role, name, Workflow Instance and Activity are required.");

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            // A task nobody can act on is never hidden: it sits in its Escalation Application
            // Role queue with no assignee, and its history says why. The row is replayed like
            // OpenTask's when the Activity runs again after a crash before Elsa's bookmark.
            await using var cmd = new NpgsqlCommand(
                """
                WITH upsert AS (
                    INSERT INTO workflows.human_tasks
                        (id, application_id, assignee_id, assignment_role, assignment_rule, name,
                         workflow_instance_id, activity_id, activity_instance_id, state, escalation_role)
                    VALUES ($1, $2, NULL, $3, $8, $4, $5, $6, $7, 'Escalated', $3)
                    ON CONFLICT (application_id, workflow_instance_id, activity_id)
                        WHERE state IN ('Pending', 'Queued', 'Claimed', 'Escalated')
                    DO UPDATE SET activity_instance_id = EXCLUDED.activity_instance_id
                    RETURNING application_id, id, (xmax = 0) AS inserted
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, to_role)
                    SELECT application_id, id, 'assignment_unresolved', $3 FROM upsert WHERE inserted
                    RETURNING 1
                )
                SELECT id FROM upsert
                """, conn);
            cmd.Parameters.AddWithValue(Guid.NewGuid());
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(escalationRole.Trim());
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(workflowInstanceId);
            cmd.Parameters.AddWithValue(activityId);
            cmd.Parameters.AddWithValue(activityInstanceId);
            cmd.Parameters.AddWithValue(string.IsNullOrWhiteSpace(assignmentRule)
                ? "requesters-manager" : assignmentRule.Trim());
            return (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });
    }

    public async Task<HumanTaskActionResult> ClaimTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using (var claim = new NpgsqlCommand(
                """
                WITH claimed AS (
                    UPDATE workflows.human_tasks task
                    SET state = 'Claimed', claimed_by = $2, claimed_at = now(), revision = revision + 1
                    WHERE task.application_id = $1 AND task.id = $3 AND task.revision = $4
                      AND task.state = 'Queued' AND task.assignment_role IS NOT NULL
                      AND NOT ($2 = ANY(task.excluded_actor_ids))
                      AND EXISTS (SELECT 1 FROM access.application_memberships m
                                  WHERE m.application_id = task.application_id AND m.user_id = $2)
                      AND EXISTS (SELECT 1 FROM access.role_grants g
                                  WHERE g.application_id = task.application_id
                                    AND g.role_name = task.assignment_role
                                    AND ((g.grantee_type = 'user' AND g.grantee = $2::text)
                                      OR (g.grantee_type = 'group' AND g.grantee = ANY($5))))
                    RETURNING task.application_id, task.id, task.revision
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id)
                    SELECT application_id, id, 'claimed', $2 FROM claimed
                    RETURNING 1
                )
                SELECT revision FROM claimed
                """, conn))
            {
                claim.Parameters.AddWithValue(applicationId);
                claim.Parameters.AddWithValue(actorId);
                claim.Parameters.AddWithValue(taskId);
                claim.Parameters.AddWithValue(revision);
                claim.Parameters.AddWithValue(groups.ToArray());
                var claimedRevision = await claim.ExecuteScalarAsync(cancellationToken);
                if (claimedRevision is int newRevision)
                    return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
            }

            return await ReadFailureAsync(conn, applicationId, taskId, actorId, groups, revision,
                TaskActionKind.Claim, cancellationToken);
        });
    }

    public async Task<HumanTaskActionResult> ReleaseTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, CancellationToken cancellationToken = default)
    {
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, [], cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using (var release = new NpgsqlCommand(
                """
                WITH released AS (
                    UPDATE workflows.human_tasks task
                    SET state = 'Queued', claimed_by = NULL, claimed_at = NULL, revision = revision + 1
                    WHERE task.application_id = $1 AND task.id = $2 AND task.claimed_by = $3
                      AND task.state = 'Claimed' AND task.revision = $4
                    RETURNING task.application_id, task.id, task.revision
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id)
                    SELECT application_id, id, 'released', $3 FROM released
                    RETURNING 1
                )
                SELECT revision FROM released
                """, conn))
            {
                release.Parameters.AddWithValue(applicationId);
                release.Parameters.AddWithValue(taskId);
                release.Parameters.AddWithValue(actorId);
                release.Parameters.AddWithValue(revision);
                if (await release.ExecuteScalarAsync(cancellationToken) is int newRevision)
                    return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
            }

            return await ReadFailureAsync(conn, applicationId, taskId, actorId, [], revision,
                TaskActionKind.Release, cancellationToken);
        });
    }

    public async Task<HumanTaskActionResult> ReassignTask(Guid applicationId, Guid taskId, Guid actorId,
        Guid? assigneeId, string? assignmentRole, string assignmentRule, int revision,
        CancellationToken cancellationToken = default)
    {
        assignmentRole = string.IsNullOrWhiteSpace(assignmentRole) ? null : assignmentRole;
        if ((assigneeId is null) == (assignmentRole is null))
            throw new ArgumentException("Exactly one Assignment target (user or Application Role) is required.");
        if (string.IsNullOrWhiteSpace(assignmentRule))
            throw new ArgumentException("The Assignment rule is required.", nameof(assignmentRule));

        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, [], cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            Guid? fromAssignee = null;
            string? fromRoleName = null, fromRule;
            string state;
            int currentRevision;
            Guid[] excluded;
            await using (var read = new NpgsqlCommand(
                """
                SELECT assignee_id, assignment_role, assignment_rule, state, revision, excluded_actor_ids
                FROM workflows.human_tasks
                WHERE application_id = $1 AND id = $2
                FOR UPDATE
                """, conn))
            {
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(taskId);
                await using var row = await read.ExecuteReaderAsync(cancellationToken);
                if (!await row.ReadAsync(cancellationToken))
                    return new HumanTaskActionResult(TaskActionStatus.NotFound, 0);
                fromAssignee = row.IsDBNull(0) ? null : row.GetGuid(0);
                fromRoleName = row.IsDBNull(1) ? null : row.GetString(1);
                fromRule = row.GetString(2);
                state = row.GetString(3);
                currentRevision = row.GetInt32(4);
                excluded = (Guid[])row.GetValue(5);
            }

            if (currentRevision != revision || state == "Completed")
                return new HumanTaskActionResult(TaskActionStatus.StaleRevision, currentRevision);

            // The rule still binds after an explicit reassignment: an excluded person must
            // not be handed a task they can never act on, and nor must a role whose only
            // known holders are excluded (ADR-0049).
            if (assigneeId is not null && excluded.Contains(assigneeId.Value))
                return new HumanTaskActionResult(TaskActionStatus.Invalid, currentRevision);
            if (assignmentRole is not null && excluded.Length > 0
                && !await RoleHasKnownEligibleHolderAsync(conn, applicationId, assignmentRole, excluded,
                    cancellationToken))
                return new HumanTaskActionResult(TaskActionStatus.Invalid, currentRevision);

            await using (var valid = new NpgsqlCommand(
                assigneeId is not null
                    ? "SELECT EXISTS (SELECT 1 FROM access.application_memberships WHERE application_id = $1 AND user_id = $2)"
                    : "SELECT EXISTS (SELECT 1 FROM access.application_roles WHERE application_id = $1 AND role_name = $2)",
                conn))
            {
                valid.Parameters.AddWithValue(applicationId);
                valid.Parameters.AddWithValue(assigneeId is null ? (object?)assignmentRole! : assigneeId.Value);
                if (await valid.ExecuteScalarAsync(cancellationToken) is not true)
                    return new HumanTaskActionResult(TaskActionStatus.Invalid, currentRevision);
            }

            var newRevision = currentRevision + 1;
            await using var update = new NpgsqlCommand(
                """
                WITH reassigned AS (
                    UPDATE workflows.human_tasks
                    SET assignee_id = $3, assignment_role = $4, assignment_rule = $5,
                        claimed_by = NULL, claimed_at = NULL, revision = revision + 1,
                        state = CASE WHEN $4::text IS NULL THEN 'Pending' ELSE 'Queued' END
                    WHERE application_id = $1 AND id = $2
                    RETURNING application_id, id
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id,
                         from_assignee_id, to_assignee_id, from_role, to_role, from_rule, to_rule)
                    SELECT application_id, id, 'reassigned', $6, $7, $3, $8, $4, $9, $5 FROM reassigned
                    RETURNING 1
                )
                SELECT id FROM reassigned
                """, conn);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(taskId);
            update.Parameters.AddWithValue(assigneeId is null ? DBNull.Value : assigneeId.Value);
            update.Parameters.AddWithValue(assignmentRole is null ? DBNull.Value : assignmentRole);
            update.Parameters.AddWithValue(assignmentRule);
            update.Parameters.AddWithValue(actorId);
            update.Parameters.AddWithValue(fromAssignee is null ? DBNull.Value : fromAssignee.Value);
            update.Parameters.AddWithValue(fromRoleName is null ? DBNull.Value : fromRoleName);
            update.Parameters.AddWithValue(fromRule);
            await update.ExecuteNonQueryAsync(cancellationToken);
            // T9/ADR-0061: reassignment invalidates the outstanding email token and tickets.
            await InvalidateEmailApprovalForTaskAsync(conn, null, applicationId, taskId, "reassigned",
                cancellationToken);
            return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
        });
    }

    public async Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, string outcome, JsonElement? data = null,
        string? comment = null, CancellationToken cancellationToken = default,
        ApplicationTransaction? transaction = null, SignatureSubmission? signature = null,
        string? actorDisplayName = null, EmailApprovalDecision? emailApproval = null)
    {
        if (string.IsNullOrWhiteSpace(outcome))
            throw new ArgumentException("A completion outcome is required.", nameof(outcome));
        var outcomeComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        groups ??= [];
        if (data is { ValueKind: not JsonValueKind.Object })
            return InvalidCompletion(revision, [new RecordError("$", "The step data is a JSON object.")]);

        // Authorize, check the revision and the outcome before any write, in the task's scope.
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        HumanTaskCompletion? failure = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false, cancellationToken);
            failure = row is null
                ? new HumanTaskCompletion(TaskCompletionStatus.NotFound, 0)
                : await CheckCompletionAsync(conn, row, actorId, revision, outcome, outcomeComment,
                    cancellationToken);
            return 0;
        });
        if (failure is not null || row is null)
        {
            // A replay returns the Receipt already stored for this task; it never freezes
            // a second Submission (#80).
            if (failure is { Status: TaskCompletionStatus.Completed } && row is { SubmissionPoint: true })
                failure = failure with
                {
                    Receipt = await Submissions().GetByTaskAsync(applicationId, taskId, cancellationToken),
                };
            return failure!;
        }

        // ADR-0060: a Signature Step produces the Signed Copy (a new private Mayan document;
        // the original is never edited) before the completion transaction, and the completion
        // rechecks the source binding under the locked task row before committing.
        PreparedSignature? prepared = null;
        if (row.Signature.Enabled && SignsOn(row.Signature, outcome))
        {
            var prep = await PrepareSignatureAsync(applicationId, actorId, groups, row, outcome, data,
                signature, actorDisplayName, cancellationToken);
            if (prep.Failure is not null) return prep.Failure;
            prepared = prep.Prepared;
        }

        // No data: the task, its outbox row and its history commit in one statement. A
        // Submission Point needs the shared transaction to freeze its Submission with them.
        if (data is null)
        {
            if (row.SubmissionPoint || prepared is not null || emailApproval is not null)
                return await CompleteLockedAsync(applicationId, actorId, groups, partner, taskId,
                    revision, outcome, updateRecord: null, comment: outcomeComment, cancellationToken,
                    transaction, prepared, actorDisplayName, emailApproval);
            string? committed;
            if (transaction is not null)
            {
                transaction.SetRole("egx_workflows");
                committed = await CompleteRowAsync(transaction.Connection, transaction.Transaction, applicationId,
                    taskId, actorId, revision, outcome, outcomeComment, cancellationToken);
            }
            else
            {
                committed = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
                    conn => CompleteRowAsync(conn, null, applicationId, taskId, actorId, revision, outcome,
                        outcomeComment, cancellationToken));
            }
            return committed is not null
                ? new HumanTaskCompletion(TaskCompletionStatus.Completed, revision + 1, outcome)
                : new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, row.Revision);
        }

        // #176: only a bound component of the pinned Form Version may be submitted, and the
        // record write, the completion and the resume commit together (ADR-0013, ADR-0053).
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null)
            return InvalidCompletion(row.Revision, [new RecordError("$", "The step Form Version is missing from its Release.")]);
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null)
            return InvalidCompletion(row.Revision, [new RecordError("$", "The step Form is not bound to an Entity.")]);
        if (FirstFieldNotOnForm(data.Value, binding, form.Content) is { } offForm)
            return new HumanTaskCompletion(TaskCompletionStatus.FieldNotOnForm, row.Revision,
                Field: offForm,
                FieldErrors: new Dictionary<string, string[]> { [offForm] = ["field_not_on_step_form"] });
        var current = await Records().GetAsync(applicationId, actorId, groups, binding.Entity, row.RecordId!.Value,
            cancellationToken);
        if (current.Outcome != RecordOutcome.Ok || current.Record is null)
            return InvalidCompletion(row.Revision, [new RecordError("$", "The step's Business Record is not readable.")]);
        var record = current.Record;
        if (await FirstFieldNotWritableAsync(applicationId, actorId, groups, data.Value, binding, row,
                form.Content, record.Data, cancellationToken) is { } notWritable)
            return new HumanTaskCompletion(TaskCompletionStatus.FieldNotWritable, row.Revision,
                Field: notWritable,
                FieldErrors: new Dictionary<string, string[]> { [notWritable] = ["field_not_writable_on_step"] });
        return await CompleteLockedAsync(applicationId, actorId, groups, partner, taskId, revision, outcome,
            async (tx, locked) =>
            {
                var written = await Records().UpdateAsync(applicationId, actorId, groups, binding.Entity, record.Id,
                    record.Revision, data.Value.GetRawText(), record.DataModelVersion, form.Content, tx,
                    cancellationToken);
                return written.Outcome == RecordOutcome.Ok ? null : MapRecordFailure(written, locked.Revision);
            },
            comment: outcomeComment, cancellationToken, transaction, prepared, actorDisplayName, emailApproval);
    }

    // Locks the task row, runs an optional record write, records completion + outbox and freezes
    // any Submission Point in a single transaction (#80, #90, #176, ADR-0053).
    private async Task<HumanTaskCompletion> CompleteLockedAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, PartnerScope partner, Guid taskId, int revision, string outcome,
        Func<ApplicationTransaction, StepRow, Task<HumanTaskCompletion?>>? updateRecord,
        string? comment, CancellationToken cancellationToken, ApplicationTransaction? transaction,
        PreparedSignature? prepared = null, string? actorDisplayName = null,
        EmailApprovalDecision? emailApproval = null)
    {
        var ownsTx = transaction is null;
        var tx = transaction ?? await ApplicationScope.BeginAsync(AppConnectionString(), "egx_workflows",
            applicationId, actorId, partner, cancellationToken, groups);
        try
        {
            if (!ownsTx)
                tx.SetRole("egx_workflows");
            var locked = await ReadStepAsync(tx.Connection, tx.Transaction, applicationId, taskId, actorId, groups,
                true, cancellationToken);
            var recheck = locked is null
                ? new HumanTaskCompletion(TaskCompletionStatus.NotFound, 0)
                : await CheckCompletionAsync(tx.Connection, locked, actorId, revision, outcome, comment,
                    cancellationToken, recordRefusal: false);
            if (recheck is not null)
            {
                if (ownsTx)
                    await tx.Transaction.RollbackAsync(cancellationToken);
                if (recheck.Status == TaskCompletionStatus.Excluded)
                    await RecordRefusalOutsideAsync(applicationId, taskId, actorId, cancellationToken);
                if (recheck.Status == TaskCompletionStatus.Completed && locked is { SubmissionPoint: true })
                    recheck = recheck with
                    {
                        Receipt = await Submissions().GetByTaskAsync(applicationId, taskId, cancellationToken),
                    };
                return recheck;
            }

            if (prepared is not null && !await SignatureSourceMatchesAsync(applicationId, actorId, groups,
                    locked!, prepared, cancellationToken))
            {
                if (ownsTx)
                    await tx.Transaction.RollbackAsync(cancellationToken);
                await AuditRefusalAsync(applicationId, taskId, actorId, outcome, "signature_source_changed",
                    prepared.AttachmentId, locked!.Signature.Field, cancellationToken);
                return new HumanTaskCompletion(TaskCompletionStatus.SignatureRefused, locked!.Revision,
                    outcome, Error: "signature_source_changed");
            }

            if (updateRecord is not null && await updateRecord(tx, locked!) is { } recordFailure)
            {
                if (ownsTx)
                    await tx.Transaction.RollbackAsync(cancellationToken);
                return recordFailure;
            }

            tx.SetRole("egx_workflows");
            // T9: consume the Email Approval token/ticket in the same transaction as the outcome
            // and resume outbox, after rechecking the token's immutable source and ticket
            // lineage under the decision lock; a refusal rolls everything back. An in-app
            // completion invalidates any outstanding email token/ticket for this task instead.
            if (emailApproval is not null)
            {
                if (emailApproval.ApproverId != actorId
                    || emailApproval.AssignmentRevision != revision
                    || !await EmailApprovalSourceMatchesAsync(applicationId, actorId, groups, locked!,
                        emailApproval, tx, cancellationToken)
                    || !await ConsumeEmailApprovalAsync(tx.Connection, tx.Transaction, applicationId, taskId,
                        actorId, revision, outcome, emailApproval, cancellationToken))
                {
                    if (ownsTx) await tx.Transaction.RollbackAsync(cancellationToken);
                    return new HumanTaskCompletion(TaskCompletionStatus.EmailApprovalRefused,
                        locked!.Revision, outcome, Error: "invalid_link");
                }
            }
            else if (locked!.EmailApproval.Enabled)
            {
                await InvalidateEmailApprovalForTaskAsync(tx.Connection, tx.Transaction, applicationId, taskId,
                    "task_completed", cancellationToken);
            }
            var inserted = await CompleteRowAsync(tx.Connection, tx.Transaction, applicationId, taskId, actorId,
                revision, outcome, comment, cancellationToken);
            if (inserted is null)
            {
                if (ownsTx)
                    await tx.Transaction.RollbackAsync(cancellationToken);
                return new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, locked!.Revision);
            }
            SubmissionReceipt? receipt = null;
            if (locked!.SubmissionPoint)
            {
                try
                {
                    receipt = await Submissions().FreezeAsync(tx, applicationId, actorId, taskId, cancellationToken);
                }
                catch (InvalidSubmissionAttachmentException error)
                {
                    if (ownsTx)
                        await tx.Transaction.RollbackAsync(cancellationToken);
                    return InvalidCompletion(locked.Revision, [new RecordError(error.Field, "invalid_attachment")]);
                }
            }
            if (emailApproval is not null)
            {
                var emailAudit = audit ?? throw new InvalidOperationException(
                    "The Audit module is required to append an Email Approval decision (ADR-0061).");
                var details = new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["humanTaskId"] = taskId.ToString(),
                    ["assignmentRevision"] = revision.ToString(),
                    ["actor"] = actorId.ToString(),
                    ["channel"] = "email",
                    ["outcome"] = outcome,
                    ["decision"] = string.Equals(outcome, HumanTaskOutcomes.Reject,
                        StringComparison.OrdinalIgnoreCase) ? "reject" : "approve",
                    ["ticketId"] = emailApproval.TicketId.ToString(),
                    ["time"] = clock.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                };
                if (prepared is { } emailPrepared)
                {
                    details["attachmentId"] = emailPrepared.AttachmentId.ToString();
                    details["method"] = emailPrepared.Result.Method;
                    details["originalSha256"] = emailPrepared.Result.OriginalSha256;
                    details["signedSha256"] = emailPrepared.Result.SignedSha256;
                    details["signedDocumentId"] = emailPrepared.Result.SignedDocumentId?.ToString();
                    details["signedFileId"] = emailPrepared.Result.SignedFileId?.ToString();
                }
                if (string.Equals(outcome, HumanTaskOutcomes.Reject, StringComparison.OrdinalIgnoreCase))
                    details["commentRef"] = $"human_task:{taskId}:comment";
                await emailAudit.RecordAsync(tx.Connection, tx.Transaction,
                    new AuditEvent("email_approval.completed", actorId.ToString(), details), cancellationToken);
            }
            if (prepared is not null)
            {
                // ADR-0060: the Signature Record is the appended audit event and the final
                // statement before commit; a failed append rolls the outcome and resume back.
                var result = prepared.Result;
                var auditDetails = new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["humanTaskId"] = taskId.ToString(),
                    ["assignmentRevision"] = revision.ToString(),
                    ["actor"] = actorId.ToString(),
                    ["actorName"] = actorDisplayName ?? result.ActorName ?? "",
                    ["channel"] = emailApproval is not null ? "email" : "in-app",
                    ["method"] = result.Method,
                    ["outcome"] = outcome,
                    ["recordId"] = locked.RecordId?.ToString(),
                    ["field"] = locked.Signature.Field,
                    ["attachmentId"] = prepared.AttachmentId.ToString(),
                    ["originalDocumentId"] = result.OriginalDocumentId?.ToString(),
                    ["originalFileId"] = result.OriginalFileId?.ToString(),
                    ["originalSha256"] = result.OriginalSha256,
                    ["signedDocumentId"] = result.SignedDocumentId?.ToString(),
                    ["signedFileId"] = result.SignedFileId?.ToString(),
                    ["signedSha256"] = result.SignedSha256,
                    ["placementMode"] = result.Placement?.Mode,
                    ["placementPage"] = result.Placement?.Page.ToString(),
                    ["placementX"] = result.Placement?.CentreX.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    ["placementY"] = result.Placement?.CentreY.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    ["time"] = clock.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                };
                var signaturesAudit = audit ?? throw new InvalidOperationException(
                    "The Audit module is required to append a Signature Record (ADR-0060).");
                await signaturesAudit.RecordAsync(tx.Connection, tx.Transaction,
                    new AuditEvent("signature.recorded", actorId.ToString(), auditDetails), cancellationToken);
            }
            if (ownsTx)
                await tx.Transaction.CommitAsync(cancellationToken);
            return new HumanTaskCompletion(TaskCompletionStatus.Completed, revision + 1, outcome, Receipt: receipt);
        }
        finally
        {
            if (ownsTx)
                await tx.DisposeAsync();
        }
    }

    public async Task<StepTaskMatch?> FindStepTaskAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid recordId, string activityId,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, revision, activity_id, allowed_outcomes,
                       state IN ('Pending', 'Queued', 'Claimed', 'Escalated') AS is_open,
                       record_id
                FROM workflows.human_tasks
                WHERE application_id = $1 AND record_id = $2
                ORDER BY (state IN ('Pending', 'Queued', 'Claimed', 'Escalated')) DESC,
                         (activity_id = $3) DESC,
                         revision DESC,
                         id DESC
                LIMIT 1
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(recordId);
            cmd.Parameters.AddWithValue(activityId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;
            var taskActivity = reader.GetString(2);
            var isOpen = reader.GetBoolean(4);
            return new StepTaskMatch(
                reader.GetGuid(0),
                reader.GetInt32(1),
                taskActivity,
                (string[])reader.GetValue(3),
                isOpen,
                string.Equals(taskActivity, activityId, StringComparison.Ordinal),
                reader.IsDBNull(5) ? null : reader.GetGuid(5));
        });
    }

    public async Task<HumanTaskStep?> GetTaskAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        var processing = false;
        HumanTaskPreviousCompletion? previous = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false, cancellationToken);
            if (row is not null)
            {
                // #177: the Runtime shows "Completed, processing" until the Worker delivered
                // the resume request (Pending, Claimed or Incident are all still processing).
                await using var outbox = new NpgsqlCommand(
                    """
                    SELECT EXISTS (SELECT 1 FROM workflows.resume_outbox
                                   WHERE application_id = $1 AND human_task_id = $2 AND state <> 'Delivered')
                    """, conn);
                outbox.Parameters.AddWithValue(applicationId);
                outbox.Parameters.AddWithValue(taskId);
                processing = (bool)(await outbox.ExecuteScalarAsync(cancellationToken))!;

                // #382: the completion closest before this task's creation in the same
                // Workflow Instance, so a Returned task shows why it came back.
                await using var prior = new NpgsqlCommand(
                    """
                    WITH current AS (
                        SELECT workflow_instance_id,
                               (SELECT min(c.seq) FROM workflows.human_task_events c
                                WHERE c.application_id = $1 AND c.human_task_id = $2
                                  AND c.event = 'created') AS created_seq
                        FROM workflows.human_tasks
                        WHERE application_id = $1 AND id = $2
                    )
                    SELECT e.outcome, e.comment
                    FROM workflows.human_task_events e
                    JOIN workflows.human_tasks t
                      ON t.application_id = e.application_id AND t.id = e.human_task_id
                    CROSS JOIN current
                    WHERE e.application_id = $1
                      AND t.workflow_instance_id = current.workflow_instance_id
                      AND t.id <> $2
                      AND e.outcome IS NOT NULL
                      AND (current.created_seq IS NULL OR e.seq < current.created_seq)
                    ORDER BY e.seq DESC
                    LIMIT 1
                    """, conn);
                prior.Parameters.AddWithValue(applicationId);
                prior.Parameters.AddWithValue(taskId);
                await using var reader = await prior.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                    previous = new HumanTaskPreviousCompletion(reader.GetString(0),
                        reader.IsDBNull(1) ? null : reader.GetString(1));
            }
            return 0;
        });
        // The assignee, the claimant or the holder of an Escalated task's Escalation
        // Application Role (#447): anyone else gets the same 404 as an unknown task.
        if (row is null || !row.Member
            || (row.AssigneeId != actorId && row.ClaimedBy != actorId
                && !(row.State == "Escalated" && row.EscalationRoleHolder)))
            return null;
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null)
            return null;
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null || row.RecordId is null)
            return null;
        var read = await Records().GetAsync(applicationId, actorId, groups, binding.Entity, row.RecordId.Value,
            cancellationToken);
        if (read.Outcome != RecordOutcome.Ok || read.Record is null)
            return null;

        var fieldPaths = FormioSchema.FieldPaths(form.Content);
        var hidden = fieldPaths
            .Where(field => row.FieldAccess.GetValueOrDefault(field.Path) == StepFieldAccess.Hidden)
            .Select(field => field.Path)
            .ToHashSet(StringComparer.Ordinal);
        FormioSchema.RemoveHiddenFields(read.Record.Data, hidden);

        var writable = new List<string>();
        var gridWritable = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var field in fieldPaths)
        {
            if (field.Parent is { } parent)
            {
                if (!gridWritable.TryGetValue(parent, out var parentWritable) || !parentWritable)
                    continue;
                var childResource = $"{binding.Entity}.{field.Path}";
                var childRead = await Access().CanAsync(applicationId, actorId, groups, "read", childResource, cancellationToken);
                var childWrite = await Access().CanAsync(applicationId, actorId, groups, "write", childResource, cancellationToken);
                if (StepFieldAccess.Effective(childRead, childWrite, row.FieldAccess.GetValueOrDefault(field.Path)).Write)
                    writable.Add(field.Path);
                continue;
            }
            var resource = $"{binding.Entity}.{field.Path}";
            var roleRead = await Access().CanAsync(applicationId, actorId, groups, "read", resource, cancellationToken);
            var roleWrite = await Access().CanAsync(applicationId, actorId, groups, "write", resource, cancellationToken);
            var effective = StepFieldAccess.Effective(roleRead, roleWrite, row.FieldAccess.GetValueOrDefault(field.Path));
            if (field.Type == "datagrid")
                gridWritable[field.Path] = effective.Write;
            if (effective.Write)
                writable.Add(field.Path);
        }
        var facts = row.State == "Completed" && row.CompletedBy is { } completedBy
            && row.CompletedAt is { } completedAt && row.Outcome is { } completedOutcome
            ? new HumanTaskCompletedFacts(completedBy, completedOutcome, completedAt)
            : null;
        var signatureState = row.Signature.Enabled
            ? await SignatureStateAsync(applicationId, actorId, groups, row, binding.Entity, hidden,
                read.Record.Data, cancellationToken)
            : null;
        return new HumanTaskStep(
            new HumanTaskStepInfo(row.Id, row.ApplicationId, row.Name, row.Revision, row.State,
                row.AssignmentRule, row.AssigneeId, row.AssignmentRole, row.ClaimedBy, row.FormKey!,
                row.FormVersion!.Value, row.RecordId.Value, row.AllowedOutcomes, row.CommentRequiredOutcomes,
                row.Signature.Enabled ? row.Signature : null,
                row.EmailApproval.Enabled ? row.EmailApproval : null),
            FormioSchema.WithoutFields(form.Content, hidden), read.Record, binding.Entity, writable, facts,
            processing, previous, signatureState);
    }

    public async Task<TaskAttachmentPin?> ResolveTaskAttachmentAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        var scope = await ResolveTaskPinAsync(applicationId, taskId, actorId, groups, cancellationToken);
        if (scope is null) return null;
        var identity = await Attachments().TaskIdentityAsync(applicationId, attachmentId, cancellationToken);
        if (identity is not { } id || id.RecordId != scope.Value.RecordId) return null;
        if (scope.Value.HiddenFields.Contains(id.Field)) return null;
        if (!await Access().CanAsync(applicationId, actorId, groups, "read",
                $"{scope.Value.Entity}.{id.Field}", cancellationToken))
            return null;
        return new TaskAttachmentPin(scope.Value.RecordId, id.Field, scope.Value.HiddenFields);
    }

    public async Task<TaskAttachmentPin?> ResolveTaskScopeAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        var scope = await ResolveTaskPinAsync(applicationId, taskId, actorId, groups, cancellationToken);
        return scope is null ? null
            : new TaskAttachmentPin(scope.Value.RecordId, null, scope.Value.HiddenFields);
    }

    private async Task<(Guid RecordId, string Entity, IReadOnlySet<string> HiddenFields)?> ResolveTaskPinAsync(
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false,
                cancellationToken);
            return 0;
        });
        if (row is null || !row.Member
            || (row.AssigneeId != actorId && row.ClaimedBy != actorId
                && !(row.State == "Escalated" && row.EscalationRoleHolder)))
            return null;
        if (row.RecordId is not { } recordId) return null;
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null) return null;
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null) return null;
        var hidden = row.FieldAccess
            .Where(entry => entry.Value == StepFieldAccess.Hidden)
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);
        return (recordId, binding.Entity, hidden);
    }

    public async Task<bool> IsEscalationRoleHolderAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM workflows.human_tasks task
                    WHERE task.application_id = $1 AND task.id = $2
                      AND task.state = 'Escalated' AND task.escalation_role IS NOT NULL
                      AND EXISTS (SELECT 1 FROM access.application_memberships m
                                  WHERE m.application_id = task.application_id AND m.user_id = $3)
                      AND EXISTS (SELECT 1 FROM access.role_grants g
                                  WHERE g.application_id = task.application_id
                                    AND g.role_name = task.escalation_role
                                    AND ((g.grantee_type = 'user' AND g.grantee = $3::text)
                                      OR (g.grantee_type = 'group' AND g.grantee = ANY($4)))))
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(taskId);
            cmd.Parameters.AddWithValue(actorId);
            cmd.Parameters.AddWithValue(groups.ToArray());
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });
    }

    public async Task<IReadOnlySet<string>> StepHiddenFieldsAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT field_access::text FROM workflows.human_tasks WHERE application_id = $1 AND id = $2",
                    conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(taskId);
                var json = await cmd.ExecuteScalarAsync(cancellationToken) as string;
                return (IReadOnlySet<string>)(json is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(json)!
                        .Where(entry => entry.Value == StepFieldAccess.Hidden)
                        .Select(entry => entry.Key)
                        .ToHashSet(StringComparer.Ordinal));
            });

    public async Task<HumanTaskActionResult> SaveTaskProgress(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, JsonElement data,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        if (data.ValueKind != JsonValueKind.Object)
            return new HumanTaskActionResult(TaskActionStatus.Invalid, revision,
                Errors: [new RecordError("$", "The step data is a JSON object.")]);

        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        HumanTaskActionResult? failure = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false, cancellationToken);
            failure = row is null
                ? new HumanTaskActionResult(TaskActionStatus.NotFound, 0)
                : await CheckActionAsync(conn, row, actorId, revision, cancellationToken);
            return 0;
        });
        if (failure is not null || row is null)
            return failure!;

        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null)
            return new HumanTaskActionResult(TaskActionStatus.Invalid, row.Revision,
                Errors: [new RecordError("$", "The step Form Version is missing from its Release.")]);
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null)
            return new HumanTaskActionResult(TaskActionStatus.Invalid, row.Revision,
                Errors: [new RecordError("$", "The step Form is not bound to an Entity.")]);
        if (FirstFieldNotOnForm(data, binding, form.Content) is { } offForm)
            return new HumanTaskActionResult(TaskActionStatus.FieldNotOnForm, row.Revision,
                Field: offForm);
        var current = await Records().GetAsync(applicationId, actorId, groups, binding.Entity, row.RecordId!.Value,
            cancellationToken);
        if (current.Outcome != RecordOutcome.Ok || current.Record is null)
            return new HumanTaskActionResult(TaskActionStatus.Invalid, row.Revision,
                Errors: [new RecordError("$", "The step's Business Record is not readable.")]);
        var record = current.Record;
        if (await FirstFieldNotWritableAsync(applicationId, actorId, groups, data, binding, row,
                form.Content, record.Data, cancellationToken) is { } notWritable)
            return new HumanTaskActionResult(TaskActionStatus.FieldNotWritable, row.Revision, Field: notWritable);

        await using var tx = await ApplicationScope.BeginAsync(AppConnectionString(), "egx_workflows",
            applicationId, actorId, partner, cancellationToken, groups);
        var locked = await ReadStepAsync(tx.Connection, tx.Transaction, applicationId, taskId, actorId, groups,
            true, cancellationToken);
        var recheck = locked is null
            ? new HumanTaskActionResult(TaskActionStatus.NotFound, 0)
            : await CheckActionAsync(tx.Connection, locked, actorId, revision, cancellationToken,
                recordRefusal: false);
        if (recheck is not null)
        {
            await tx.Transaction.RollbackAsync(cancellationToken);
            if (recheck.Status == TaskActionStatus.Excluded)
                await RecordRefusalOutsideAsync(applicationId, taskId, actorId, cancellationToken);
            return recheck;
        }

        var written = await Records().UpdateAsync(applicationId, actorId, groups, binding.Entity, record.Id,
            record.Revision, data.GetRawText(), record.DataModelVersion, form.Content, tx, cancellationToken);
        if (written.Outcome != RecordOutcome.Ok)
        {
            await tx.Transaction.RollbackAsync(cancellationToken);
            return MapRecordFailure(written, locked!.Revision) switch
            {
                { Status: TaskCompletionStatus.Denied } => new(TaskActionStatus.Denied, locked!.Revision),
                { Status: TaskCompletionStatus.RecordConflict } =>
                    new(TaskActionStatus.RecordConflict, locked!.Revision),
                var other => new(TaskActionStatus.Invalid, locked!.Revision, Errors: other.Errors),
            };
        }

        tx.SetRole("egx_workflows");
        await using var progress = new NpgsqlCommand(
            """
            UPDATE workflows.human_tasks SET revision = revision + 1
            WHERE application_id = $1 AND id = $2 AND revision = $3
            RETURNING revision
            """, tx.Connection, tx.Transaction);
        progress.Parameters.AddWithValue(applicationId);
        progress.Parameters.AddWithValue(taskId);
        progress.Parameters.AddWithValue(revision);
        if (await progress.ExecuteScalarAsync(cancellationToken) is not int newRevision)
        {
            await tx.Transaction.RollbackAsync(cancellationToken);
            return new HumanTaskActionResult(TaskActionStatus.StaleRevision, locked!.Revision);
        }
        await tx.Transaction.CommitAsync(cancellationToken);
        return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision, State: locked!.State);
    }

    public Task<bool> HasOpenTaskForRecordAsync(Guid applicationId, Guid recordId, Guid actorId,
        CancellationToken cancellationToken = default) =>
        // The record belongs to a Workflow for everyone, not only its task holders: a direct
        // write is refused while the instance runs and after it ends (#176). actorId is part
        // of the call's context (Step Endpoints, #90) but does not narrow the check.
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (SELECT 1 FROM workflows.human_tasks
                               WHERE application_id = $1 AND record_id = $2)
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(recordId);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });

    private static async Task<HumanTaskCompletion?> CheckCompletionAsync(NpgsqlConnection conn, StepRow row,
        Guid actorId, int revision, string outcome, string? comment, CancellationToken cancellationToken,
        bool recordRefusal = true)
    {
        if (!row.Member)
            return new HumanTaskCompletion(TaskCompletionStatus.Denied, row.Revision);
        if (row.Revision != revision)
            return new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, row.Revision);
        if (row.State == "Completed")
            return row.CompletedBy == actorId
                ? new HumanTaskCompletion(TaskCompletionStatus.Completed, row.Revision, row.Outcome)
                : new HumanTaskCompletion(TaskCompletionStatus.Denied, row.Revision);
        if (IsExcludedActor(row.Excluded, actorId, row.AssigneeId, row.ClaimedBy, row.RoleHolder))
        {
            if (recordRefusal)
                await RecordRefusalAsync(conn, row.ApplicationId, row.Id, actorId, cancellationToken);
            return new HumanTaskCompletion(TaskCompletionStatus.Excluded, row.Revision);
        }
        if (!Eligible(row, actorId))
            return new HumanTaskCompletion(TaskCompletionStatus.Denied, row.Revision);
        if (!row.AllowedOutcomes.Contains(outcome, StringComparer.Ordinal))
            return new HumanTaskCompletion(TaskCompletionStatus.OutcomeNotAllowed, row.Revision, outcome,
                AllowedOutcomes: row.AllowedOutcomes);
        // #382: the Outcome Comment rule is enforced server-side before any write; a
        // Signature Step's Reject always needs one (ADR-0060).
        if ((row.CommentRequiredOutcomes.Contains(outcome, StringComparer.Ordinal)
                || (row.Signature.Enabled && outcome == HumanTaskOutcomes.Reject)) && comment is null)
            return new HumanTaskCompletion(TaskCompletionStatus.CommentRequired, row.Revision, outcome);
        if (comment is not null && comment.EnumerateRunes().Count() > 2000)
            return new HumanTaskCompletion(TaskCompletionStatus.CommentTooLong, row.Revision, outcome);
        return null;
    }

    private static async Task<HumanTaskActionResult?> CheckActionAsync(NpgsqlConnection conn, StepRow row,
        Guid actorId, int revision, CancellationToken cancellationToken, bool recordRefusal = true)
    {
        if (!row.Member)
            return new HumanTaskActionResult(TaskActionStatus.Denied, row.Revision);
        if (row.Revision != revision)
            return new HumanTaskActionResult(TaskActionStatus.StaleRevision, row.Revision);
        if (row.State == "Completed")
            return new HumanTaskActionResult(TaskActionStatus.Denied, row.Revision);
        if (IsExcludedActor(row.Excluded, actorId, row.AssigneeId, row.ClaimedBy, row.RoleHolder))
        {
            if (recordRefusal)
                await RecordRefusalAsync(conn, row.ApplicationId, row.Id, actorId, cancellationToken);
            return new HumanTaskActionResult(TaskActionStatus.Excluded, row.Revision);
        }
        return Eligible(row, actorId) ? null : new HumanTaskActionResult(TaskActionStatus.Denied, row.Revision);
    }

    private static bool Eligible(StepRow row, Guid actorId) => row.AssignmentRole is null
        ? row.AssigneeId == actorId && row.State == "Pending"
        : row.ClaimedBy == actorId && row.State == "Claimed";

    // The exact Form Version the task stored at creation (#176): never the active Release or
    // a newer Version, so a running instance keeps its schema (ADR-0006).
    private async Task<ActiveDefinition?> PinnedFormAsync(Guid applicationId, StepRow row,
        CancellationToken cancellationToken)
    {
        if (row.FormKey is null || row.FormVersion is null)
            return null;
        var definition = await Applications().GetDefinitionVersionAsync(applicationId,
            DefinitionKind.Form, row.FormKey, row.FormVersion.Value, cancellationToken);
        return definition is { } pinned && pinned.Kind == DefinitionKind.Form ? pinned : null;
    }

    // Form.io puts a Form button's value in the submission data ("submit": true), and the
    // Studio's builder saves a submit button. A button is not an input, so it is not a field
    // the step Form lacks (#178); Records drops the value before storing.
    private static string? FirstFieldNotOnForm(JsonElement data, FormBinding binding, string formContent)
    {
        var bound = binding.Keys.ToHashSet(StringComparer.Ordinal);
        var buttons = FormioSchema.ButtonKeys(formContent).ToHashSet(StringComparer.Ordinal);
        var fields = FormioSchema.FieldPaths(formContent);
        var grids = fields.Where(field => field.Type == "datagrid" && field.Parent is null)
            .Select(field => field.Path)
            .ToHashSet(StringComparer.Ordinal);
        var children = fields.Where(field => field.Parent is not null)
            .Select(field => field.Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (!bound.Contains(property.Name) && !buttons.Contains(property.Name))
                return property.Name;
            if (!grids.Contains(property.Name) || property.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var row in property.Value.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var cell in row.EnumerateObject())
                {
                    if (cell.Name == "_rowId")
                        continue;
                    var path = $"{property.Name}.{cell.Name}";
                    if (!children.Contains(path))
                        return path;
                }
            }
        }
        return null;
    }

    // Step Field Access (#400, #378): a submitted field must be Write for this actor at this
    // step. A grid child is writable only when its list is writable; a cell compared with the
    // stored row by _rowId that is unchanged is not a write. Records still re-checks role
    // grants inside the write transaction.
    private async Task<string?> FirstFieldNotWritableAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, JsonElement data, FormBinding binding, StepRow row,
        string formContent, JsonObject storedData, CancellationToken cancellationToken)
    {
        var buttons = FormioSchema.ButtonKeys(formContent);
        var fields = FormioSchema.FieldPaths(formContent);
        var grids = fields.Where(field => field.Type == "datagrid" && field.Parent is null)
            .Select(field => field.Path)
            .ToHashSet(StringComparer.Ordinal);
        var childrenByGrid = new Dictionary<string, Dictionary<string, FormFieldPath>>(StringComparer.Ordinal);
        foreach (var child in fields.Where(field => field.Parent is not null))
        {
            if (!childrenByGrid.TryGetValue(child.Parent!, out var children))
                childrenByGrid[child.Parent!] = children = new Dictionary<string, FormFieldPath>(StringComparer.Ordinal);
            children.TryAdd(child.Path, child);
        }
        var dayFirst = FormioSchema.DayFirstComponents(formContent);
        var writeCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        var readCache = new Dictionary<string, bool>(StringComparer.Ordinal);

        async Task<bool> CanWriteAsync(string fieldPath)
        {
            if (writeCache.TryGetValue(fieldPath, out var cached)) return cached;
            var resource = $"{binding.Entity}.{fieldPath}";
            var roleRead = await Access().CanAsync(applicationId, actorId, groups, "read", resource, cancellationToken);
            var roleWrite = await Access().CanAsync(applicationId, actorId, groups, "write", resource, cancellationToken);
            return writeCache[fieldPath] =
                StepFieldAccess.Effective(roleRead, roleWrite, row.FieldAccess.GetValueOrDefault(fieldPath)).Write;
        }

        async Task<bool> CanReadAtStepAsync(string fieldPath)
        {
            if (readCache.TryGetValue(fieldPath, out var cached)) return cached;
            var readable = row.FieldAccess.GetValueOrDefault(fieldPath) != StepFieldAccess.Hidden;
            var dot = fieldPath.IndexOf('.');
            if (readable && dot > 0)
            {
                var parent = fieldPath[..dot];
                readable = row.FieldAccess.GetValueOrDefault(parent) != StepFieldAccess.Hidden
                    && await Access().CanAsync(applicationId, actorId, groups, "read",
                        $"{binding.Entity}.{parent}", cancellationToken);
            }
            if (readable)
                readable = await Access().CanAsync(applicationId, actorId, groups, "read",
                    $"{binding.Entity}.{fieldPath}", cancellationToken);
            return readCache[fieldPath] = readable;
        }

        foreach (var property in data.EnumerateObject())
        {
            if (buttons.Contains(property.Name, StringComparer.Ordinal))
                continue;
            if (grids.Contains(property.Name))
            {
                var listWritable = await CanWriteAsync(property.Name);
                if (property.Value.ValueKind != JsonValueKind.Array
                    || !childrenByGrid.TryGetValue(property.Name, out var children))
                {
                    if (!listWritable)
                        return property.Name;
                    continue;
                }
                var storedRows = storedData[property.Name] as JsonArray;
                var storedById = storedRows?.OfType<JsonObject>()
                    .Where(stored => stored["_rowId"] is JsonValue id && id.TryGetValue<string>(out var text)
                        && Guid.TryParse(text, out _))
                    .GroupBy(stored => Guid.Parse(stored["_rowId"]!.GetValue<string>()).ToString(), StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)
                    ?? new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var submittedIds = new List<string?>();
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    JsonObject? storedRow = null;
                    string? parsedId = null;
                    if (item.TryGetProperty("_rowId", out var id)
                        && id.ValueKind == JsonValueKind.String
                        && id.GetString() is { } rowId
                        && Guid.TryParse(rowId, out var rowGuid))
                    {
                        parsedId = rowGuid.ToString();
                        storedById.TryGetValue(parsedId, out storedRow);
                    }
                    submittedIds.Add(parsedId);
                    foreach (var cell in item.EnumerateObject())
                    {
                        if (cell.Name == "_rowId")
                            continue;
                        var childPath = $"{property.Name}.{cell.Name}";
                        if (!children.TryGetValue(childPath, out var child))
                            return childPath;
                        // The unchanged-resend exemption only applies when this actor can
                        // actually read the cell at this step (role read, step access not
                        // hidden); otherwise a right guess would reveal the stored value.
                        if (storedRow is not null
                            && SameCell(storedRow[cell.Name], cell.Value, childPath, child.Type, dayFirst)
                            && await CanReadAtStepAsync(childPath))
                            continue;
                        // A changed (or unreadable) cell is named by its dotted path; it
                        // needs both the list and the child write.
                        if (!listWritable || !await CanWriteAsync(childPath))
                            return childPath;
                    }
                }
                if (!listWritable)
                {
                    var storedIds = storedRows?.OfType<JsonObject>()
                        .Select(stored => stored["_rowId"] is JsonValue id && id.TryGetValue<string>(out var text)
                            && Guid.TryParse(text, out var rowGuid) ? rowGuid.ToString() : null)
                        .ToList() ?? [];
                    if (!storedIds.SequenceEqual(submittedIds))
                        return property.Name;
                }
                continue;
            }
            if (!await CanWriteAsync(property.Name))
                return property.Name;
        }
        return null;
    }

    // A cell whose submitted value canonicalises to the stored cell is an unchanged resend,
    // not a write (#378): days compare as calendar dates and numbers as decimals.
    private static bool SameCell(JsonNode? stored, JsonElement submitted, string path, string componentType,
        IReadOnlyDictionary<string, bool> dayFirst)
    {
        if (componentType == "day" && submitted.ValueKind == JsonValueKind.String
            && FormioValidation.TryParseDay(submitted.GetString()!, dayFirst.GetValueOrDefault(path), out var day))
            return stored is JsonValue storedDay && storedDay.TryGetValue<string>(out var storedText)
                && storedText == day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (componentType == "number")
        {
            static decimal? Number(JsonNode? node) => node is JsonValue value
                && (value.TryGetValue<decimal>(out var number)
                    || value.TryGetValue<string>(out var text)
                    && decimal.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out number))
                ? number : null;
            decimal? submittedNumber = submitted.ValueKind switch
            {
                JsonValueKind.Number => submitted.TryGetDecimal(out var number) ? number : null,
                JsonValueKind.String => decimal.TryParse(submitted.GetString(),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed) ? parsed : null,
                _ => null,
            };
            if (submittedNumber is { } actual && Number(stored) is { } expected)
                return actual == expected;
        }
        return JsonNode.DeepEquals(stored, JsonNode.Parse(submitted.GetRawText()));
    }

    private static HumanTaskCompletion InvalidCompletion(int revision, IReadOnlyList<RecordError> errors) =>
        new(TaskCompletionStatus.Invalid, revision, Errors: errors,
            FieldErrors: errors.GroupBy(error => error.Field)
                .ToDictionary(group => group.Key, group => group.Select(error => error.Message).ToArray(),
                    StringComparer.Ordinal));

    private static HumanTaskCompletion MapRecordFailure(RecordWriteResult written, int revision) =>
        written.Outcome switch
        {
            RecordOutcome.Denied => new HumanTaskCompletion(TaskCompletionStatus.Denied, revision),
            RecordOutcome.StaleRevision => new HumanTaskCompletion(TaskCompletionStatus.RecordConflict, revision),
            RecordOutcome.Invalid => InvalidCompletion(revision, written.Errors ?? []),
            _ => InvalidCompletion(revision, [new RecordError("$", "The step's Business Record is not writable.")]),
        };

    // The task's Completed state, its resume request and its history row (#67): one
    // statement on the caller's connection or transaction, so nothing half-applies.
    private static async Task<string?> CompleteRowAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, Guid taskId, Guid actorId, int revision, string outcome, string? comment,
        CancellationToken cancellationToken)
    {
        await using var complete = new NpgsqlCommand(
            """
            WITH completed AS (
                UPDATE workflows.human_tasks task
                SET state = 'Completed', revision = revision + 1, outcome = $4,
                    completed_by = $2, completed_at = now()
                WHERE task.application_id = $1 AND task.id = $3 AND task.revision = $5
                  AND NOT ($2 = ANY(task.excluded_actor_ids))
                  AND $4 = ANY(task.allowed_outcomes)
                  AND ((task.assignment_role IS NULL AND task.assignee_id = $2 AND task.state = 'Pending')
                    OR (task.assignment_role IS NOT NULL AND task.claimed_by = $2 AND task.state = 'Claimed'))
                  AND EXISTS (SELECT 1 FROM access.application_memberships
                              WHERE application_id = $1 AND user_id = $2)
                RETURNING task.application_id, task.id, task.outcome, task.on_behalf_of
            ), queued AS (
                INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome, traceparent)
                SELECT application_id, id, outcome, $6 FROM completed
                RETURNING human_task_id
            ), logged AS (
                INSERT INTO workflows.human_task_events
                    (application_id, human_task_id, event, actor_id, outcome, comment)
                SELECT application_id, id,
                       CASE outcome WHEN 'Accept' THEN 'accepted'
                                    WHEN 'Return' THEN 'returned'
                                    WHEN 'Reject' THEN 'rejected'
                                    ELSE 'completed' END,
                       $2, outcome, $7
                FROM completed
                RETURNING 1
            ), on_behalf AS (
                INSERT INTO workflows.human_task_events
                    (application_id, human_task_id, event, actor_id, to_assignee_id)
                SELECT application_id, id, 'completed_on_behalf', $2, on_behalf_of
                FROM completed WHERE on_behalf_of IS NOT NULL
                RETURNING 1
            ), silenced AS (
                -- #83: a completed task never fires its remaining reminders or escalation.
                UPDATE workflows.human_task_timers timer SET sent_at = now()
                FROM completed
                WHERE timer.application_id = $1 AND timer.human_task_id = completed.id
                  AND timer.sent_at IS NULL
                RETURNING 1
            )
            -- ADR-0048: "done by X on behalf of Y" in the same transaction as the act.
            SELECT outcome,
                   CASE WHEN on_behalf_of IS NOT NULL
                        THEN audit.append('task.completed', 'human_task:' || id::text,
                             jsonb_build_object('actor', $2::text, 'onBehalfOf', on_behalf_of::text))
                   END
            FROM completed
            """, conn, transaction);
        complete.Parameters.AddWithValue(applicationId);
        complete.Parameters.AddWithValue(actorId);
        complete.Parameters.AddWithValue(taskId);
        complete.Parameters.AddWithValue(outcome);
        complete.Parameters.AddWithValue(revision);
        complete.Parameters.AddWithValue(Activity.Current?.Id ?? (object)DBNull.Value);
        complete.Parameters.AddWithValue(comment is null ? DBNull.Value : comment);
        return (string?)await complete.ExecuteScalarAsync(cancellationToken);
    }

    private Task RecordRefusalOutsideAsync(Guid applicationId, Guid taskId, Guid actorId,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await RecordRefusalAsync(conn, applicationId, taskId, actorId, cancellationToken);
            return true;
        });

    // --- T8 Signature Step (ADR-0060) ---

    private sealed record PreparedSignature(SignaturePrepareResult Result, Guid AttachmentId,
        Guid RecordId, string Entity, string Field, string Outcome, int AssignmentRevision);

    private sealed record SignaturePrepOutcome(HumanTaskCompletion? Failure, PreparedSignature? Prepared);

    private ISignatures? Signatures() => signatures?.Invoke();

    private static bool SignsOn(SignatureStepSnapshot snapshot, string outcome) =>
        snapshot.Enabled
        && !string.Equals(outcome, HumanTaskOutcomes.Reject, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(outcome, HumanTaskOutcomes.Return, StringComparison.OrdinalIgnoreCase);

    private static bool TryAttachmentId(System.Text.Json.Nodes.JsonObject data, string field,
        out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        return data.TryGetPropertyValue(field, out var node)
            && node is System.Text.Json.Nodes.JsonValue value
            && value.TryGetValue<string>(out var text)
            && Guid.TryParse(text, out attachmentId);
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream content, int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private async Task AuditRefusalAsync(Guid applicationId, Guid taskId, Guid actorId, string outcome,
        string errorCode, Guid? attachmentId, string? field, CancellationToken cancellationToken)
    {
        if (audit is null) return;
        try
        {
            await audit.Record(new AuditEvent("signature.refused", actorId.ToString(),
                new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["humanTaskId"] = taskId.ToString(),
                    ["outcome"] = outcome,
                    ["error"] = errorCode,
                    ["attachmentId"] = attachmentId?.ToString(),
                    ["field"] = field,
                }));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A refusal audit failure must not turn a refusal into an acceptance.
        }
    }

    private async Task<SignaturePrepOutcome> PrepareSignatureAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, StepRow row, string outcome, JsonElement? data,
        SignatureSubmission? submission, string? actorDisplayName, CancellationToken cancellationToken)
    {
        var snapshot = row.Signature;
        var signatures = Signatures();
        if (signatures is null || !signatures.Enabled)
            return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureUnavailable, row.Revision,
                outcome, Error: "document_store_unavailable"), null);
        if (submission is null || string.IsNullOrWhiteSpace(submission.Method))
            return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureRequired, row.Revision, outcome,
                Error: "signature_required"), null);
        if (!SignatureMethods.IsValid(submission.Method) || !snapshot.Allows(submission.Method))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_method_not_allowed", null,
                snapshot.Field, cancellationToken);
        if (row.RecordId is not { } recordId || string.IsNullOrWhiteSpace(snapshot.Field))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_step_invalid", null,
                snapshot.Field, cancellationToken);
        var field = snapshot.Field;
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_step_invalid", null, field,
                cancellationToken);
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_step_invalid", null, field,
                cancellationToken);
        var hidden = row.FieldAccess
            .Where(entry => entry.Value == StepFieldAccess.Hidden)
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (hidden.Contains(field)
            || !await Access().CanAsync(applicationId, actorId, groups, "read",
                $"{binding.Entity}.{field}", cancellationToken))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_field_hidden", null, field,
                cancellationToken);
        var current = await Records().GetAsync(applicationId, actorId, groups, binding.Entity, recordId,
            cancellationToken);
        if (current.Outcome != RecordOutcome.Ok || current.Record is null)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_source_unavailable", null,
                field, cancellationToken);
        if (!TryAttachmentId(current.Record.Data, field, out var attachmentId))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_field_missing", null, field,
                cancellationToken);
        if (data is not null && data.Value.TryGetProperty(field, out var submitted)
            && (submitted.ValueKind != JsonValueKind.String
                || !Guid.TryParse(submitted.GetString(), out var submittedId)
                || submittedId != attachmentId))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_source_changed",
                attachmentId, field, cancellationToken);

        var pin = new TaskAttachmentPin(recordId, field, hidden);
        var download = await Attachments().DownloadAsync(applicationId, actorId, groups, attachmentId,
            cancellationToken, pin);
        if (download.Outcome == AttachmentOutcome.Unavailable)
            return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureUnavailable, row.Revision,
                outcome, Error: "document_store_unavailable"), null);
        if (download.Outcome != AttachmentOutcome.Ok || download.Content is null)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_field_missing", attachmentId,
                field, cancellationToken);
        byte[]? bytes;
        await using (download.Content)
            bytes = await ReadBoundedAsync(download.Content, SignaturePdf.MaxBytes, cancellationToken);
        if (bytes is null)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_pdf_too_large",
                attachmentId, field, cancellationToken);
        var contentType = download.ContentType;
        if (!string.Equals(contentType, "application/pdf", StringComparison.Ordinal))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_non_pdf", attachmentId,
                field, cancellationToken);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        if (download.Sha256 is not null
            && !string.Equals(download.Sha256, sha, StringComparison.Ordinal))
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_source_changed",
                attachmentId, field, cancellationToken);

        // T15: the source being signed must be exactly the one the approver previewed under
        // this assignment revision; a replaced Attachment or a moved remote active version
        // voids the intent before any claim, staging or publish.
        var expectedIntent = new SignatureIntent(applicationId, row.Id, actorId, row.Revision, recordId,
            field, attachmentId, sha, download.MayanDocumentId, download.MayanFileId, null,
            submission.IntentId ?? Guid.Empty);
        var intentStatus = await signatures.ValidateIntentAsync(expectedIntent, cancellationToken);
        if (intentStatus == SignatureIntentStatus.Unavailable)
            return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureUnavailable, row.Revision,
                outcome, Error: "document_store_unavailable"), null);
        if (intentStatus != SignatureIntentStatus.Ok)
            return await SignatureRefusalAsync(row, actorId, outcome, "signature_source_changed",
                attachmentId, field, cancellationToken);

        byte[]? drawn = null;
        Guid? savedImageId = null;
        if (submission.Method == SignatureMethods.Draw)
        {
            var encoded = submission.ImageBase64;
            if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 4 * 1024 * 1024)
                return await SignatureRefusalAsync(row, actorId, outcome, "signature_image_invalid",
                    attachmentId, field, cancellationToken);
            try
            {
                drawn = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                return await SignatureRefusalAsync(row, actorId, outcome, "signature_image_invalid",
                    attachmentId, field, cancellationToken);
            }
            if (drawn.Length == 0 || drawn.Length > SignatureImages.MaxInputBytes)
                return await SignatureRefusalAsync(row, actorId, outcome, "signature_image_invalid",
                    attachmentId, field, cancellationToken);
        }
        else
        {
            if (submission.SavedImageId is not { } imageId)
                return await SignatureRefusalAsync(row, actorId, outcome, "signature_image_not_found",
                    attachmentId, field, cancellationToken);
            savedImageId = imageId;
        }

        var request = new SignaturePrepareRequest(applicationId, row.Id, outcome, actorId,
            string.IsNullOrWhiteSpace(actorDisplayName) ? actorId.ToString() : actorDisplayName,
            submission.Method, attachmentId, field, recordId, snapshot, submission.Page, submission.X,
            submission.Y, drawn, savedImageId, bytes, sha, download.FileName ?? "document.pdf", contentType,
            download.MayanDocumentId, download.MayanFileId, row.Revision);
        var prepared = await signatures.PrepareAsync(request, cancellationToken);
        if (prepared.Status != SignaturePrepareStatus.Ok)
        {
            var error = prepared.ErrorCode ?? "signature_refused";
            if (prepared.Status is SignaturePrepareStatus.Unavailable or SignaturePrepareStatus.Busy)
                return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureUnavailable, row.Revision,
                    outcome, Error: error), null);
            await AuditRefusalAsync(applicationId, row.Id, actorId, outcome, error, attachmentId, field,
                cancellationToken);
            return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureRefused, row.Revision, outcome,
                Error: error), null);
        }
        return new(null, new PreparedSignature(prepared, attachmentId, recordId, binding.Entity, field,
            outcome, row.Revision));
    }

    private async Task<SignaturePrepOutcome> SignatureRefusalAsync(StepRow row, Guid actorId, string outcome,
        string errorCode, Guid? attachmentId, string? field, CancellationToken cancellationToken)
    {
        await AuditRefusalAsync(row.ApplicationId, row.Id, actorId, outcome, errorCode, attachmentId, field,
            cancellationToken);
        return new(new HumanTaskCompletion(TaskCompletionStatus.SignatureRefused, row.Revision, outcome,
            Error: errorCode), null);
    }

    // Under the locked task row: the field still holds the exact Attachment the Signed Copy
    // was produced from, or the intent is void and the task stays open (ADR-0060).
    private async Task<bool> SignatureSourceMatchesAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, StepRow locked, PreparedSignature prepared,
        CancellationToken cancellationToken)
    {
        if (!locked.Signature.Enabled || locked.RecordId != prepared.RecordId
            || locked.Revision != prepared.AssignmentRevision
            || !string.Equals(locked.Signature.Field, prepared.Field, StringComparison.Ordinal))
            return false;
        var current = await Records().GetAsync(applicationId, actorId, groups, prepared.Entity,
            prepared.RecordId, cancellationToken);
        return current.Outcome == RecordOutcome.Ok && current.Record is not null
            && TryAttachmentId(current.Record.Data, prepared.Field, out var attachmentId)
            && attachmentId == prepared.AttachmentId;
    }

    private async Task<SignatureStepState> SignatureStateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, StepRow row, string entity, IReadOnlySet<string> hidden,
        System.Text.Json.Nodes.JsonObject data, CancellationToken cancellationToken)
    {
        if (row.State == "Completed" && Signatures() is { } completedSignatures)
        {
            var record = await completedSignatures.GetRecordAsync(applicationId, row.Id, row.Outcome,
                cancellationToken);
            if (record is not null)
                return new SignatureStepState(record.AttachmentId, "signed", null, null, record.SignedSha256,
                    record.SignedDocumentId);
        }
        var field = row.Signature.Field;
        if (string.IsNullOrWhiteSpace(field) || hidden.Contains(field)
            || !await Access().CanAsync(applicationId, actorId, groups, "read", $"{entity}.{field}",
                cancellationToken))
            return new SignatureStepState(null, "hidden", Error: "signature_field_hidden");
        if (!TryAttachmentId(data, field, out var attachmentId))
            return new SignatureStepState(null, "missing", Error: "signature_field_missing");
        if (Signatures() is not { Enabled: true } signatures)
            return new SignatureStepState(attachmentId, "unavailable", Error: "document_store_unavailable");
        var pin = new TaskAttachmentPin(row.RecordId!.Value, field, hidden);
        var download = await Attachments().DownloadAsync(applicationId, actorId, groups, attachmentId,
            cancellationToken, pin);
        if (download.Outcome == AttachmentOutcome.Unavailable)
            return new SignatureStepState(attachmentId, "unavailable", Error: "document_store_unavailable");
        if (download.Outcome != AttachmentOutcome.Ok || download.Content is null)
            return new SignatureStepState(attachmentId, "missing", Error: "signature_field_missing");
        byte[]? bytes;
        await using (download.Content)
            bytes = await ReadBoundedAsync(download.Content, SignaturePdf.MaxBytes, cancellationToken);
        if (bytes is null)
            return new SignatureStepState(attachmentId, "invalid", Error: "signature_pdf_too_large");
        if (!string.Equals(download.ContentType, "application/pdf", StringComparison.Ordinal))
            return new SignatureStepState(attachmentId, "non_pdf", Error: "signature_non_pdf");
        var check = signatures.InspectPdf(bytes);
        return check.Status switch
        {
            SignaturePdfStatus.Ok => new SignatureStepState(attachmentId, "ready", check.PageCount),
            SignaturePdfStatus.NotPdf => new SignatureStepState(attachmentId, "non_pdf",
                Error: "signature_non_pdf"),
            SignaturePdfStatus.Encrypted => new SignatureStepState(attachmentId, "invalid",
                Error: "signature_pdf_encrypted"),
            SignaturePdfStatus.ActiveContent => new SignatureStepState(attachmentId, "invalid",
                Error: "signature_pdf_active_content"),
            SignaturePdfStatus.TooManyPages => new SignatureStepState(attachmentId, "invalid",
                Error: "signature_pdf_too_many_pages"),
            SignaturePdfStatus.TooLarge => new SignatureStepState(attachmentId, "invalid",
                Error: "signature_pdf_too_large"),
            _ => new SignatureStepState(attachmentId, "invalid", Error: "signature_pdf_corrupt"),
        };
    }

    private async Task<StepRow?> ReadVisibleTaskRowAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false,
                cancellationToken);
            return 0;
        });
        if (row is null || !row.Member
            || (row.AssigneeId != actorId && row.ClaimedBy != actorId
                && !(row.State == "Escalated" && row.EscalationRoleHolder)))
            return null;
        return row;
    }

    // T15: the current Record/Partner/field authorization (same check as the source preview):
    // a completed task's Signed Copy is not readable after the field grant or record access is
    // revoked, and it is never resolved from a remote pointer before this check.
    private async Task<(string Entity, IReadOnlySet<string> Hidden, System.Text.Json.Nodes.JsonObject Data)?>
        AuthorizedSignatureRecordAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
            StepRow row, CancellationToken cancellationToken)
    {
        if (!row.Signature.Enabled || row.RecordId is not { } recordId
            || string.IsNullOrWhiteSpace(row.Signature.Field))
            return null;
        var field = row.Signature.Field;
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null) return null;
        var binding = FormioSchema.Binding(form.Content);
        if (binding.Entity is null) return null;
        var hidden = row.FieldAccess
            .Where(entry => entry.Value == StepFieldAccess.Hidden)
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (hidden.Contains(field)
            || !await Access().CanAsync(applicationId, actorId, groups, "read", $"{binding.Entity}.{field}",
                cancellationToken))
            return null;
        var current = await Records().GetAsync(applicationId, actorId, groups, binding.Entity, recordId,
            cancellationToken);
        if (current.Outcome != RecordOutcome.Ok || current.Record is null)
            return null;
        return (binding.Entity, hidden, current.Record.Data);
    }

    private async Task<(StepRow Row, string Entity, IReadOnlySet<string> Hidden, Guid AttachmentId)?>
        ResolveSignatureSourceAsync(Guid applicationId, Guid taskId, Guid actorId,
            IReadOnlyCollection<string> groups, CancellationToken cancellationToken)
    {
        var row = await ReadVisibleTaskRowAsync(applicationId, taskId, actorId, groups, cancellationToken);
        if (row is null) return null;
        var authorized = await AuthorizedSignatureRecordAsync(applicationId, actorId, groups, row,
            cancellationToken);
        if (authorized is not { } scope) return null;
        if (!TryAttachmentId(scope.Data, row.Signature.Field!, out var attachmentId)) return null;
        return (row, scope.Entity, scope.Hidden, attachmentId);
    }

    public async Task<SignaturePageResult> GetSignaturePageAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, int pageNumber,
        CancellationToken cancellationToken = default, EmailApprovalBinding? expectedBinding = null)
    {
        if (pageNumber < 1) return new SignaturePageResult(AttachmentOutcome.NotFound);
        groups ??= [];
        if (expectedBinding is not null)
            return await GetBoundSignaturePageAsync(applicationId, taskId, actorId, groups, pageNumber,
                expectedBinding, cancellationToken);
        var source = await ResolveSignatureSourceAsync(applicationId, taskId, actorId, groups,
            cancellationToken);
        if (source is not { } resolved) return new SignaturePageResult(AttachmentOutcome.NotFound);
        var signatures = Signatures();
        if (signatures is null || !signatures.Enabled)
            return new SignaturePageResult(AttachmentOutcome.Unavailable);
        var pin = new TaskAttachmentPin(resolved.Row.RecordId!.Value, resolved.Row.Signature.Field!,
            resolved.Hidden);
        var sourcePin = await Attachments().SourcePinAsync(applicationId, actorId, groups,
            resolved.AttachmentId, cancellationToken, pin);
        if (sourcePin.Outcome == AttachmentOutcome.Unavailable)
            return new SignaturePageResult(AttachmentOutcome.Unavailable);
        if (sourcePin.Outcome != AttachmentOutcome.Ok || sourcePin.Sha256 is null
            || sourcePin.MayanDocumentId is not { } documentId || sourcePin.MayanFileId is not { } fileId
            || sourcePin.MayanVersionId is not { } versionId)
            return new SignaturePageResult(AttachmentOutcome.NotFound);
        var preview = await Attachments().PreviewPageAsync(applicationId, actorId, groups,
            resolved.AttachmentId, pageNumber, cancellationToken, pin, versionId);
        if (preview.Outcome != AttachmentOutcome.Ok || preview.Content is null)
            return new SignaturePageResult(preview.Outcome);
        // T15/#114: record a new immutable review intent only after the preview rendered, pinned
        // to the stored file/version (never an unrelated remote active version) and this revision.
        var intentId = await signatures.RecordIntentAsync(new SignatureIntent(applicationId, taskId,
            actorId, resolved.Row.Revision, resolved.Row.RecordId!.Value, resolved.Row.Signature.Field!,
            resolved.AttachmentId, sourcePin.Sha256, documentId, fileId, versionId), cancellationToken);
        return new SignaturePageResult(AttachmentOutcome.Ok, preview.Content, preview.ContentType,
            intentId);
    }

    // T23: an email approval page is read only against the ticket's immutable source; the
    // Record binding and Attachment source are rechecked inside Records under its lock before
    // any page bytes are returned, so a replacement can never be served as the ticket's document.
    private async Task<SignaturePageResult> GetBoundSignaturePageAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, int pageNumber,
        EmailApprovalBinding expectedBinding, CancellationToken cancellationToken)
    {
        var row = await ReadVisibleTaskRowAsync(applicationId, taskId, actorId, groups, cancellationToken);
        if (row is null || !row.Signature.Enabled || row.RecordId != expectedBinding.RecordId
            || !string.Equals(row.Signature.Field, expectedBinding.Field, StringComparison.Ordinal))
            return new SignaturePageResult(AttachmentOutcome.NotFound);
        var form = await PinnedFormAsync(applicationId, row, cancellationToken);
        if (form is null) return new SignaturePageResult(AttachmentOutcome.NotFound);
        var formBinding = FormioSchema.Binding(form.Content);
        if (formBinding.Entity is null) return new SignaturePageResult(AttachmentOutcome.NotFound);
        var hidden = row.FieldAccess.Where(entry => entry.Value == StepFieldAccess.Hidden)
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (hidden.Contains(expectedBinding.Field))
            return new SignaturePageResult(AttachmentOutcome.NotFound);
        var pin = new TaskAttachmentPin(expectedBinding.RecordId, expectedBinding.Field, hidden);
        var check = await Records().CheckEmailApprovalSourceAsync(applicationId, actorId, groups,
            formBinding.Entity, expectedBinding.RecordId, expectedBinding.Field,
            expectedBinding.AttachmentId, expectedBinding.SourceSha256,
            expectedBinding.MayanDocumentId, expectedBinding.MayanFileId,
            expectedBinding.MayanVersionId, pin, cancellationToken: cancellationToken);
        if (check == RecordSourceOutcome.Unavailable)
            return new SignaturePageResult(AttachmentOutcome.Unavailable);
        if (check != RecordSourceOutcome.Ok)
            return new SignaturePageResult(AttachmentOutcome.NotFound);
        var signatures = Signatures();
        if (signatures is null || !signatures.Enabled)
            return new SignaturePageResult(AttachmentOutcome.Unavailable);
        var preview = await Attachments().PreviewPageAsync(applicationId, actorId, groups,
            expectedBinding.AttachmentId, pageNumber, cancellationToken, pin,
            expectedBinding.MayanVersionId);
        if (preview.Outcome != AttachmentOutcome.Ok || preview.Content is null)
            return new SignaturePageResult(preview.Outcome);
        var intentId = await signatures.RecordIntentAsync(new SignatureIntent(applicationId, taskId,
            actorId, row.Revision, expectedBinding.RecordId, expectedBinding.Field,
            expectedBinding.AttachmentId, expectedBinding.SourceSha256,
            expectedBinding.MayanDocumentId, expectedBinding.MayanFileId,
            expectedBinding.MayanVersionId), cancellationToken);
        return new SignaturePageResult(AttachmentOutcome.Ok, preview.Content, preview.ContentType,
            intentId);
    }

    public async Task<SignedCopyBytes> GetSignedCopyAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        var row = await ReadVisibleTaskRowAsync(applicationId, taskId, actorId, groups ?? [],
            cancellationToken);
        // Before the completion transaction commits the Signed Copy stays unreachable (ADR-0060).
        if (row is null || row.State != "Completed") return new SignedCopyBytes(AttachmentOutcome.NotFound);
        // T15: re-apply the current Record/Partner/field authorization before any remote read.
        if (await AuthorizedSignatureRecordAsync(applicationId, actorId, groups ?? [], row,
                cancellationToken) is null)
            return new SignedCopyBytes(AttachmentOutcome.NotFound);
        var signatures = Signatures();
        if (signatures is null || !signatures.Enabled)
            return new SignedCopyBytes(AttachmentOutcome.Unavailable);
        return await signatures.OpenSignedCopyAsync(applicationId, taskId, (int)SignaturePdf.MaxBytes,
            row.Outcome, cancellationToken);
    }

    // --- T9 Email Approval (ADR-0061) ---

    private static readonly string[] SigningExcludedOutcomes = [HumanTaskOutcomes.Reject, HumanTaskOutcomes.Return];

    private EmailApprovals? EmailService() => emailApprovals;

    private async Task TryAutoIssueEmailApprovalAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken)
    {
        var service = EmailService();
        if (service is null || approvalEmailSender is null) return;
        try
        {
            if (await service.HasAnyTokenAsync(applicationId, taskId, cancellationToken)) return;
            await IssueEmailApprovalCoreAsync(applicationId, taskId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Email is a second channel: an ineligible/missing source or a relay problem never
            // fails task creation; the task stays in the in-app inbox.
        }
    }

    public async Task<EmailApprovalIssueResult> IssueEmailApprovalAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var service = EmailService();
        if (service is null || approvalEmailSender is null)
            return new EmailApprovalIssueResult(false, "email_approval_unavailable");
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        StepRow? row = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            row = await ReadStepAsync(conn, null, applicationId, taskId, actorId, groups, false, cancellationToken);
            return 0;
        });
        if (row is null || row.AssigneeId != actorId || row.AssignmentRole is not null)
            return new EmailApprovalIssueResult(false, "denied");
        return await IssueEmailApprovalCoreAsync(applicationId, taskId, cancellationToken);
    }

    // The approval link stays on the token's own Application host: {slug} in the configured
    // base URL template is replaced with that Application's slug (T16 host boundary).
    private async Task<string?> ApprovalBaseUrlForAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        var template = approvalBaseUrl?.Invoke();
        if (string.IsNullOrWhiteSpace(template)) return null;
        if (!template.Contains("{slug}", StringComparison.Ordinal))
            return template.Trim().TrimEnd('/');
        var application = await Applications().GetAsync(applicationId, cancellationToken);
        if (application is null) return null;
        return template.Replace("{slug}", application.Slug, StringComparison.Ordinal).Trim().TrimEnd('/');
    }

    private async Task<EmailApprovalIssueResult> IssueEmailApprovalCoreAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken)
    {
        var service = EmailService();
        if (service is null || approvalEmailSender is null)
            return new EmailApprovalIssueResult(false, "email_approval_unavailable");
        var baseUrl = await ApprovalBaseUrlForAsync(applicationId, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
            return new EmailApprovalIssueResult(false, "email_approval_base_url");
        var result = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                string name, state, formKey;
                Guid? assigneeId, recordId;
                int revision, formVersion;
                DateTimeOffset? dueAt;
                string fieldAccessJson, signatureJson, emailApprovalJson;
                string? assignmentRole;
                await using (var read = new NpgsqlCommand(
                    """
                    SELECT name, assignee_id, assignment_role, state, revision, record_id, form_key,
                           form_version, due_at, field_access::text, signature::text,
                           email_approval::text
                    FROM workflows.human_tasks
                    WHERE application_id = $1 AND id = $2
                    """, conn))
                {
                    read.Parameters.AddWithValue(applicationId);
                    read.Parameters.AddWithValue(taskId);
                    await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                        return new EmailApprovalIssueResult(false, "not_found");
                    name = reader.GetString(0);
                    assigneeId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                    assignmentRole = reader.IsDBNull(2) ? null : reader.GetString(2);
                    state = reader.GetString(3);
                    revision = reader.GetInt32(4);
                    recordId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
                    formKey = reader.IsDBNull(6) ? "" : reader.GetString(6);
                    formVersion = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
                    dueAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8);
                    fieldAccessJson = reader.GetString(9);
                    signatureJson = reader.GetString(10);
                    emailApprovalJson = reader.GetString(11);
                }
                var snapshot = EmailApprovalJson.Parse(emailApprovalJson);
                var signature = SignatureJson.Parse(signatureJson);
                if (!snapshot.Enabled) return new EmailApprovalIssueResult(false, "not_enabled");
                if (!signature.Enabled || string.IsNullOrWhiteSpace(signature.Field))
                    return new EmailApprovalIssueResult(false, "signature_not_enabled");
                if (state != "Pending" || assigneeId is null || assignmentRole is not null || recordId is null)
                    return new EmailApprovalIssueResult(false, "not_eligible");
                var approverId = assigneeId.Value;
                if (!await service.IsConfirmedAsync(approverId, cancellationToken))
                    return new EmailApprovalIssueResult(false, "totp_not_enrolled");
                var form = await Applications().GetDefinitionVersionAsync(applicationId, DefinitionKind.Form,
                    formKey, formVersion, cancellationToken);
                if (form is null) return new EmailApprovalIssueResult(false, "form_missing");
                var fieldAccess = JsonSerializer.Deserialize<Dictionary<string, string>>(fieldAccessJson) ?? [];
                var hidden = fieldAccess.Where(entry => entry.Value == StepFieldAccess.Hidden)
                    .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
                var binding = await ResolveEmailSourceAsync(applicationId, approverId, [], recordId.Value,
                    signature.Field, form.Content, hidden, cancellationToken);
                if (binding is null) return new EmailApprovalIssueResult(false, "source_unavailable");
                var now = clock.GetUtcNow();
                var expiresAt = now.AddHours(snapshot.TokenHours);
                if (dueAt is { } due && due < expiresAt) expiresAt = due;
                if (expiresAt <= now) return new EmailApprovalIssueResult(false, "task_due");
                var superseded = await EmailApprovals.SupersedeActiveAsync(conn, applicationId, taskId,
                    cancellationToken);
                var rawToken = EmailApprovals.NewToken();
                var tokenId = await service.InsertTokenAsync(conn, applicationId, taskId, approverId,
                    revision, EmailApprovals.Hash(rawToken), binding, expiresAt, cancellationToken);
                var language = "en";
                var preferenceStore = preferences?.Invoke();
                if (preferenceStore is not null)
                {
                    var stored = await preferenceStore.GetLanguageAsync(approverId, cancellationToken);
                    if (stored is "ar" or "en") language = stored;
                }
                var url = $"{baseUrl.Trim().TrimEnd('/')}/sign/{rawToken}";
                await approvalEmailSender.SendApprovalEmailAsync(approverId, url, language, cancellationToken,
                    tokenId);
                return new EmailApprovalIssueResult(true, null) with
                {
                    TokenId = tokenId, ApproverId = approverId, Revision = revision,
                    ExpiresAt = expiresAt, Superseded = superseded,
                };
            });
        if (audit is not null && result.Issued)
        {
            await audit.Record(new AuditEvent("email_approval.token_issued", result.ApproverId.ToString(),
                new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["humanTaskId"] = taskId.ToString(),
                    ["assignmentRevision"] = result.Revision.ToString(),
                    ["approverId"] = result.ApproverId.ToString(),
                    ["expiresAt"] = result.ExpiresAt?.ToString("O",
                        System.Globalization.CultureInfo.InvariantCulture),
                }));
            foreach (var old in result.Superseded ?? [])
                await audit.Record(new AuditEvent("email_approval.token_invalidated", result.ApproverId.ToString(),
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = applicationId.ToString(),
                        ["humanTaskId"] = taskId.ToString(),
                        ["tokenId"] = old.ToString(),
                        ["reason"] = "reissued",
                    }));
        }
        else if (audit is not null && result.ErrorCode is not null)
        {
            await audit.Record(new AuditEvent("email_approval.token_refused", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["humanTaskId"] = taskId.ToString(),
                    ["reason"] = result.ErrorCode,
                }));
        }
        return result;
    }

    private async Task<EmailApprovalBinding?> ResolveEmailSourceAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid recordId, string field, string formContent,
        IReadOnlySet<string> hidden, CancellationToken cancellationToken)
    {
        var formBinding = FormioSchema.Binding(formContent);
        if (formBinding.Entity is null || hidden.Contains(field)) return null;
        if (!await Access().CanAsync(applicationId, actorId, groups, "read",
                $"{formBinding.Entity}.{field}", cancellationToken))
            return null;
        var current = await Records().GetAsync(applicationId, actorId, groups, formBinding.Entity, recordId,
            cancellationToken);
        if (current.Outcome != RecordOutcome.Ok || current.Record is null) return null;
        if (!TryAttachmentId(current.Record.Data, field, out var attachmentId)) return null;
        var pin = new TaskAttachmentPin(recordId, field, hidden);
        var source = await Attachments().SourcePinAsync(applicationId, actorId, groups, attachmentId,
            cancellationToken, pin);
        if (source.Outcome != AttachmentOutcome.Ok || source.Sha256 is null
            || source.MayanDocumentId is not { } documentId || source.MayanFileId is not { } fileId
            || source.MayanVersionId is not { } versionId)
            return null;
        return new EmailApprovalBinding(recordId, field, attachmentId, source.Sha256, documentId, fileId,
            versionId);
    }

    public async Task<EmailApprovalSourceStatus> ValidateEmailApprovalAsync(Guid applicationId, Guid taskId,
        Guid approverId, int assignmentRevision, EmailApprovalBinding binding,
        CancellationToken cancellationToken = default)
    {
        var partner = await PartnerResolver().ResolveAsync(applicationId, approverId, [], cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, approverId, partner,
            async conn =>
            {
                var row = await ReadStepAsync(conn, null, applicationId, taskId, approverId, [], false,
                    cancellationToken);
                if (row is null) return EmailApprovalSourceStatus.TaskNotOpen;
                if (!row.EmailApproval.Enabled || !row.Signature.Enabled)
                    return EmailApprovalSourceStatus.NotEnabled;
                if (row.AssigneeId != approverId || row.AssignmentRole is not null)
                    return EmailApprovalSourceStatus.ApproverChanged;
                if (row.Revision != assignmentRevision) return EmailApprovalSourceStatus.AssignmentChanged;
                if (row.State != "Pending") return EmailApprovalSourceStatus.TaskNotOpen;
                var form = await PinnedFormAsync(applicationId, row, cancellationToken);
                if (form is null) return EmailApprovalSourceStatus.SourceChanged;
                var field = row.Signature.Field!;
                var hidden = row.FieldAccess.Where(entry => entry.Value == StepFieldAccess.Hidden)
                    .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
                var formBinding = FormioSchema.Binding(form.Content);
                if (formBinding.Entity is null) return EmailApprovalSourceStatus.SourceChanged;
                if (!await Access().CanAsync(applicationId, approverId, [], "read",
                        $"{formBinding.Entity}.{field}", cancellationToken))
                    return EmailApprovalSourceStatus.SourceChanged;
                if (binding.RecordId != row.RecordId) return EmailApprovalSourceStatus.SourceChanged;
                var pin = new TaskAttachmentPin(binding.RecordId, field, hidden);
                var check = await Records().CheckEmailApprovalSourceAsync(applicationId, approverId, [],
                    formBinding.Entity, binding.RecordId, field, binding.AttachmentId,
                    binding.SourceSha256, binding.MayanDocumentId, binding.MayanFileId,
                    binding.MayanVersionId, pin, cancellationToken: cancellationToken);
                return check switch
                {
                    RecordSourceOutcome.Ok => EmailApprovalSourceStatus.Ok,
                    RecordSourceOutcome.Unavailable => EmailApprovalSourceStatus.Unavailable,
                    _ => EmailApprovalSourceStatus.SourceChanged,
                };
            });
    }

    public async Task<AdminEnrollmentStarted> StartAdminTotpEnrollmentAsync(Guid applicationId,
        Guid userId, Guid adminId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null)
    {
        var service = EmailService();
        if (service is null || approvalEmailSender is null)
            throw new InvalidOperationException("Email approval enrollment is not configured.");
        var baseUrl = await ApprovalBaseUrlForAsync(applicationId, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(
                "EmailApproval:BaseUrl must be an absolute https base URL.");
        var language = "en";
        var preferenceStore = preferences?.Invoke();
        if (preferenceStore is not null)
        {
            var stored = await preferenceStore.GetLanguageAsync(userId, cancellationToken);
            if (stored is "ar" or "en") language = stored;
        }
        var started = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                var tx = ApplicationScope.Current?.Transaction
                    ?? throw new InvalidOperationException("The enrollment transaction is missing.");
                var enrollment = await service.StartAdminEnrollmentTxAsync(conn, tx, userId,
                    applicationId, adminId, cancellationToken, audit);
                var setupUrl = $"{baseUrl.Trim().TrimEnd('/')}/sign/enroll/{enrollment.SetupToken}";
                await approvalEmailSender.SendEnrollmentEmailAsync(userId, setupUrl, language,
                    enrollment.Revision, cancellationToken);
                return enrollment;
            });
        return new AdminEnrollmentStarted(started.Revision, started.ExpiresAt);
    }

    public async Task<EmailApprovalReceipt?> GetEmailApprovalReceiptAsync(Guid applicationId, Guid taskId,
        Guid approverId, CancellationToken cancellationToken = default)
    {
        string? outcome = null;
        DateTimeOffset? completedAt = null;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var read = new NpgsqlCommand(
                    """
                    SELECT state, outcome, completed_by, completed_at
                    FROM workflows.human_tasks
                    WHERE application_id = $1 AND id = $2
                    """, conn);
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(taskId);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken)
                    && reader.GetString(0) == "Completed"
                    && !reader.IsDBNull(2) && reader.GetGuid(2) == approverId
                    && !reader.IsDBNull(1) && !reader.IsDBNull(3))
                {
                    outcome = reader.GetString(1);
                    completedAt = reader.GetFieldValue<DateTimeOffset>(3);
                }
                return 0;
            });
        if (outcome is null || completedAt is null) return null;
        var reject = string.Equals(outcome, HumanTaskOutcomes.Reject, StringComparison.OrdinalIgnoreCase);
        var record = reject ? null : await Signatures()?.GetRecordAsync(applicationId, taskId, outcome,
            cancellationToken);
        return new EmailApprovalReceipt(applicationId, taskId, outcome, reject ? "reject" : "approve",
            completedAt.Value, approverId, record?.Method, record?.OriginalSha256, record?.SignedSha256,
            record?.SignedDocumentId, record?.SignedFileId, reject ? $"human_task:{taskId}:comment" : null);
    }

    // Under the locked task row: the link's bound source is still the authorized completion
    // source for both Approve and Reject, before the token or outcome commits (T16).
    private async Task<bool> EmailApprovalSourceMatchesAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, StepRow locked, EmailApprovalDecision decision,
        ApplicationTransaction tx, CancellationToken cancellationToken)
    {
        var binding = decision.Binding;
        if (!locked.EmailApproval.Enabled || !locked.Signature.Enabled
            || locked.AssigneeId != actorId || locked.AssignmentRole is not null
            || locked.Revision != decision.AssignmentRevision || locked.State != "Pending"
            || locked.RecordId != binding.RecordId
            || !string.Equals(locked.Signature.Field, binding.Field, StringComparison.Ordinal))
            return false;
        var form = await PinnedFormAsync(applicationId, locked, cancellationToken);
        if (form is null) return false;
        var formBinding = FormioSchema.Binding(form.Content);
        if (formBinding.Entity is null) return false;
        var hidden = locked.FieldAccess.Where(entry => entry.Value == StepFieldAccess.Hidden)
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (hidden.Contains(binding.Field)
            || !await Access().CanAsync(applicationId, actorId, groups, "read",
                $"{formBinding.Entity}.{binding.Field}", cancellationToken))
            return false;
        var pin = new TaskAttachmentPin(binding.RecordId, binding.Field, hidden);
        // Inside the decision transaction: Records takes the Record's advisory lock and checks
        // the field Attachment and immutable source; the lock lives until this commit, so an
        // ordinary Record Attachment update cannot land between the check and token consumption.
        var check = await Records().CheckEmailApprovalSourceAsync(applicationId, actorId, groups,
            formBinding.Entity, binding.RecordId, binding.Field, binding.AttachmentId,
            binding.SourceSha256, binding.MayanDocumentId, binding.MayanFileId,
            binding.MayanVersionId, pin, tx, cancellationToken);
        tx.SetRole("egx_workflows");
        return check == RecordSourceOutcome.Ok;
    }

    private static async Task<bool> ConsumeEmailApprovalAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid applicationId, Guid taskId, Guid actorId, int revision, string outcome,
        EmailApprovalDecision decision, CancellationToken cancellationToken)
    {
        if (decision.AssignmentRevision != revision) return false;
        // The exact ticket must still exist for this token/task/approver, not be rotated or
        // revoked, and not have passed its wall-clock expiry before the outcome commits.
        await using (var ticket = new NpgsqlCommand(
            """
            SELECT id FROM email.approval_tickets
            WHERE id = $1 AND token_id = $2 AND token_hash = $3
              AND application_id = $4 AND human_task_id = $5 AND approver_id = $6
              AND invalidated_at IS NULL AND expires_at > clock_timestamp()
            FOR UPDATE
            """, conn, tx))
        {
            ticket.Parameters.AddWithValue(decision.TicketId);
            ticket.Parameters.AddWithValue(decision.TokenId);
            ticket.Parameters.AddWithValue(decision.TokenHash);
            ticket.Parameters.AddWithValue(applicationId);
            ticket.Parameters.AddWithValue(taskId);
            ticket.Parameters.AddWithValue(actorId);
            if (await ticket.ExecuteScalarAsync(cancellationToken) is not Guid) return false;
        }
        await using (var consume = new NpgsqlCommand(
            """
            UPDATE email.approval_tokens
            SET consumed_at = now(), consumed_outcome = $5, consumed_ticket_id = $6
            WHERE id = $1 AND application_id = $2 AND human_task_id = $3 AND approver_id = $4
              AND assignment_revision = $7 AND token_hash = $8
              AND record_id = $9 AND field = $10 AND attachment_id = $11 AND source_sha256 = $12
              AND mayan_document_id = $13 AND mayan_file_id = $14 AND mayan_version_id = $15
              AND consumed_at IS NULL AND invalidated_at IS NULL AND expires_at > clock_timestamp()
            """, conn, tx))
        {
            consume.Parameters.AddWithValue(decision.TokenId);
            consume.Parameters.AddWithValue(applicationId);
            consume.Parameters.AddWithValue(taskId);
            consume.Parameters.AddWithValue(actorId);
            consume.Parameters.AddWithValue(outcome);
            consume.Parameters.AddWithValue(decision.TicketId);
            consume.Parameters.AddWithValue(decision.AssignmentRevision);
            consume.Parameters.AddWithValue(decision.TokenHash);
            consume.Parameters.AddWithValue(decision.Binding.RecordId);
            consume.Parameters.AddWithValue(decision.Binding.Field);
            consume.Parameters.AddWithValue(decision.Binding.AttachmentId);
            consume.Parameters.AddWithValue(decision.Binding.SourceSha256);
            consume.Parameters.AddWithValue(decision.Binding.MayanDocumentId);
            consume.Parameters.AddWithValue(decision.Binding.MayanFileId);
            consume.Parameters.AddWithValue(decision.Binding.MayanVersionId);
            if (await consume.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var tickets = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = coalesce(invalidated_at, now()),
                invalidation_reason = coalesce(invalidation_reason, 'decision'),
                decided_at = CASE WHEN id = $2 THEN coalesce(decided_at, now()) ELSE decided_at END
            WHERE token_id = $1 AND (invalidated_at IS NULL OR id = $2)
            """, conn, tx))
        {
            tickets.Parameters.AddWithValue(decision.TokenId);
            tickets.Parameters.AddWithValue(decision.TicketId);
            await tickets.ExecuteNonQueryAsync(cancellationToken);
        }
        return true;
    }

    private static async Task InvalidateEmailApprovalForTaskAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid taskId, string reason,
        CancellationToken cancellationToken)
    {
        await using (var tokens = new NpgsqlCommand(
            """
            UPDATE email.approval_tokens
            SET invalidated_at = now(), invalidation_reason = $3
            WHERE application_id = $1 AND human_task_id = $2
              AND consumed_at IS NULL AND invalidated_at IS NULL
            """, conn, transaction))
        {
            tokens.Parameters.AddWithValue(applicationId);
            tokens.Parameters.AddWithValue(taskId);
            tokens.Parameters.AddWithValue(reason);
            await tokens.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var tickets = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = coalesce(invalidated_at, now()),
                invalidation_reason = coalesce(invalidation_reason, $3)
            WHERE application_id = $1 AND human_task_id = $2 AND invalidated_at IS NULL
            """, conn, transaction))
        {
            tickets.Parameters.AddWithValue(applicationId);
            tickets.Parameters.AddWithValue(taskId);
            tickets.Parameters.AddWithValue(reason);
            await tickets.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var deliveries = new NpgsqlCommand(
            """
            UPDATE email.email_deliveries
            SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                images_cipher = NULL
            WHERE state = 'Pending'
              AND token_id IN (SELECT id FROM email.approval_tokens
                               WHERE application_id = $1 AND human_task_id = $2)
            """, conn, transaction))
        {
            deliveries.Parameters.AddWithValue(applicationId);
            deliveries.Parameters.AddWithValue(taskId);
            await deliveries.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private IRecords Records() => records ?? throw new InvalidOperationException(
        "The Records module is required to complete a Human Task step (ADR-0001).");

    private ISubmissions Submissions() => submissions ?? throw new InvalidOperationException(
        "The Records module is required to freeze a Submission Point (ADR-0029).");

    private IApplications Applications() => applications ?? throw new InvalidOperationException(
        "The Applications module is required to read a step's pinned Form (ADR-0006).");

    private IAccess Access() => access ?? throw new InvalidOperationException(
        "The Access module is required to list a step's writable fields (ADR-0047).");

    private IAttachments Attachments() => attachments?.Invoke() ?? throw new InvalidOperationException(
        "The Records module's Attachments are required for a task-scoped Attachment request (ADR-0059).");

    private IPartnerScope PartnerResolver() => partnerScope ?? throw new InvalidOperationException(
        "The Access module is required to resolve the caller's Partner scope (ADR-0022).");

    private string AppConnectionString() => appConnectionString?.Invoke() ?? throw new InvalidOperationException(
        "Applications:AppConnectionString is required to commit a step's record and completion together (ADR-0053).");

    private sealed record StepRow(Guid Id, Guid ApplicationId, string Name, string State, int Revision,
        string AssignmentRule, Guid? AssigneeId, string? AssignmentRole, Guid? ClaimedBy, string? Outcome,
        Guid? CompletedBy, DateTimeOffset? CompletedAt, Guid[] Excluded, string? EscalationRole,
        string? FormKey, int? FormVersion, Guid? RecordId, string[] AllowedOutcomes, bool Member, bool RoleHolder,
        bool SubmissionPoint, string[] CommentRequiredOutcomes,
        IReadOnlyDictionary<string, string> FieldAccess, bool EscalationRoleHolder,
        SignatureStepSnapshot Signature, EmailApprovalStepSnapshot EmailApproval);

    private static async Task<StepRow?> ReadStepAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups, bool lockRow,
        CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand(
            $"""
            SELECT task.id, task.application_id, task.name, task.state, task.revision, task.assignment_rule,
                   task.assignee_id, task.assignment_role, task.claimed_by, task.outcome, task.completed_by,
                   task.completed_at, task.excluded_actor_ids, task.escalation_role, task.form_key,
                   task.form_version, task.record_id, task.allowed_outcomes,
                   EXISTS (SELECT 1 FROM access.application_memberships
                           WHERE application_id = $1 AND user_id = $2),
                   EXISTS (SELECT 1 FROM access.role_grants g
                           WHERE g.application_id = task.application_id
                             AND g.role_name = task.assignment_role
                             AND ((g.grantee_type = 'user' AND g.grantee = $2::text)
                               OR (g.grantee_type = 'group' AND g.grantee = ANY($4)))),
                   task.submission_point, task.comment_required_outcomes, task.field_access::text,
                   EXISTS (SELECT 1 FROM access.role_grants g
                           WHERE g.application_id = task.application_id
                             AND g.role_name = task.escalation_role
                             AND ((g.grantee_type = 'user' AND g.grantee = $2::text)
                               OR (g.grantee_type = 'group' AND g.grantee = ANY($4)))),
                   task.signature::text, task.email_approval::text
            FROM workflows.human_tasks task
            WHERE task.application_id = $1 AND task.id = $3
            {(lockRow ? "FOR UPDATE" : "")}
            """, conn, transaction);
        read.Parameters.AddWithValue(applicationId);
        read.Parameters.AddWithValue(actorId);
        read.Parameters.AddWithValue(taskId);
        read.Parameters.AddWithValue(groups.ToArray());
        await using var row = await read.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;
        return new StepRow(
            row.GetGuid(0), row.GetGuid(1), row.GetString(2), row.GetString(3), row.GetInt32(4),
            row.GetString(5), row.IsDBNull(6) ? null : row.GetGuid(6),
            row.IsDBNull(7) ? null : row.GetString(7), row.IsDBNull(8) ? null : row.GetGuid(8),
            row.IsDBNull(9) ? null : row.GetString(9), row.IsDBNull(10) ? null : row.GetGuid(10),
            row.IsDBNull(11) ? null : row.GetFieldValue<DateTimeOffset>(11),
            (Guid[])row.GetValue(12), row.IsDBNull(13) ? null : row.GetString(13),
            row.IsDBNull(14) ? null : row.GetString(14), row.IsDBNull(15) ? null : row.GetInt32(15),
            row.IsDBNull(16) ? null : row.GetGuid(16), (string[])row.GetValue(17),
            row.GetBoolean(18), row.GetBoolean(19), row.GetBoolean(20), (string[])row.GetValue(21),
            JsonSerializer.Deserialize<Dictionary<string, string>>(row.GetString(22)) ?? [], row.GetBoolean(23),
            SignatureJson.Parse(row.IsDBNull(24) ? null : row.GetString(24)),
            EmailApprovalJson.Parse(row.IsDBNull(25) ? null : row.GetString(25)));
    }

    // The cross-Application Task Inbox: the actor's Memberships are read through the
    // named own_memberships policy, then each Application is queried under its own scope so
    // RLS (not a forgotten filter) is what keeps another Application's tasks out.
    public async Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        Guid? applicationId = null, int take = 50, int skip = 0, string? state = null,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var membership = await ApplicationScope.RunAsync(ConnectionString(), null, actorId, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT application_id FROM access.application_memberships WHERE user_id = $1
                UNION
                SELECT application_id FROM access.group_memberships WHERE group_name = ANY($2)
                ORDER BY application_id
                """,
                conn);
            cmd.Parameters.AddWithValue(actorId);
            cmd.Parameters.AddWithValue(groups.ToArray());
            var ids = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetGuid(0));
            return ids;
        }, groups);

        var tasks = new List<HumanTaskInfo>();
        foreach (var memberOf in membership
                     .Where(id => applicationId is null || id == applicationId.Value))
        {
            var partner = await PartnerResolver().ResolveAsync(memberOf, actorId, groups, cancellationToken);
            tasks.AddRange(await ApplicationScope.RunAsync(ConnectionString(), memberOf, actorId, partner,
                async conn =>
                {
                    await using var cmd = new NpgsqlCommand(
                        """
                        SELECT id, application_id, name, revision, state, assignment_rule,
                               assignee_id, assignment_role, claimed_by, form_key, form_version, record_id,
                               on_behalf_of, due_at
                        FROM workflows.human_tasks task
                        WHERE ((task.assignment_role IS NULL AND task.assignee_id = $1
                               AND task.state = 'Pending'
                               AND NOT ($1 = ANY(task.excluded_actor_ids)))
                           OR (task.assignment_role IS NOT NULL
                               AND NOT ($1 = ANY(task.excluded_actor_ids))
                               AND ((task.state = 'Queued' AND EXISTS (
                                        SELECT 1 FROM access.role_grants g
                                        WHERE g.application_id = task.application_id
                                          AND g.role_name = task.assignment_role
                                          AND ((g.grantee_type = 'user' AND g.grantee = $1::text)
                                            OR (g.grantee_type = 'group' AND g.grantee = ANY($2)))))
                                 OR (task.state = 'Claimed' AND task.claimed_by = $1)))
                           OR (task.state = 'Escalated' AND task.escalation_role IS NOT NULL AND EXISTS (
                                SELECT 1 FROM access.role_grants g
                                WHERE g.application_id = task.application_id
                                  AND g.role_name = task.escalation_role
                                  AND ((g.grantee_type = 'user' AND g.grantee = $1::text)
                                    OR (g.grantee_type = 'group' AND g.grantee = ANY($2))))))
                          AND ($3::text IS NULL OR task.state = $3)
                        ORDER BY task.id
                        """, conn);
                    cmd.Parameters.AddWithValue(actorId);
                    cmd.Parameters.AddWithValue(groups.ToArray());
                    cmd.Parameters.AddWithValue(state is null ? DBNull.Value : state);
                    var rows = new List<HumanTaskInfo>();
                    // The Record page link needs the Entity; it is the pinned Form's binding,
                    // resolved once per Form Version (#239).
                    var entities = new Dictionary<(string, int), string?>();
                    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var formKey = reader.IsDBNull(9) ? null : reader.GetString(9);
                        int? formVersion = reader.IsDBNull(10) ? null : reader.GetInt32(10);
                        string? entity = null;
                        if (applications is not null && formKey is not null && formVersion is { } version)
                        {
                            if (!entities.TryGetValue((formKey, version), out entity))
                            {
                                var form = await Applications().GetDefinitionVersionAsync(memberOf,
                                    DefinitionKind.Form, formKey, version, cancellationToken);
                                entity = form is null ? null : FormioSchema.Binding(form.Content).Entity;
                                entities[(formKey, version)] = entity;
                            }
                        }
                        rows.Add(new HumanTaskInfo(
                            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3),
                            reader.GetString(4), reader.GetString(5),
                            reader.IsDBNull(6) ? null : reader.GetGuid(6),
                            reader.IsDBNull(7) ? null : reader.GetString(7),
                            reader.IsDBNull(8) ? null : reader.GetGuid(8),
                            reader.IsDBNull(11) ? null : reader.GetGuid(11), entity,
                            OnBehalfOf: reader.IsDBNull(12) ? null : reader.GetGuid(12),
                            DueAt: reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13)));
                    }
                    return rows;
                }));
        }

        return tasks.Skip(skip).Take(take).ToList();
    }

    public async Task<IReadOnlyList<HumanTaskInfo>> ListTasksAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid? assigneeId, string? state,
        IReadOnlyCollection<Guid>? taskIds = null, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken);
        var tasks = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, application_id, name, revision, state, assignment_rule,
                       assignee_id, assignment_role, claimed_by, on_behalf_of, due_at
                FROM workflows.human_tasks
                WHERE ($1::uuid IS NULL OR assignee_id = $1 OR claimed_by = $1)
                  AND ($2::text IS NULL OR state = $2)
                  AND ($3::uuid[] IS NULL OR id = ANY($3))
                ORDER BY name, id
                """, conn);
            cmd.Parameters.AddWithValue(assigneeId is null ? DBNull.Value : assigneeId.Value);
            cmd.Parameters.AddWithValue(state is null ? DBNull.Value : state);
            cmd.Parameters.AddWithValue(taskIds is null ? DBNull.Value : taskIds.ToArray());
            var rows = new List<HumanTaskInfo>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new HumanTaskInfo(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetString(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetGuid(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8),
                    OnBehalfOf: reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    DueAt: reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10)));
            return (IReadOnlyList<HumanTaskInfo>)rows;
        });
        return tasks;
    }

    public async Task<AssignableRoleHolders?> ListAssignableHoldersAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, string? role,
        CancellationToken cancellationToken = default)
    {
        var partner = await PartnerResolver().ResolveAsync(applicationId, actorId, groups ?? [], cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            string? taskRole;
            var excluded = new List<Guid>();
            await using (var cmd = new NpgsqlCommand(
                """
                SELECT assignment_role, assignee_id, claimed_by, excluded_actor_ids
                FROM workflows.human_tasks
                WHERE application_id = $1 AND id = $2
                """, conn))
            {
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(taskId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return null;
                taskRole = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (!reader.IsDBNull(1)) excluded.Add(reader.GetGuid(1));
                if (!reader.IsDBNull(2)) excluded.Add(reader.GetGuid(2));
                excluded.AddRange((Guid[])reader.GetValue(3));
            }
            var effectiveRole = role ?? taskRole;
            IReadOnlyList<Guid> holders = effectiveRole is null
                ? []
                : await RoleHolderIdsAsync(conn, applicationId, effectiveRole, excluded.ToArray(), cancellationToken);
            return new AssignableRoleHolders(taskRole, effectiveRole, holders);
        });
    }

    public async Task<HumanTaskActionResult> ForceReleaseTaskAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, int revision,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId,
            await PartnerResolver().ResolveAsync(applicationId, actorId, groups ?? [], cancellationToken),
            async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                WITH released AS (
                    UPDATE workflows.human_tasks
                    SET claimed_by = NULL, claimed_at = NULL, state = 'Queued', revision = revision + 1
                    WHERE application_id = $1 AND id = $2 AND revision = $3 AND state = 'Claimed'
                    RETURNING application_id, id, revision
                ), logged AS (
                    INSERT INTO workflows.human_task_events (application_id, human_task_id, event, actor_id)
                    SELECT application_id, id, 'force_released', $4 FROM released
                    RETURNING 1
                )
                SELECT revision FROM released
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(taskId);
            cmd.Parameters.AddWithValue(revision);
            cmd.Parameters.AddWithValue(actorId);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is int released)
                return new HumanTaskActionResult(TaskActionStatus.Applied, released, State: "Queued");

            await using var current = new NpgsqlCommand(
                "SELECT revision FROM workflows.human_tasks WHERE application_id = $1 AND id = $2", conn);
            current.Parameters.AddWithValue(applicationId);
            current.Parameters.AddWithValue(taskId);
            return await current.ExecuteScalarAsync(cancellationToken) is int now
                ? new HumanTaskActionResult(TaskActionStatus.StaleRevision, now)
                : new HumanTaskActionResult(TaskActionStatus.NotFound, 0);
        });

    private enum TaskActionKind { Claim, Release }

    // The exclusion is meaningful only for someone who could otherwise act on this task:
    // its named assignee, its claimer, or a holder of its Assignment Role. A random member
    // is denied as usual and does not learn the rule.
    private static bool IsExcludedActor(Guid[] excludedActors, Guid actorId, Guid? assigneeId,
        Guid? claimedById, bool roleHolder) =>
        excludedActors.Contains(actorId) && (assigneeId == actorId || claimedById == actorId || roleHolder);

    private static async Task<HumanTaskActionResult> ReadFailureAsync(NpgsqlConnection conn,
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups, int revision,
        TaskActionKind kind, CancellationToken cancellationToken)
    {
        string state;
        int currentRevision;
        Guid? claimedBy, assignee;
        bool roleHolder;
        Guid[] excluded;
        string? assignmentRole, escalationRole;
        await using (var read = new NpgsqlCommand(
            """
            SELECT state, revision, claimed_by, excluded_actor_ids, assignee_id,
                   EXISTS (SELECT 1 FROM access.role_grants g
                           WHERE g.application_id = task.application_id
                             AND g.role_name = task.assignment_role
                             AND ((g.grantee_type = 'user' AND g.grantee = $3::text)
                               OR (g.grantee_type = 'group' AND g.grantee = ANY($4)))),
                   assignment_role, escalation_role
            FROM workflows.human_tasks task
            WHERE task.application_id = $1 AND task.id = $2
            """, conn))
        {
            read.Parameters.AddWithValue(applicationId);
            read.Parameters.AddWithValue(taskId);
            read.Parameters.AddWithValue(actorId.ToString());
            read.Parameters.AddWithValue(groups.ToArray());
            await using var row = await read.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken))
                return new HumanTaskActionResult(TaskActionStatus.NotFound, 0);
            state = row.GetString(0);
            currentRevision = row.GetInt32(1);
            claimedBy = row.IsDBNull(2) ? null : row.GetGuid(2);
            excluded = (Guid[])row.GetValue(3);
            assignee = row.IsDBNull(4) ? null : row.GetGuid(4);
            roleHolder = row.GetBoolean(5);
            assignmentRole = row.IsDBNull(6) ? null : row.GetString(6);
            escalationRole = row.IsDBNull(7) ? null : row.GetString(7);
        }

        if (kind == TaskActionKind.Claim && state == "Claimed" && claimedBy == actorId)
            return new HumanTaskActionResult(TaskActionStatus.Applied, currentRevision);
        // An excluded person who would otherwise be eligible gets the distinct-actor
        // refusal and it is kept in the task history on every path (ADR-0049).
        if (kind == TaskActionKind.Claim && state != "Completed"
            && IsExcludedActor(excluded, actorId, assignee, claimedBy, roleHolder))
        {
            await RecordRefusalAsync(conn, applicationId, taskId, actorId, cancellationToken);
            // Eligibility can shrink after creation (a holder loses Membership or the
            // role). The excluded holder's attempt is the moment to notice that nobody
            // else can act, and escalate rather than leave the task hidden (ADR-0049).
            if (state == "Queued" && assignmentRole is not null && escalationRole is not null
                && !await RoleHasKnownEligibleHolderAsync(conn, applicationId, assignmentRole, excluded,
                    cancellationToken))
            {
                var escalatedRevision = await EscalateTaskAsync(conn, applicationId, taskId,
                    cancellationToken);
                return new HumanTaskActionResult(TaskActionStatus.Excluded,
                    escalatedRevision ?? currentRevision);
            }
            return new HumanTaskActionResult(TaskActionStatus.Excluded, currentRevision);
        }
        // A racer whose revision is stale lost the queue state (another holder claimed it);
        // 409 makes the browser refresh instead of a 403 that hides the reason (#177).
        if (kind == TaskActionKind.Claim && state != "Queued")
            return currentRevision != revision
                ? new HumanTaskActionResult(TaskActionStatus.StaleRevision, currentRevision)
                : new HumanTaskActionResult(TaskActionStatus.Denied, currentRevision);
        return currentRevision != revision
            ? new HumanTaskActionResult(TaskActionStatus.StaleRevision, currentRevision)
            : new HumanTaskActionResult(TaskActionStatus.Denied, currentRevision);
    }

    // ADR-0048: the newest open delegation for the named assignee, but only while the
    // delegate still has a Membership and the direct Application Role grant. Anything else
    // leaves the task with the delegator exactly as before.
    private sealed record ActiveDelegation(Guid DelegatorId, Guid DelegateId);

    private static async Task<ActiveDelegation?> ActiveDelegationAsync(NpgsqlConnection conn,
        Guid applicationId, Guid delegatorId, DateOnly today, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT d.delegator_id, d.delegate_id
            FROM access.delegations d
            WHERE d.application_id = $1 AND d.delegator_id = $2
              AND d.revoked_at IS NULL AND d.from_date <= $3 AND d.to_date >= $3
              AND EXISTS (SELECT 1 FROM access.application_memberships m
                          WHERE m.application_id = d.application_id AND m.user_id = d.delegate_id)
              AND EXISTS (SELECT 1 FROM access.role_grants g
                          WHERE g.application_id = d.application_id AND g.role_name = d.role_name
                            AND g.grantee_type = 'user' AND g.grantee = d.delegate_id::text)
            ORDER BY d.created_at DESC, d.id DESC
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(delegatorId);
        cmd.Parameters.AddWithValue(today);
        await using var row = await cmd.ExecuteReaderAsync(cancellationToken);
        return await row.ReadAsync(cancellationToken)
            ? new ActiveDelegation(row.GetGuid(0), row.GetGuid(1))
            : null;
    }

    // The people who already acted on the configured earlier steps of this Workflow
    // Instance. Completed Human Tasks are the platform's record of who acted on a step;
    // any outcome counts, because the person did act.
    private static async Task<Guid[]> ActorsOfEarlierStepsAsync(NpgsqlConnection conn, Guid applicationId,
        string workflowInstanceId, string[] activityIds, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT COALESCE(array_agg(DISTINCT actor_id) FILTER (WHERE actor_id IS NOT NULL), '{}'::uuid[])
            FROM workflows.human_tasks task
            CROSS JOIN LATERAL unnest(ARRAY[task.completed_by, task.on_behalf_of]) AS actor_id
            WHERE task.application_id = $1 AND task.workflow_instance_id = $2
              AND task.activity_id = ANY($3) AND task.state = 'Completed'
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(workflowInstanceId);
        cmd.Parameters.AddWithValue(activityIds);
        return (Guid[])(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task InsertTimerAsync(NpgsqlConnection conn, Guid applicationId, Guid taskId,
        string kind, DateTimeOffset fireAt, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO workflows.human_task_timers (id, application_id, human_task_id, kind, fire_at)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (human_task_id, kind, fire_at) DO NOTHING
            """, conn);
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(taskId);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(fireAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // #82: the queue's direct user grantees, the holders the platform can name without a
    // directory group-members call. A group grant's holders are checked at claim time and
    // are not notified by name; #166's directory API exposes no group members.
    internal static async Task<IReadOnlyList<Guid>> RoleHolderIdsAsync(NpgsqlConnection conn, Guid applicationId,
        string role, Guid[] excludedActors, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT g.grantee::uuid
            FROM access.role_grants g
            JOIN access.application_memberships m
              ON m.application_id = g.application_id AND m.user_id::text = g.grantee
            WHERE g.application_id = $1 AND g.role_name = $2
              AND g.grantee_type = 'user' AND NOT (g.grantee = ANY($3))
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(role);
        cmd.Parameters.AddWithValue(excludedActors.Select(id => id.ToString()).ToArray());
        var holders = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            holders.Add(reader.GetGuid(0));
        return holders;
    }

    // A role still has a possible actor unless every known holder is excluded. Group
    // grants stay eligible here because directory membership is not stored in the
    // platform; their holders are checked at claim time instead.
    private static async Task<bool> RoleHasKnownEligibleHolderAsync(NpgsqlConnection conn, Guid applicationId,
        string role, Guid[] excludedActors, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM access.role_grants g
                           WHERE g.application_id = $1 AND g.role_name = $2
                             AND g.grantee_type = 'group')
                OR EXISTS (SELECT 1 FROM access.role_grants g
                           JOIN access.application_memberships m
                             ON m.application_id = g.application_id AND m.user_id::text = g.grantee
                           WHERE g.application_id = $1 AND g.role_name = $2
                             AND g.grantee_type = 'user'
                             AND NOT (g.grantee = ANY($3)))
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(role);
        cmd.Parameters.AddWithValue(excludedActors.Select(id => id.ToString()).ToArray());
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int?> EscalateTaskAsync(NpgsqlConnection conn, Guid applicationId, Guid taskId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            WITH escalated AS (
                UPDATE workflows.human_tasks
                SET state = 'Escalated', revision = revision + 1
                WHERE application_id = $1 AND id = $2 AND state = 'Queued'
                RETURNING application_id, id, revision, escalation_role
            ), logged AS (
                INSERT INTO workflows.human_task_events
                    (application_id, human_task_id, event, to_role)
                SELECT application_id, id, 'escalated', escalation_role FROM escalated
                RETURNING 1
            )
            SELECT revision FROM escalated
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(taskId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is int revision ? revision : null;
    }

    private static async Task RecordRefusalAsync(NpgsqlConnection conn, Guid applicationId, Guid taskId,
        Guid actorId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO workflows.human_task_events (application_id, human_task_id, event, actor_id)
            VALUES ($1, $2, 'refused', $3)
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(taskId);
        cmd.Parameters.AddWithValue(actorId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private string ConnectionString() => resolved ??= connectionString();
}

internal static class SignatureJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialize(SignatureStepSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, Options);

    public static SignatureStepSnapshot Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return SignatureStepSnapshot.Disabled;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("enabled", out var enabled)
                || enabled.ValueKind != JsonValueKind.True)
                return SignatureStepSnapshot.Disabled;
            var field = root.TryGetProperty("field", out var fieldElement)
                && fieldElement.ValueKind == JsonValueKind.String ? fieldElement.GetString() : null;
            var methods = root.TryGetProperty("methods", out var methodsElement)
                && methodsElement.ValueKind == JsonValueKind.Array
                ? methodsElement.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!)
                    .Where(SignatureMethods.IsValid)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
                : [];
            if (methods.Length == 0) methods = [.. SignatureMethods.All];
            var mode = root.TryGetProperty("placementMode", out var modeElement)
                && modeElement.ValueKind == JsonValueKind.String
                && SignaturePlacements.IsValidMode(modeElement.GetString())
                ? modeElement.GetString()!
                : SignaturePlacements.Tap;
            int? page = root.TryGetProperty("page", out var pageElement)
                && pageElement.ValueKind == JsonValueKind.Number && pageElement.TryGetInt32(out var p)
                ? p : null;
            double? x = root.TryGetProperty("x", out var xElement)
                && xElement.ValueKind == JsonValueKind.Number && xElement.TryGetDouble(out var xv)
                ? xv : null;
            double? y = root.TryGetProperty("y", out var yElement)
                && yElement.ValueKind == JsonValueKind.Number && yElement.TryGetDouble(out var yv)
                ? yv : null;
            return new SignatureStepSnapshot(true, field, methods, mode, page, x, y);
        }
        catch (JsonException)
        {
            return SignatureStepSnapshot.Disabled;
        }
    }
}

public static partial class WorkflowsModuleRegistration
{
    public static IServiceCollection AddWorkflowsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString,
        Func<IServiceProvider, string?>? appConnectionString = null)
    {
        services.AddSingleton<IWorkflows>(sp => new WorkflowsModule(() => connectionString(sp),
            sp.GetService<IRecords>(), sp.GetService<IApplications>(), sp.GetService<IAccess>(),
            appConnectionString is null ? null : () => appConnectionString(sp),
            sp.GetService<IPartnerScope>(), sp.GetService<TimeProvider>(), sp.GetService<IOutbox>(),
            sp.GetService<IAudit>(), sp.GetService<ISubmissions>(), () => sp.GetService<IAttachments>(),
            () => sp.GetService<ISignatures>(), sp.GetService<EmailApprovals>(),
            sp.GetService<ApprovalEmailSender>(),
            () => sp.GetService<IConfiguration>()?["EmailApproval:BaseUrl"],
            () => sp.GetService<IUserPreferencesStore>()));
        // #239: the Record page's history. The Partner scope resolves the caller per request.
        services.AddSingleton<IWorkflowHistory>(sp =>
            new WorkflowHistory(() => connectionString(sp), sp.GetRequiredService<IPartnerScope>()));
        // #249: the Record Activities' one transaction: Records' write, its audit row and the
        // idempotent outcome row commit together, as egx_app so both module roles switch
        // inside it (ADR-0053).
        services.AddSingleton<IRecordActivities>(sp => new RecordActivities(
            appConnectionString is null
                ? () => throw new InvalidOperationException(
                    "Applications:AppConnectionString is required (Record Activities, ADR-0053).")
                : () => appConnectionString(sp)!,
            sp.GetRequiredService<IRecords>(), sp.GetRequiredService<IApplications>()));
        // #178: one instance serves the API's reserve/list and the worker's claim/sweep/cron.
        services.AddSingleton(sp => new EntryPointStarts(() => connectionString(sp),
            appConnectionString is null ? null : () => appConnectionString(sp),
            sp.GetService<IRecords>(), sp.GetService<IApplications>(), sp.GetService<IAccess>(),
            sp.GetService<IPartnerScope>(), sp.GetService<PluginRegistry>(), sp));
        services.AddSingleton<IEntryPointStarts>(sp => sp.GetRequiredService<EntryPointStarts>());
        services.AddSingleton<IWorkflowStartProcessor>(sp => sp.GetRequiredService<EntryPointStarts>());
        services.AddSingleton<IEntryPointSchedule>(sp => sp.GetRequiredService<EntryPointStarts>());
        // #74: the worker claims the Admin's cancel requests and cancels in Elsa's tenant.
        services.AddSingleton<IWorkflowCancelProcessor>(sp =>
            new WorkflowCancelProcessor(connectionString(sp), sp));
        return services;
    }
}
