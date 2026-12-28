using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class RetainedFailedFocusedEvidenceReaderTests
{
    [Fact]
    public void CandidateArmRed_BaselinePhaseRequest_ReusedWithoutRelaunch()
    {
        using var harness = new Harness();
        var first = harness.CompleteFirst();
        Assert.False(first.FocusedEvidenceRunsBaselineArm);
        var red = Assert.Single(first.OriginalFocusedReceipt!.Arms!);
        Assert.Equal(FindingEvidenceArm.Candidate, red.Arm);
        Assert.Equal(FindingEvidenceArmDisposition.Red, red.Disposition);
        var context = harness.Context with { RunBaselineArm = true };

        var retained = harness.ReadRetained(first, context, out var refusal);

        Assert.NotNull(retained);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, retained.Kind);
        Assert.Equal(first.AttemptId, retained.Attempt.AttemptId);
        Assert.Equal(RetainedFailedEvidenceReuseRefusal.None, refusal);

        var decision = harness.Evaluate(context);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
        Assert.Equal(first.AttemptId, decision.Attempt.AttemptId);
        Assert.Equal(1, harness.Executions);
    }

    [Fact]
    public void ExecutionBasisChanged_RefusedWithNamedReason()
    {
        using var harness = new Harness();
        var first = harness.CompleteFirst();
        var context = harness.Context with { ExecutionBasisIdentity = "basis-2" };

        Assert.Null(harness.ReadRetained(first, context, out var refusal));
        Assert.Equal("execution-basis-changed", refusal.ToWireValue());

        var successor = harness.Evaluate(context);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, successor.Kind);
        Assert.Equal("execution-basis-changed", successor.Attempt.RelaunchProvenance?.ReuseRefusal);
        harness.Complete(successor.Attempt.GoalId);
    }

    [Fact]
    public void ResultArtifactMissing_RefusedWithNamedReason()
    {
        using var harness = new Harness();
        var first = harness.CompleteFirst();
        File.Delete(first.ResultPath);

        Assert.Null(harness.ReadRetained(first, harness.Context, out var refusal));
        Assert.Equal("artifact-unreadable", refusal.ToWireValue());
    }

    [Theory]
    [InlineData("apparatus")]
    [InlineData("timeout")]
    public void ExecutionFaultWithFailingTestIdentity_RefusedWithNamedReason(string fault)
    {
        using var harness = new Harness();
        harness.Evidence = fault switch
        {
            "apparatus" => harness.Evidence with { OutcomeReason = FindingEvidenceOutcomeReason.ApparatusFailure },
            "timeout" => harness.Evidence with
            {
                Checks = [Assert.Single(harness.Evidence.Checks) with { Name = "acceptance-check-timeout:focused" }]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var first = harness.CompleteFirst();

        Assert.Null(harness.ReadRetained(first, harness.Context, out var refusal));
        Assert.Equal("apparatus-or-timeout", refusal.ToWireValue());
    }

    [Fact]
    public void ObserverFirstRedCompletion_SameHeadAndRequest_ReusedWithoutRelaunch()
    {
        using var harness = new Harness(observeFirst: true);
        var first = harness.CompleteFirst();

        var decision = harness.Evaluate(harness.Context);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
        Assert.Equal(first.AttemptId, decision.Attempt.AttemptId);
        Assert.True(decision.Run?.FocusedEvidence is { Accepted: true, Passed: false });
        Assert.Equal(first.MetadataPath, Assert.Single(Directory.EnumerateFiles(
            Path.GetDirectoryName(first.MetadataPath)!, "*.attempt.json")));
        Assert.Equal(1, harness.Executions);
    }

    [Fact]
    public void ObserverFirstRedCompletion_MovedHead_RelaunchesWithNamedRefusal()
    {
        using var harness = new Harness(observeFirst: true);
        var first = harness.CompleteFirst();
        Assert.NotNull(first.OriginalFocusedReceipt);

        var successor = harness.Evaluate(harness.Context, "branch-2");

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, successor.Kind);
        Assert.NotEqual(first.AttemptId, successor.Attempt.AttemptId);
        Assert.Equal("candidate-changed", successor.Attempt.RelaunchProvenance?.ReuseRefusal);
        harness.Complete(successor.Attempt.GoalId);
    }

    [Fact]
    public void ObserverFirstRedCompletion_RetainsFingerprintAndOriginalReceipt()
    {
        using var harness = new Harness(observeFirst: true);
        var first = harness.CompleteFirst();

        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Failed, first.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(first.ReplayResultFingerprint));
        Assert.NotNull(first.OriginalFocusedReceipt);
        Assert.True(first.OriginalFocusedReceipt.Accepted);
        Assert.False(first.OriginalFocusedReceipt.Passed);
        Assert.Equal(first.BranchHeadSha, first.OriginalFocusedReceipt.CandidateSha);
    }

    private sealed class Harness : IDisposable
    {
        private const string Request = "Infrastructure.Tests: FullyQualifiedName~ExampleTests";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "retained-reader-" + Guid.NewGuid().ToString("N"));
        private readonly ConductorParallelAcceptanceAttemptCompletionGateForTests _completion = new();
        private readonly ConductorParallelAcceptanceCandidate _candidate;
        private readonly ConductorParallelAcceptanceAttemptCoordinator _coordinator;

        internal ConductorFocusedEvidenceRequestContext Context { get; } =
            new("pre-review-stage", "batch-1", [], RunBaselineArm: false, ExecutionBasisIdentity: "basis-1");
        internal FocusedEvidenceRunResult Evidence { get; set; }
        internal int Executions { get; private set; }

        private readonly bool _observeFirst;
        private ConductorParallelAcceptanceAttemptDecision? _observed;

        internal Harness(bool observeFirst = false)
        {
            _observeFirst = observeFirst;
            Directory.CreateDirectory(_root);
            var goal = new AgentOrchestratorKernel().CreateGoal("Reuse retained red evidence");
            _candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], "branch-1", "main-1");
            _coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_root, "attempts"), TrunkBranchName.Default, isProcessAlive: _ => false,
                attemptCompletionGateForTests: _completion, acquireStableSlotLease: (_, _) => null,
                resultPublishedForTests: observeFirst ? ObservePublishedResult : null);
            Evidence = PreReviewFailedTrxEvidence.FailedTrxEvidence(
                Request, Path.Combine(_root, "result.trx"));
        }

        private void ObservePublishedResult(ConductorParallelAcceptanceAttempt published)
        {
            if (_observed is not null) return;
            var observer = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_root, "attempts"), TrunkBranchName.Default, isProcessAlive: _ => false,
                acquireStableSlotLease: (_, _) => null);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, observer.TryReadLatest(published.GoalId)!.Outcome);
            Assert.True(File.Exists(published.ResultPath));
            _observed = observer.ObserveExistingAttempt(published, _candidate);
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, _observed.Kind);
        }

        internal ConductorParallelAcceptanceAttempt CompleteFirst()
        {
            var first = Evaluate(Context);
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, first.Kind);
            Complete(first.Attempt.GoalId);
            if (_observeFirst)
            {
                Assert.NotNull(_observed);
                Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, _observed.Kind);
                Assert.Equal(first.Attempt.AttemptId, _observed.Attempt.AttemptId);
                Assert.Contains("terminal outcome ignored because durable attempt is no longer running",
                    File.ReadAllText(first.Attempt.StderrPath));
            }
            _coordinator.MarkReconciled(_coordinator.TryReadLatest(first.Attempt.GoalId)!);
            var completed = _coordinator.TryReadLatest(first.Attempt.GoalId)!;
            Assert.NotNull(completed.ReconciledAt);
            Assert.Equal(1, Executions);
            return completed;
        }

        internal ConductorParallelAcceptanceAttemptDecision Evaluate(
            ConductorFocusedEvidenceRequestContext context, string? branchHead = null) =>
            _coordinator.EvaluateFocusedEvidence(
                branchHead is null ? _candidate : _candidate with { BranchHeadSha = branchHead },
                ConductorAutonomyPolicy.Permissive, Request, Run, context);

        internal ConductorParallelAcceptanceAttemptDecision? ReadRetained(
            ConductorParallelAcceptanceAttempt attempt, ConductorFocusedEvidenceRequestContext context,
            out RetainedFailedEvidenceReuseRefusal refusal) =>
            RetainedFailedFocusedEvidenceReader.TryRead(attempt, _candidate,
                ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind, Request, context, out refusal);

        internal void Complete(string goalId) => _completion.RequiredHandleForTests(goalId).CompleteForTests();

        private FocusedEvidenceRunResult Run(Goal _, string request, DotnetBuildEnvironmentLease? lease, CancellationToken token)
        {
            Executions++;
            return Evidence with { Request = request };
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
