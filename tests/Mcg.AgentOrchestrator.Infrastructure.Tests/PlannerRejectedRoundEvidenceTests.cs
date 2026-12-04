using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PlannerRejectedRoundEvidenceTests
{
    private const string OriginalNeed = "Execute the first selection";
    private const string RepairedNeed = "Run the candidate regression selection";
    private const string ConflictDiagnostic = "Conflicting stored Planner evidence criterion=1 key=gate-first";
    private const string FirstRequest = PlannerMultipleEvidenceRequestMergeTests.FirstRequest;
    private static string RewordedRequest => FirstRequest.Replace(OriginalNeed, RepairedNeed, StringComparison.Ordinal);

    [Fact]
    public void ContractRejectedRoundRecordsNoEvidenceOrWait()
    {
        using var fixture = new Fixture();
        var rejected = fixture.RecordRound(PlannerMultipleEvidenceRequestMergeTests.MixedRequests, rejectPlan: true);

        AssertContractRejected(rejected);
        Assert.Equal(3, rejected.PlannerEvidenceBatch!.Directives.Count);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(fixture.Kernel.HumanInputRequests);
        Assert.Empty(fixture.Kernel.GetPendingBlockingHumanInput(fixture.Goal.Id));
        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
    }

    [Fact]
    public void RepairedRoundRewordedPayloadIsAcceptedAfterRejectedRound()
    {
        using var fixture = new Fixture();
        var rejected = fixture.RecordRound(FirstRequest, rejectPlan: true);
        AssertContractRejected(rejected);
        Assert.Equal(OriginalNeed, Assert.Single(rejected.PlannerEvidenceBatch!.Directives).PlannerEvidence!.Needed);
        var identity = fixture.GateIdentity;

        var repaired = fixture.RecordRound(RewordedRequest);

        Assert.True(repaired.Succeeded, repaired.OrchestratorFailureReason ?? repaired.StandardError);
        Assert.DoesNotContain(ConflictDiagnostic, repaired.OrchestratorFailureReason ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Goal.Timeline, entry => entry.Message.Contains(ConflictDiagnostic, StringComparison.Ordinal));
        var stored = Assert.Single(fixture.Goal.GateTestObligations);
        Assert.Equal(identity, stored.PlannerIdentity);
        Assert.Equal(RepairedNeed, stored.PlannerEvidence!.Needed);
        Assert.Empty(fixture.Kernel.HumanInputRequests);
    }

    [Fact]
    public void AcceptedRoundRewordedPayloadStillConflicts()
    {
        using var fixture = new Fixture();
        var accepted = fixture.RecordRound(FirstRequest);
        Assert.True(accepted.Succeeded, accepted.OrchestratorFailureReason ?? accepted.StandardError);
        var original = Assert.Single(fixture.Goal.GateTestObligations);
        Assert.Equal(fixture.GateIdentity, original.PlannerIdentity);
        Assert.Equal(OriginalNeed, original.PlannerEvidence!.Needed);

        var conflict = fixture.RecordRound(RewordedRequest);

        Assert.DoesNotContain(RejectionMarker, conflict.StandardError, StringComparison.Ordinal);
        Assert.Contains(ConflictDiagnostic, conflict.OrchestratorFailureReason, StringComparison.Ordinal);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        var stored = Assert.Single(fixture.Goal.GateTestObligations);
        Assert.Equal(original.PlannerIdentity, stored.PlannerIdentity);
        Assert.Equal(OriginalNeed, stored.PlannerEvidence!.Needed);
    }

    [Fact]
    public void AcceptedRoundConflictNamesGateTestObligation()
    {
        using var fixture = new Fixture();
        var accepted = fixture.RecordRound(FirstRequest);
        Assert.True(accepted.Succeeded, accepted.OrchestratorFailureReason ?? accepted.StandardError);
        var original = Assert.Single(fixture.Goal.GateTestObligations);
        Assert.Equal(fixture.GateIdentity, original.PlannerIdentity);

        var conflict = fixture.RecordRound(RewordedRequest);

        Assert.False(conflict.Succeeded);
        Assert.Contains(ConflictDiagnostic, conflict.OrchestratorFailureReason, StringComparison.Ordinal);
        Assert.Contains($"stored in gate test obligation id={original.Id} on the goal record",
            conflict.OrchestratorFailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptedRoundConflictNamesHumanInputRequest()
    {
        using var fixture = new Fixture();
        var request = PlannerMultipleEvidenceRequestMergeTests.OperatorRequest;
        var accepted = fixture.RecordRound(request);
        Assert.True(accepted.Succeeded, accepted.OrchestratorFailureReason ?? accepted.StandardError);
        var original = Assert.Single(fixture.Kernel.HumanInputRequests);
        Assert.NotNull(original.PlannerIdentity);

        var reworded = request.Replace("Observe live behavior", "Inspect the live behavior", StringComparison.Ordinal);
        var conflict = fixture.RecordRound(reworded);

        Assert.False(conflict.Succeeded);
        Assert.Contains("Conflicting stored Planner evidence criterion=2 key=live-check",
            conflict.OrchestratorFailureReason, StringComparison.Ordinal);
        Assert.Contains($"stored in human input request id={original.Id.Value}",
            conflict.OrchestratorFailureReason, StringComparison.Ordinal);
    }

    private static string RejectionMarker =>
        DispatchFailureDiagnosticMarker.Format(DispatchFailureDiagnosticMarker.PlannerOutputContractRejected);

    private static void AssertContractRejected(TaskVerificationRecord verification)
    {
        Assert.False(verification.Succeeded);
        Assert.Contains(RejectionMarker, verification.StandardError.Split('\n').Select(line => line.Trim()));
    }

    private sealed class Fixture : IDisposable
    {
        private const string WorkerResult = """
            WORKER_RESULT:
            files: none
            commands: source inspection
            tests: not-run - Planner role
            commit: none
            blockers: none
            model_fit: adequate
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;

        private readonly string _root = Path.Combine(Path.GetTempPath(), "mcg-rejected-planner-" + Guid.NewGuid().ToString("N"));
        private int _round;

        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal TaskSpec Planner { get; } = new(TaskId.New(), "Plan the implementation.", AgentRole.Planner);
        internal PlannerEvidenceIdentity GateIdentity =>
            new(Goal.Id.Value, Planner.Id.Value, Planner.LastDispatch!.BriefVersion, 1, "gate-first");

        internal Fixture()
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "seed.txt"), "seed");
            var developer = new TaskSpec(TaskId.New(), "Implement the plan.", AgentRole.Developer);
            Goal = Kernel.CreateGoal("Preserve independent Planner requirements", [Planner, developer]);
            Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec("Implement mixed evidence.",
                ["Acceptance executes candidate tests.", "Operator observes live behavior."], VerificationClass.TestVerifiable, [], []));
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        }

        internal TaskVerificationRecord RecordRound(string batch, bool rejectPlan = false)
        {
            if (_round > 0)
                Kernel.RetryTask(Goal.Id, Planner.Id, "Plan again against the same brief.");

            var roundDirectory = Path.Combine(_root, $"round-{++_round}");
            Directory.CreateDirectory(roundDirectory);
            var stdout = Path.Combine(roundDirectory, "planner.out.log");
            var stderr = Path.Combine(roundDirectory, "planner.err.log");
            var exit = Path.Combine(roundDirectory, "planner.exit.txt");
            var plan = WorkerDispatchTestSupport.PlannerContractPlanFixture().Replace(
                WorkerDispatchTestSupport.PlannerContractAcceptanceMappingBody,
                "1. disposition=planned; plan=Acceptance executes candidate tests\n2. disposition=planned; plan=Operator observes the candidate",
                StringComparison.Ordinal);
            if (rejectPlan)
                plan = plan.Replace("## Target seams and symbols", "## Invalid heading", StringComparison.Ordinal);

            File.WriteAllText(stdout, WorkerDispatchTestSupport.ResearcherContractFixture() + "\n" + plan + "\n" + batch + "\n" + WorkerResult);
            File.WriteAllText(stderr, "");
            File.WriteAllText(exit, "0");
            Kernel.RecordTaskDispatch(Goal.Id, Planner.Id, new TaskDispatchRecord("planner", "plan", _root, DateTimeOffset.UtcNow));
            Kernel.RecordTaskProcessStarted(Goal.Id, Planner.Id,
                new TaskProcessRecord(4245, "plan", _root, stdout, stderr, exit, DateTimeOffset.UtcNow, null, null));
            new BackgroundDispatchRunner(isStillRunning: _ => false).RefreshLatestProcess(Kernel, Goal.Id, Planner.Id);

            var verification = Assert.IsType<TaskVerificationRecord>(Planner.LastVerification);
            Assert.Equal(Planner.LastDispatch!.DispatchedAt, verification.DispatchAttemptAt);
            Assert.NotNull(Planner.LastDispatch.BriefSnapshot);
            return verification;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
