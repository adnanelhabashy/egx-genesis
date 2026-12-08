using EgxGenesis.Api.Tests.Spikes.Disclosure;

namespace EgxGenesis.Api.Tests.Spikes;

// Issue #53 acceptance criteria. The fixture runs two isolated hosts against one
// PostgreSQL database with outbound internet blocked (ADR-0010); every test below
// executes under that block.
public sealed class DisclosureSliceTests : IClassFixture<DisclosureCluster>
{
    private const string Preparer = "preparer.1";
    private const string Approver = "approver.1";
    private const string Examiner1 = "examiner.1";
    private const string Examiner2 = "examiner.2";

    private const string Draft = """{"title":"Q3 financial statements","amountEgp":1250000.50}""";

    private readonly DisclosureCluster cluster;

    public DisclosureSliceTests(DisclosureCluster cluster) => this.cluster = cluster;

    [Fact]
    public async Task Outbound_internet_is_blocked_on_both_hosts()
    {
        Assert.True(await cluster.OutboundBlockedAsync(cluster.HostA), "Host A can still reach the internet.");
        Assert.True(await cluster.OutboundBlockedAsync(cluster.HostB), "Host B can still reach the internet.");
    }

    [Fact]
    public async Task Preparer_to_Examiner_L2_completes_via_forms_on_two_hosts()
    {
        var (status, disclosureId) = await cluster.SubmitPreparerFormAsync(cluster.HostA, Preparer, Draft);
        Assert.Equal(201, status);
        var id = Assert.NotNull(disclosureId);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.CompanyApproval);
        Assert.Equal(200, (await cluster.SubmitApprovalFormAsync(cluster.HostB, Approver, DisclosureSteps.CompanyApproval, id)).Status);

        await cluster.WaitForPendingStepAsync(cluster.HostB, id, DisclosureSteps.ExaminerL1);
        Assert.Equal(200, (await cluster.SubmitApprovalFormAsync(cluster.HostA, Examiner1, DisclosureSteps.ExaminerL1, id)).Status);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.ExaminerL2);
        Assert.Equal(200, (await cluster.SubmitApprovalFormAsync(cluster.HostB, Examiner2, DisclosureSteps.ExaminerL2, id)).Status);

        var finished = await cluster.WaitForFinishedAsync(cluster.HostB, id);
        Assert.Equal("Finished", finished.State);

        // One recorded execution per step, in order; every form submit froze an immutable snapshot.
        Assert.Equal(
            [DisclosureSteps.CompanyApproval, DisclosureSteps.ExaminerL1, DisclosureSteps.ExaminerL2, DisclosureWorkflow.FinishedStep],
            (await cluster.EventsAsync(id)).Select(e => e.Step));
        Assert.Equal(4, await cluster.FormSubmissionCountAsync(id));
    }

    [Fact]
    public async Task The_same_flow_completes_via_step_endpoints_on_two_hosts()
    {
        var key = NewKey();
        var (status, disclosureId) = await cluster.StartViaEndpointAsync(
            cluster.HostA, cluster.Token(Preparer), Draft, key);
        Assert.Equal(201, status);
        var id = Assert.NotNull(disclosureId);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.CompanyApproval);
        Assert.Equal(200, (await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, """{"comment":"checked"}""", NewKey())).Status);

        await cluster.WaitForPendingStepAsync(cluster.HostB, id, DisclosureSteps.ExaminerL1);
        Assert.Equal(200, (await cluster.ApproveViaEndpointAsync(
            cluster.HostA, cluster.Token(Examiner1), id, DisclosureSteps.ExaminerL1, """{"comment":"ok"}""", NewKey())).Status);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.ExaminerL2);
        var (lastStatus, lastBody) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Examiner2), id, DisclosureSteps.ExaminerL2, """{"comment":"cleared"}""", NewKey());
        Assert.Equal(200, lastStatus);
        Assert.Contains("\"outcome\":\"Approve\"", lastBody);

        await cluster.WaitForFinishedAsync(cluster.HostB, id);
        Assert.Equal(
            [DisclosureSteps.CompanyApproval, DisclosureSteps.ExaminerL1, DisclosureSteps.ExaminerL2, DisclosureWorkflow.FinishedStep],
            (await cluster.EventsAsync(id)).Select(e => e.Step));
    }

    [Fact]
    public async Task Step_endpoints_are_idempotent_and_a_retry_never_acts_twice()
    {
        var startKey = NewKey();
        var (status, disclosureId) = await cluster.StartViaEndpointAsync(cluster.HostA, cluster.Token(Preparer), Draft, startKey);
        Assert.Equal(201, status);
        var id = Assert.NotNull(disclosureId);

        // Retry of the start replays the stored response; no second Disclosure exists.
        var (replayStatus, replayId) = await cluster.StartViaEndpointAsync(cluster.HostA, cluster.Token(Preparer), Draft, startKey);
        Assert.Equal(201, replayStatus);
        Assert.Equal(id, replayId);
        Assert.Equal(1, await cluster.DisclosureCountAsync());

        // The same key with a different payload is rejected, still without acting.
        var (conflictStatus, _) = await cluster.StartViaEndpointAsync(
            cluster.HostA, cluster.Token(Preparer), """{"title":"Different","amountEgp":1}""", startKey);
        Assert.Equal(422, conflictStatus);
        Assert.Equal(1, await cluster.DisclosureCountAsync());

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.CompanyApproval);
        var approveKey = NewKey();
        var approveBody = """{"comment":"ok"}""";
        var (firstStatus, firstResponse) = await cluster.ApproveViaEndpointAsync(
            cluster.HostA, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, approveBody, approveKey);
        Assert.Equal(200, firstStatus);

        // The exact retry returns the stored response and does not act again.
        var (retryStatus, retryResponse) = await cluster.ApproveViaEndpointAsync(
            cluster.HostA, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, approveBody, approveKey);
        Assert.Equal(200, retryStatus);
        Assert.Equal(firstResponse, retryResponse);
        var stepEvents = (await cluster.EventsAsync(id)).Select(e => e.Step).ToList();
        Assert.Single(stepEvents, DisclosureSteps.CompanyApproval);

        var (payloadConflict, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostA, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, """{"comment":"changed"}""", approveKey);
        Assert.Equal(422, payloadConflict);

        // A new key against an already-completed step finds nothing to claim.
        var (tooLate, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostA, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, approveBody, NewKey());
        Assert.Equal(409, tooLate);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.ExaminerL1);
    }

    [Fact]
    public async Task Step_endpoints_deny_by_default_and_never_skip_steps()
    {
        var (status, disclosureId) = await cluster.StartViaEndpointAsync(cluster.HostA, cluster.Token(Preparer), Draft, NewKey());
        Assert.Equal(201, status);
        var id = Assert.NotNull(disclosureId);

        // Missing, invalid and wrong-role tokens act on nothing (ADR deny-by-default).
        var (anonymous, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, string.Empty, id, DisclosureSteps.CompanyApproval, "{}", NewKey());
        Assert.Equal(401, anonymous);
        var (foreign, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            id, DisclosureSteps.CompanyApproval, "{}", NewKey());
        Assert.Equal(401, foreign);

        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.CompanyApproval);
        var (wrongRole, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Examiner1), id, DisclosureSteps.CompanyApproval, "{}", NewKey());
        Assert.Equal(403, wrongRole);

        // A Step Endpoint cannot jump ahead: examiner-l1 is not pending yet.
        var (skipped, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Examiner1), id, DisclosureSteps.ExaminerL1, "{}", NewKey());
        Assert.Equal(409, skipped);

        var (missingKey, _) = await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Approver), id, DisclosureSteps.CompanyApproval, "{}", idempotencyKey: null!);
        Assert.Equal(400, missingKey);
    }

    [Fact]
    public async Task The_form_and_its_step_endpoint_share_the_same_server_side_validation()
    {
        var countBefore = await cluster.DisclosureCountAsync();

        var (formStatus, _) = await cluster.SubmitPreparerFormAsync(
            cluster.HostA, Preparer, """{"title":"Q3 financial statements","amountEgp":-5}""");
        Assert.Equal(422, formStatus);

        var (endpointStatus, _) = await cluster.StartViaEndpointAsync(
            cluster.HostA, cluster.Token(Preparer), """{"title":"Q3 financial statements","amountEgp":-5}""", NewKey());
        Assert.Equal(422, endpointStatus);

        var (blankTitle, _) = await cluster.SubmitPreparerFormAsync(cluster.HostA, Preparer, """{"title":"  "}""");
        Assert.Equal(422, blankTitle);

        Assert.Equal(countBefore, await cluster.DisclosureCountAsync());
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");
}

// Own fixture: this test kills host A, which the other slice tests share.
public sealed class DisclosureFailoverTests : IClassFixture<DisclosureCluster>
{
    private const string Preparer = "preparer.1";
    private const string Approver = "approver.1";
    private const string Examiner1 = "examiner.1";
    private const string Examiner2 = "examiner.2";
    private const string Draft = """{"title":"Q3 financial statements","amountEgp":1250000.50}""";

    private readonly DisclosureCluster cluster;

    public DisclosureFailoverTests(DisclosureCluster cluster) => this.cluster = cluster;

    [Fact]
    public async Task The_disclosure_continues_on_host_b_when_host_a_dies()
    {
        var (status, disclosureId) = await cluster.SubmitPreparerFormAsync(cluster.HostA, Preparer, Draft);
        Assert.Equal(201, status);
        var id = Assert.NotNull(disclosureId);
        await cluster.WaitForPendingStepAsync(cluster.HostA, id, DisclosureSteps.CompanyApproval);
        Assert.Equal("host-a", (await cluster.EventsAsync(id)).Single(e => e.Step == DisclosureSteps.CompanyApproval).Host);

        await cluster.KillHostAAsync();

        Assert.Equal(200, (await cluster.SubmitApprovalFormAsync(cluster.HostB, Approver, DisclosureSteps.CompanyApproval, id)).Status);
        await cluster.WaitForPendingStepAsync(cluster.HostB, id, DisclosureSteps.ExaminerL1);
        Assert.Equal(200, (await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Examiner1), id, DisclosureSteps.ExaminerL1, "{}", NewKey())).Status);
        await cluster.WaitForPendingStepAsync(cluster.HostB, id, DisclosureSteps.ExaminerL2);
        Assert.Equal(200, (await cluster.ApproveViaEndpointAsync(
            cluster.HostB, cluster.Token(Examiner2), id, DisclosureSteps.ExaminerL2, "{}", NewKey())).Status);

        await cluster.WaitForFinishedAsync(cluster.HostB, id);
        Assert.Equal("host-b", (await cluster.EventsAsync(id)).Single(e => e.Step == DisclosureWorkflow.FinishedStep).Host);
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");
}
