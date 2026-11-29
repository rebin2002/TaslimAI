using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicIntegration;

public sealed class AcademicReviewedSelectionTests
{
    [Fact]
    public async Task Saved_plan_cannot_skip_review_and_approval_replay_binds_the_exact_selection()
    {
        var store = new InMemoryAcademicWorkflowStateStore();
        var handlers = AcademicStageOrder.Stages.Select(stage => stage == AcademicStage.Screen
            ? (IAcademicStageHandler)new AcademicScreenStageHandler()
            : new ScriptedStageHandler(stage));
        var engine = new AcademicWorkflowOrchestrator(store, handlers, new SteadyTimeProvider());
        var request = AcademicWorkflowFixtures.Request("restore-plan-only") with
        {
            RequiredApprovals = [AcademicApprovalKind.Plan],
        };

        var plan = (await engine.StartAsync(request, default)).Snapshot!;
        var planGate = plan.PendingApproval!;
        var student = Guid.NewGuid();
        await engine.SubmitApprovalDecisionAsync(plan.ProjectId, planGate.Kind, planGate.ApprovalKey,
            planGate.CheckpointRevision, AcademicApprovalDecision.Approved, null, student, default);
        var screened = (await engine.ResumeAsync(plan.ProjectId, default)).Snapshot!;
        var gate = screened.PendingApproval!;
        Assert.Equal(AcademicApprovalKind.SourceLibrary, gate.Kind);

        Task<AcademicApprovalSubmissionResult> Decide(IReadOnlyList<string>? selected, long? revision = null) =>
            engine.SubmitApprovalDecisionAsync(plan.ProjectId, gate.Kind, gate.ApprovalKey,
                revision ?? gate.CheckpointRevision, AcademicApprovalDecision.Approved, null, student, default, selected);
        Assert.Equal(AcademicApprovalSubmissionStatus.CheckpointMismatch, (await Decide([AcademicWorkflowFixtures.S2], gate.CheckpointRevision - 1)).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.InvalidSelection, (await Decide(null)).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.InvalidSelection, (await Decide([AcademicWorkflowFixtures.S3])).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.InvalidSelection, (await Decide([AcademicWorkflowFixtures.S2, AcademicWorkflowFixtures.S2])).Status);
        Assert.Equal(screened.Revision, (await store.LoadAsync(plan.ProjectId, default))!.Revision);

        var planOnly = new AcademicWorkflowOrchestrator(store, [new AcademicPlanStageHandler()]);
        var disabled = await planOnly.SubmitApprovalDecisionAsync(plan.ProjectId, gate.Kind, gate.ApprovalKey,
            gate.CheckpointRevision, AcademicApprovalDecision.Approved, null, student, default);
        Assert.Equal(AcademicApprovalSubmissionStatus.InvalidSelection, disabled.Status);
        Assert.Equal(screened.Revision, (await store.LoadAsync(plan.ProjectId, default))!.Revision);

        var chosen = new[] { AcademicWorkflowFixtures.S2 };
        Assert.Equal(AcademicApprovalSubmissionStatus.Applied, (await Decide(chosen)).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.AlreadyApplied, (await Decide(chosen)).Status);
        Assert.Equal(AcademicApprovalSubmissionStatus.DecisionConflict, (await Decide([AcademicWorkflowFixtures.S1])).Status);
        var reopened = (await store.LoadAsync(plan.ProjectId, default))!;
        Assert.Equal(chosen, reopened.IncludedSourceIds.ToArray());
        Assert.Equal(chosen, reopened.Approvals.Last().IncludedSourceIds);
    }
}
