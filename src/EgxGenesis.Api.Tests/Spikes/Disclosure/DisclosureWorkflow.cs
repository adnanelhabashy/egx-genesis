using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;

namespace EgxGenesis.Api.Tests.Spikes.Disclosure;

// The Phase 0 thin Disclosure slice (issue #53): Preparer enters, Company Approver
// checks, EGX Examiner L1 then L2 examine. The platform never advances the Workflow
// itself; every transition happens because a completion committed a resume into the
// outbox and a worker resumed the bookmark (ADR-0013, gate P1).
public sealed class DisclosureWorkflow : WorkflowBase
{
    public const string DefinitionId = "DisclosureWorkflow";
    public const string FinishedStep = "finished";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = DefinitionId;
        builder.Name = "Disclosure thin slice";
        builder.Root = new Sequence
        {
            Activities =
            {
                new WaitForDisclosureStep(DisclosureSteps.CompanyApproval),
                new WaitForDisclosureStep(DisclosureSteps.ExaminerL1),
                new WaitForDisclosureStep(DisclosureSteps.ExaminerL2),
                new RecordDisclosureFinished(),
            },
        };
    }
}

public static class DisclosureSteps
{
    public const string Preparer = "preparer";
    public const string CompanyApproval = "company-approval";
    public const string ExaminerL1 = "examiner-l1";
    public const string ExaminerL2 = "examiner-l2";

    public const string Approve = "Approve";

    public static readonly string[] ApprovalSteps = [CompanyApproval, ExaminerL1, ExaminerL2];

    public static string RoleFor(string step) => step switch
    {
        Preparer => "Preparer",
        CompanyApproval => "Company Approver",
        ExaminerL1 or ExaminerL2 => "EGX Examiner",
        _ => throw new ArgumentException($"Unknown Disclosure step: {step}", nameof(step)),
    };

    public static string StateForStep(string step) => step switch
    {
        CompanyApproval => "WithCompanyApprover",
        ExaminerL1 => "WithExaminerL1",
        ExaminerL2 => "WithExaminerL2",
        _ => throw new ArgumentException($"Unknown Disclosure step: {step}", nameof(step)),
    };
}

public sealed class WaitForDisclosureStep : Activity
{
    public WaitForDisclosureStep()
    {
    }

    public WaitForDisclosureStep(string step) => Step = new Input<string>(step);

    public Input<string> Step { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var step = context.Get(Step) ?? throw new InvalidOperationException("The Disclosure step is required.");
        context.CreateBookmark(step, includeActivityInstanceId: false);
        var store = context.GetRequiredService<DisclosureStore>();
        var disclosureId = Guid.Parse(context.WorkflowExecutionContext.CorrelationId!);
        await store.OpenStepAsync(disclosureId, step);
    }
}

public sealed class RecordDisclosureFinished : CodeActivity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var store = context.GetRequiredService<DisclosureStore>();
        var disclosureId = Guid.Parse(context.WorkflowExecutionContext.CorrelationId!);
        await store.FinishAsync(disclosureId);
    }
}
