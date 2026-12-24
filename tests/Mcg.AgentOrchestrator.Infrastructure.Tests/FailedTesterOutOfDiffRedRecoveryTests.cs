using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AttributedFailureDeveloperRouteTests;
using static ConductorDriverSharedHelpers;

public sealed class FailedTesterOutOfDiffRedRecoveryTests
{
    private const string TestClass = "HostCapacitySlotGitCallerTests";
    private const string TestProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string TestSource = TestProject + "/" + TestClass + ".cs";
    private const string SourceReceipt = "finding-evidence-0b4a3498768813c07c22c784";
    private const string RerunReceipt = "isolated-rerun-receipt";
    private const string BaselineReceipt = "baseline-arm-receipt";
    private static readonly string[] FailingTests =
    [
        TestClass + ".Release_ProductAndHelperLaunches_RecordsSourceCallers",
        TestClass + ".Release_GeneratedFrames_UsesEnclosingSourceMethods",
        TestClass + ".Release_ProbeLaunch_SkipsProbeInfrastructureFrames",
        TestClass + ".Release_NestedGenericType_PreservesOrdinaryMoveNextMethod"
    ];

    [Fact]
    public void ReplayedFallthroughWithGreenOutOfDiffRerunAdvancesTester()
    {
        using var fixture = new Fixture("green");
        var priorEvents = fixture.Goal.Timeline.Count;

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(outcome.Decision);
        Assert.Equal("failed-tester-out-of-diff-red-recovery", decision.Stage);
        Assert.Equal(nameof(FailedGoalRecoveryAction.Hold), decision.Action);
        Assert.Equal("pre-tester-out-of-diff-interference", decision.DiscriminatingEvidence);
        Assert.Contains(new PolicyDecisionFact("targetTaskId", fixture.Tester.Id.Value), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("candidateSha", Candidate), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("sourceReceipt", SourceReceipt), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("rerunReceipt", RerunReceipt), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("failingTests", string.Join(',', FailingTests)), decision.Facts);
        Assert.False(result.WasEscalated);
        Assert.Empty(fixture.Escalations);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Equal(Candidate, fixture.Tester.LastVerification!.ReviewedCommit);
        Assert.True(fixture.Tester.LastVerification.Succeeded);
        var events = fixture.Goal.Timeline.Skip(priorEvents).ToArray();
        var finding = Assert.Single(events, evt => evt.Kind == ProgressKind.TaskNote && evt.TaskId == fixture.Tester.Id &&
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.Contains("source_receipt=" + SourceReceipt, finding.Message);
        Assert.Contains("rerun_receipt=" + RerunReceipt, finding.Message);
        Assert.All(FailingTests, identity => Assert.Contains(identity, finding.Message));
        Assert.DoesNotContain("operator action required", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.All(events, evt => Assert.DoesNotContain("operator action required", evt.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void OnDemandRerun_HoldsAndReusesAttemptUntilCompletion()
    {
        using var fixture = new Fixture(null);
        var gate = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        var coordinator = fixture.CreateRerunCoordinator(gate);
        var runs = 0;

        ConductorAdvanceResult Advance() => fixture.Advance(coordinator, request =>
        {
            runs++;
            return fixture.RerunEvidence(request, true, FindingEvidenceArmDisposition.Green,
                FindingEvidenceOutcomeReason.VacuousEvidence);
        }, hasFailureHistory: true);

        Assert.Null(fixture.RerunMarker);
        try
        {
            var started = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance().Outcome);
            Assert.Equal(GoalLifecycleState.Failed, started.State);
            Assert.Equal(ConductorHoldOwner.BackgroundAttempt, started.Owner);
            var decision = Assert.IsType<PolicyDecisionRecord>(started.Decision);
            Assert.Equal("failed-tester-out-of-diff-red-recovery", decision.Stage);
            Assert.Equal(nameof(FailedGoalRecoveryAction.Hold), decision.Action);
            Assert.Equal("pre-tester-out-of-diff-rerun-pending", decision.DiscriminatingEvidence);
            Assert.Contains(new PolicyDecisionFact("candidateSha", Candidate), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("sourceReceipt", SourceReceipt), decision.Facts);
            var handle = gate.RequiredHandleForTests(fixture.Goal.Id.Value);
            Assert.Equal(Candidate, handle.Attempt.BranchHeadSha);
            Assert.True(handle.Attempt.RunsFocusedEvidenceBaselineArm);
            var request = Assert.Single(fixture.RerunRequests);
            Assert.Null(fixture.RerunMarker);
            Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);

            var pending = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance().Outcome);
            Assert.Equal(GoalLifecycleState.Failed, pending.State);
            Assert.Equal(ConductorHoldOwner.BackgroundAttempt, pending.Owner);
            Assert.Equal(decision.DiscriminatingEvidence, pending.Decision!.DiscriminatingEvidence);
            Assert.Contains(new PolicyDecisionFact("sourceReceipt", SourceReceipt), pending.Decision.Facts);
            Assert.Equal(handle.Attempt.AttemptId, gate.RequiredHandleForTests(fixture.Goal.Id.Value).Attempt.AttemptId);
            Assert.Equal(request, Assert.Single(fixture.RerunRequests));
            Assert.Null(fixture.RerunMarker);
            Assert.Equal(0, runs);

            handle.CompleteForTests();
            var advanced = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance().Outcome);
            Assert.Equal("pre-tester-out-of-diff-interference", advanced.Decision!.DiscriminatingEvidence);
            Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
            var marker = Assert.IsType<PreTesterOutOfDiffRerunMarker>(fixture.RerunMarker);
            Assert.Contains("rerun_receipt=" + marker.RerunReceipt, request.Message);
            Assert.Equal(request, Assert.Single(fixture.RerunRequests));
            Assert.Equal(1, runs);
            Assert.Empty(fixture.Escalations);
            Assert.All(fixture.Goal.Timeline, evt =>
                Assert.DoesNotContain("operator action required", evt.Message, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            gate.CompleteAllForTests();
        }
    }

    [Theory]
    [InlineData(true, "pre-tester-out-of-diff-interference", FailedTesterOutOfDiffRedRecovery.InterferencePrefix)]
    [InlineData(false, "pre-tester-out-of-diff-inherited", FailedTesterOutOfDiffRedRecovery.InheritedPrefix)]
    public void OnDemandRerun_CompletesTesterWithAttributionNote(bool candidateGreen, string decisionEvidence, string notePrefix)
    {
        using var fixture = new Fixture(null);
        Assert.Null(fixture.RerunMarker);
        var runs = 0;

        var result = fixture.Advance(fixture.CreateRerunCoordinator(), request =>
        {
            runs++;
            return fixture.RerunEvidence(request, candidateGreen, FindingEvidenceArmDisposition.Red,
                candidateGreen ? FindingEvidenceOutcomeReason.VacuousEvidence : FindingEvidenceOutcomeReason.CandidateRed);
        }, hasFailureHistory: true);

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(decisionEvidence, outcome.Decision!.DiscriminatingEvidence);
        Assert.Equal(1, runs);
        var marker = Assert.IsType<PreTesterOutOfDiffRerunMarker>(fixture.RerunMarker);
        Assert.Equal(candidateGreen ? "green" : "red", marker.Rerun);
        Assert.Equal("red", marker.Baseline);
        var note = Assert.Single(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.TaskNote && evt.TaskId == fixture.Tester.Id &&
            evt.Message.StartsWith(notePrefix, StringComparison.Ordinal));
        Assert.Contains("source_receipt=" + SourceReceipt, note.Message);
        Assert.Contains("rerun_receipt=" + marker.RerunReceipt, note.Message);
        if (!candidateGreen)
            Assert.Contains("baseline_receipt=" + marker.BaselineReceipt, note.Message);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Equal(Candidate, fixture.Tester.LastVerification!.ReviewedCommit);
        Assert.Empty(MarkerRetries(fixture.Goal));
        Assert.Empty(fixture.Escalations);
    }

    [Fact]
    public void OnDemandRerun_CandidateOnlyRedRoutesDeveloperOnceForReceipt()
    {
        using var fixture = new Fixture(null);
        var coordinator = fixture.CreateRerunCoordinator();
        var runs = 0;

        ConductorAdvanceResult Advance() => fixture.Advance(coordinator, request =>
        {
            runs++;
            return fixture.RerunEvidence(request, false, FindingEvidenceArmDisposition.Green,
                FindingEvidenceOutcomeReason.CandidateRed);
        }, hasFailureHistory: true, dispatchDeveloper: true);

        Assert.Null(fixture.RerunMarker);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(Advance().Outcome);
        Assert.Empty(fixture.Escalations);
        var marker = Assert.IsType<PreTesterOutOfDiffRerunMarker>(fixture.RerunMarker);
        var retry = Assert.Single(MarkerRetries(fixture.Goal));
        Assert.Equal(fixture.Developer.Id, retry.TaskId);
        Assert.All(FailingTests, identity => Assert.Contains(identity, retry.Message));
        Assert.Contains("source_receipt=" + SourceReceipt, retry.Message);
        Assert.Contains(marker.RerunReceipt, retry.Message);
        Assert.Contains("baseline_receipt=" + marker.BaselineReceipt, retry.Message);
        Assert.Equal(1, runs);
        var started = Assert.Single(fixture.RerunRequests);

        PassVerification(fixture.Kernel, fixture.Goal, fixture.Developer, hasCommittedChanges: true);
        fixture.FailTester();

        var repeated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(Advance().Outcome);
        Assert.Equal("failed-terminal-fallthrough", repeated.Decision!.DiscriminatingEvidence);
        Assert.Equal(1, runs);
        Assert.Equal(started, Assert.Single(fixture.RerunRequests));
        Assert.Equal(retry, Assert.Single(MarkerRetries(fixture.Goal)));
    }

    [Fact]
    public void OnDemandRerun_InDiffRedEscalatesAndOnlyOutOfDiffRedStartsRerun()
    {
        using var inDiff = new Fixture(null, inDiff: true);
        using var outOfDiff = new Fixture(null);
        var runs = 0;

        ConductorAdvanceResult Advance(Fixture fixture) => fixture.Advance(fixture.CreateRerunCoordinator(), request =>
        {
            runs++;
            return fixture.RerunEvidence(request, true, FindingEvidenceArmDisposition.Green,
                FindingEvidenceOutcomeReason.VacuousEvidence);
        }, hasFailureHistory: true);

        var decline = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(inDiff.Decide());
        Assert.Equal("not-eligible", decline.Reason);
        var escalated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(Advance(inDiff).Outcome);
        Assert.Equal("failed-terminal-fallthrough", escalated.Decision!.DiscriminatingEvidence);
        Assert.Equal(0, runs);
        Assert.Empty(inDiff.RerunRequests);
        Assert.Null(inDiff.RerunMarker);

        var advanced = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance(outOfDiff).Outcome);
        Assert.Equal("pre-tester-out-of-diff-interference", advanced.Decision!.DiscriminatingEvidence);
        Assert.Equal(1, runs);
        Assert.Single(outOfDiff.RerunRequests);
    }

    [Fact]
    public void OnDemandRerun_InconclusiveBaselineKeepsFallthroughEscalation()
    {
        using var fixture = new Fixture(null);
        Assert.Null(fixture.RerunMarker);

        var result = fixture.Advance(fixture.CreateRerunCoordinator(), request =>
            fixture.RerunEvidence(request, false, FindingEvidenceArmDisposition.ApparatusFailure,
                FindingEvidenceOutcomeReason.ApparatusFailure), hasFailureHistory: true);

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision!.DiscriminatingEvidence);
        var marker = Assert.IsType<PreTesterOutOfDiffRerunMarker>(fixture.RerunMarker);
        Assert.Equal("red", marker.Rerun);
        Assert.Equal(PreTesterOutOfDiffRerunMarker.BaselineNotConclusive, marker.Baseline);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void OnDemandRerun_SupersededSourceDoesNotApplyAnotherReceiptsMarker()
    {
        using var fixture = new Fixture(null);
        const string newerReceipt = "newer-source-receipt";

        var result = fixture.Advance(fixture.CreateRerunCoordinator(), request =>
        {
            fixture.Kernel.RecordFindingEvidenceRun(fixture.Goal.Id, fixture.Tester.Id, PreTesterEvidenceIndexLines.FormatMarker(
                new("red", Candidate, newerReceipt, ["Infrastructure.Tests:" + TestClass], [], null, FailingTests)));
            fixture.Kernel.RecordFindingEvidenceRun(fixture.Goal.Id, fixture.Tester.Id, new PreTesterOutOfDiffRerunMarker(
                Candidate, newerReceipt, RerunReceipt, "green", FailingTests,
                new Dictionary<string, IReadOnlyList<string>>(), "non-blocking").Format());
            return fixture.RerunEvidence(request, true, FindingEvidenceArmDisposition.Green,
                FindingEvidenceOutcomeReason.VacuousEvidence);
        }, hasFailureHistory: true);

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision!.DiscriminatingEvidence);
        Assert.NotNull(fixture.RerunMarker);
        Assert.Equal(newerReceipt, Assert.IsType<FailedTesterOutOfDiffRedDecision.Advance>(fixture.Decide()).Entry.ReceiptId);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
    }

    [Theory]
    [InlineData("green", true, "not-eligible")]
    [InlineData(null, false, "no-rerun-marker")]
    public void DeclinedShapeKeepsFallthroughEscalation(string? rerun, bool inDiff, string expectedReason)
    {
        using var fixture = new Fixture(rerun, inDiff);
        var decline = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(fixture.Decide());
        Assert.Equal(expectedReason, decline.Reason);

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision!.DiscriminatingEvidence);
        Assert.Contains("operator action required", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(outcome.Reason, Assert.Single(fixture.Escalations));
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
        Assert.Empty(fixture.RerunRequests);
        Assert.DoesNotContain(fixture.Goal.Timeline, evt =>
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void ReplayedFallthroughWithRedBaselineAdvancesTesterAsInherited()
    {
        using var fixture = new Fixture("red", baseline: "red");
        var priorEvents = fixture.Goal.Timeline.Count;

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(outcome.Decision);
        Assert.Equal("pre-tester-out-of-diff-inherited", decision.DiscriminatingEvidence);
        Assert.Contains(new PolicyDecisionFact("baselineReceipt", BaselineReceipt), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("failingTests", string.Join(',', FailingTests)), decision.Facts);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Equal(Candidate, fixture.Tester.LastVerification!.ReviewedCommit);
        Assert.True(fixture.Tester.LastVerification.Succeeded);
        var events = fixture.Goal.Timeline.Skip(priorEvents).ToArray();
        var finding = Assert.Single(events, evt => evt.Kind == ProgressKind.TaskNote && evt.TaskId == fixture.Tester.Id &&
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InheritedPrefix, StringComparison.Ordinal));
        Assert.Contains("baseline_receipt=" + BaselineReceipt, finding.Message);
        Assert.All(FailingTests, identity => Assert.Contains(identity, finding.Message));
        Assert.DoesNotContain(events, evt =>
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.False(result.WasEscalated);
        Assert.Empty(fixture.Escalations);
        Assert.All(events, evt => Assert.DoesNotContain("operator action required", evt.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void RedOutOfDiffRerunRoutesDeveloperOnceThenDeclines()
    {
        using var fixture = new Fixture("red", baseline: "green");
        var route = Assert.IsType<FailedTesterOutOfDiffRedDecision.Route>(fixture.Decide()).Decision;
        Assert.Equal(fixture.Developer.Id, route.DeveloperTaskId);
        Assert.All(FailingTests, identity => Assert.Contains(identity, route.Feedback!));
        Assert.Contains("source_receipt=" + SourceReceipt, route.Feedback!);
        Assert.Contains(RerunReceipt, route.Feedback!);
        Assert.Contains("baseline_receipt=" + BaselineReceipt, route.Feedback!);

        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, route.Feedback!, RetryCause.NewTestFinding);
        PassVerification(fixture.Kernel, fixture.Goal, fixture.Developer, hasCommittedChanges: true);
        fixture.FailTester();

        var repeat = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(fixture.Decide());
        Assert.Equal(SoloHoldReasons.AlreadyRouted, repeat.Reason);
        Assert.Single(MarkerRetries(fixture.Goal));
    }

    [Theory]
    [InlineData(null, null, "baseline-not-recorded")]
    [InlineData("not-conclusive", BaselineReceipt, "baseline-not-conclusive")]
    [InlineData("unrecognized", BaselineReceipt, "baseline-not-conclusive")]
    [InlineData("", BaselineReceipt, "baseline-not-conclusive")]
    [InlineData("green", null, "baseline-not-conclusive")]
    [InlineData("red", " ", "baseline-not-conclusive")]
    public void RedRerunWithoutConclusiveBaselineDeclinesAndKeepsFallthrough(
        string? baseline, string? baselineReceipt, string expectedReason)
    {
        using var fixture = new Fixture("red", baseline: baseline, baselineReceipt: baselineReceipt);
        var decline = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(fixture.Decide());
        Assert.Equal(expectedReason, decline.Reason);

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision!.DiscriminatingEvidence);
        Assert.Single(fixture.Escalations);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
        Assert.DoesNotContain(fixture.Goal.Timeline, evt =>
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal) ||
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InheritedPrefix, StringComparison.Ordinal));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void MarkerWithoutBaselineFieldParsesAsNotRecorded()
    {
        const string legacy = "finding-evidence pre-tester-out-of-diff-rerun candidate_sha=candidate; " +
            "source_receipt=source; rerun_receipt=rerun-receipt; rerun=red; " +
            "failing_tests=Tests.Fails; failure_history=; verdict=blocking";
        var marker = new PreTesterOutOfDiffRerunMarker("candidate", "source", "rerun-receipt", "red",
            ["Tests.Fails"], new Dictionary<string, IReadOnlyList<string>>(), "blocking");

        var parsed = Assert.IsType<PreTesterOutOfDiffRerunMarker>(PreTesterOutOfDiffRerunMarker.Parse(legacy));

        Assert.Equal(legacy, marker.Format());
        Assert.Equal(legacy, parsed.Format());
        Assert.Null(parsed.Baseline);
        Assert.Null(parsed.BaselineReceipt);
    }

    [Theory]
    [InlineData("green")]
    [InlineData("red")]
    [InlineData("not-conclusive")]
    public void MarkerWithBaselineRoundTrips(string baseline)
    {
        var marker = new PreTesterOutOfDiffRerunMarker(Candidate, SourceReceipt, RerunReceipt, "red",
            FailingTests, new Dictionary<string, IReadOnlyList<string>>(), "blocking", baseline, BaselineReceipt);

        var formatted = marker.Format();
        var parsed = Assert.IsType<PreTesterOutOfDiffRerunMarker>(PreTesterOutOfDiffRerunMarker.Parse(formatted));

        Assert.EndsWith($"; baseline={baseline}; baseline_receipt={BaselineReceipt}", formatted);
        Assert.Equal(baseline, parsed.Baseline);
        Assert.Equal(BaselineReceipt, parsed.BaselineReceipt);
        Assert.Equal(formatted, parsed.Format());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("green")]
    [InlineData("red")]
    [InlineData("not-conclusive")]
    public void GreenRerunAdvancesWithInterferenceRegardlessOfBaseline(string? baseline)
    {
        using var fixture = new Fixture("green", baseline: baseline);

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal("pre-tester-out-of-diff-interference", outcome.Decision!.DiscriminatingEvidence);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Single(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.TaskNote && evt.TaskId == fixture.Tester.Id &&
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Goal.Timeline, evt =>
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InheritedPrefix, StringComparison.Ordinal));
        Assert.Empty(fixture.Escalations);
    }

    [Theory]
    [InlineData(true, FindingEvidenceArmDisposition.Green, FindingEvidenceOutcomeReason.VacuousEvidence, "green", "green", false)]
    [InlineData(false, FindingEvidenceArmDisposition.Green, FindingEvidenceOutcomeReason.CandidateRed, "red", "green", false)]
    [InlineData(false, FindingEvidenceArmDisposition.Red, FindingEvidenceOutcomeReason.CandidateRed, "red", "red", false)]
    [InlineData(true, FindingEvidenceArmDisposition.ApparatusFailure, FindingEvidenceOutcomeReason.ApparatusFailure, "green", "not-conclusive", false)]
    [InlineData(false, FindingEvidenceArmDisposition.Red, FindingEvidenceOutcomeReason.CandidateRed, "unusable", "red", true)]
    public void RerunRecordsBaselineAndClassifiesCandidateIndependently(bool candidateGreen,
        FindingEvidenceArmDisposition baselineDisposition, FindingEvidenceOutcomeReason combinedReason,
        string expectedRerun, string expectedBaseline, bool candidateShaUnavailable)
    {
        using var fixture = new Fixture(null);

        var marker = fixture.RunRerun(candidateGreen, baselineDisposition, combinedReason, candidateShaUnavailable);

        Assert.Equal(expectedRerun, marker.Rerun);
        Assert.Equal(expectedBaseline, marker.Baseline);
        Assert.Equal(RerunReceipt, marker.BaselineReceipt);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        private readonly string _worktree;
        private readonly string[] _changedPaths;
        public AgentOrchestratorKernel Kernel { get; } = new();
        public TaskSpec Developer { get; } = new(TaskId.New(), "Implement", AgentRole.Developer);
        public TaskSpec Tester { get; } = new(TaskId.New(), "Verify", AgentRole.Tester);
        public Goal Goal { get; }
        public List<string> Escalations { get; } = [];
        public IEnumerable<ProgressEvent> RerunRequests => Goal.Timeline.Where(evt => evt.TaskId == Tester.Id &&
            evt.Kind == ProgressKind.FindingEvidenceRequestRecorded &&
            evt.Message.StartsWith(PreTesterOutOfDiffRerunMarker.RequestPrefix, StringComparison.Ordinal));
        public PreTesterOutOfDiffRerunMarker? RerunMarker =>
            PreTesterOutOfDiffRerunMarker.Latest(Goal, Tester.Id, Candidate, SourceReceipt);

        public Fixture(string? rerun, bool inDiff = false, string? baseline = null, string? baselineReceipt = BaselineReceipt)
        {
            _changedPaths =
            [
                "src/Mcg.AgentOrchestrator.App/Cli/CliCommandHelp.cs",
                "src/Mcg.AgentOrchestrator.App/Cli/CliArgumentParser.CommandCatalog.cs",
                "src/Mcg.AgentOrchestrator.App/Cli/CliInspectionQueryCommand.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Reporting/GateLandingsReport.cs",
                inDiff ? TestSource : "tests/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests/GateStatsLandingsTests.cs"
            ];
            Goal = Kernel.CreateGoal("Replay 4a437d16 Tester recovery", [Developer, Tester]);
            Kernel.ActivateGoal(Goal.Id, DefaultAgents());
            _worktree = GoalWorktrees.WorktreePath(_root.FullName, Goal.Id);
            var project = Path.Combine(_worktree, TestProject);
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(_worktree, TestSource), $"public class {TestClass} {{ }}");

            PassVerification(Kernel, Goal, Developer, hasCommittedChanges: true);
            FailTester();
            Kernel.RecordFindingEvidenceRun(Goal.Id, Tester.Id, PreTesterEvidenceIndexLines.FormatMarker(
                new("red", Candidate, SourceReceipt, ["Infrastructure.Tests:" + TestClass], [], null, FailingTests)));
            if (rerun is not null)
                Kernel.RecordFindingEvidenceRun(Goal.Id, Tester.Id, new PreTesterOutOfDiffRerunMarker(
                    Candidate, SourceReceipt, RerunReceipt, rerun, FailingTests,
                    new Dictionary<string, IReadOnlyList<string>>(), "blocking", baseline, baselineReceipt).Format());
        }

        public void FailTester()
        {
            DispatchTask(Kernel, Goal, Tester, "verify", workingDirectory: _worktree);
            Kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id, new("verify", _worktree, 0,
                "WORKER_RESULT:\nfiles: none\ntests: fail - retained evidence\nblockers: none\nEND_WORKER_RESULT",
                "", DateTimeOffset.UtcNow, WorkerResultPresent: true, DispatchStartedAt: Tester.LastDispatch!.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
        }

        public FailedTesterOutOfDiffRedDecision Decide() =>
            FailedTesterOutOfDiffRedRecovery.Decide(Goal, Tester, Candidate, _changedPaths, _worktree, _root.FullName);

        public ConductorParallelAcceptanceAttemptCoordinator CreateRerunCoordinator(
            ConductorParallelAcceptanceAttemptCompletionGateForTests? gate = null)
        {
            var now = DateTimeOffset.UtcNow;
            return new(Path.Combine(_root.FullName, "attempts"), TrunkBranchName.Default, executionDirectory: _root.FullName,
                utcNow: () => now, runInline: gate is null, isProcessAlive: _ => true, attemptCompletionGateForTests: gate,
                acquireStableSlotLease: (_, _) => null);
        }

        private static IReadOnlyDictionary<string, IReadOnlyList<string>> PriorFailureHistory(IReadOnlyList<string> identities) =>
            identities.Select(CrossGoalTestFailureHistory.TestKey).OfType<string>()
                .ToDictionary(key => key, _ => (IReadOnlyList<string>)["prior-goal"]);

        public PreTesterOutOfDiffRerunMarker RunRerun(bool candidateGreen, FindingEvidenceArmDisposition baselineDisposition,
            FindingEvidenceOutcomeReason combinedReason, bool candidateShaUnavailable)
        {
            var candidateSha = candidateShaUnavailable ? "unavailable" : Candidate;
            var runs = 0;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(_root.FullName, "attempts"),
                TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null);
            var driver = MakeDriver(focusedEvidenceAttemptCoordinator: coordinator, runFocusedEvidence: (_, request) => Run(request));
            var rerun = new PreTesterOutOfDiffRerun(_worktree, _root.FullName, _ => _changedPaths,
                (_, identities) => PriorFailureHistory(identities),
                driver.TryReconcileFocusedEvidenceAttempt,
                (gid, tid, message) => Kernel.RecordFindingEvidenceRequest(gid, tid, message),
                (gid, tid, message) =>
                {
                    var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(gid.Value));
                    Assert.Equal(Candidate, attempt.BranchHeadSha);
                    Assert.True(attempt.RunsFocusedEvidenceBaselineArm);
                    Assert.Null(attempt.ReconciledAt);
                    Kernel.RecordFindingEvidenceRun(gid, tid, message);
                },
                (_, _, _, _) => "rerun-batch", (_, _, _) => RerunReceipt);
            var entry = Assert.IsType<PreTesterEvidenceEntry>(PreTesterEvidenceIndexLines.Latest(Goal, Tester.Id, Candidate));

            Assert.False(rerun.TryRun(Goal, Tester, entry, ConductorAutonomyPolicy.Permissive, out _, out _));
            Assert.Equal(1, runs);
            Assert.NotNull(coordinator.TryReadLatest(Goal.Id.Value)!.ReconciledAt);
            var marker = Assert.IsType<PreTesterOutOfDiffRerunMarker>(
                PreTesterOutOfDiffRerunMarker.Latest(Goal, Tester.Id, Candidate, SourceReceipt));
            Assert.NotNull(marker.BaselineReceipt);
            var evidence = Assert.IsType<FocusedEvidenceRunResult>(
                coordinator.ReadFocusedReceiptEvidence(Goal.Id, marker.BaselineReceipt, marker.CandidateSha));
            var baselineArm = Assert.Single(evidence.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
            Assert.Equal("merge-base", baselineArm.Sha);
            Assert.Equal(baselineDisposition, baselineArm.Disposition);
            return marker;

            FocusedEvidenceRunResult Run(string request)
            {
                runs++;
                return RerunEvidence(request, candidateGreen, baselineDisposition, combinedReason, candidateSha);
            }
        }

        public FocusedEvidenceRunResult RerunEvidence(string request, bool candidateGreen,
            FindingEvidenceArmDisposition baselineDisposition, FindingEvidenceOutcomeReason combinedReason, string candidateSha = Candidate)
        {
            Assert.Equal("Infrastructure.Tests:" + TestClass, request);
            var candidate = candidateGreen
                ? ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(_root.FullName, request, candidateSha)
                    .Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate)
                : new FocusedEvidenceArmRunResult(FindingEvidenceArm.Candidate, candidateSha, FindingEvidenceArmDisposition.Red,
                    true, false, "candidate failed", [new("candidate", false, 1, "candidate failed",
                        FailingTestIdentities: FailingTests, ExecutedTestCount: FailingTests.Length)]);
            var baseline = new FocusedEvidenceArmRunResult(FindingEvidenceArm.Baseline, "merge-base", baselineDisposition,
                true, baselineDisposition == FindingEvidenceArmDisposition.Green, "baseline completed", []);
            return new(request, true, candidateGreen, "rerun completed", candidate.Checks,
                Arms: [candidate, baseline], OutcomeReason: combinedReason);
        }

        public ConductorAdvanceResult Advance(ConductorParallelAcceptanceAttemptCoordinator? coordinator = null,
            Func<string, FocusedEvidenceRunResult>? run = null, bool hasFailureHistory = false, bool dispatchDeveloper = false)
        {
            var policy = ConductorAutonomyPolicy.Permissive with { AutomaticRetryOperatorRoutingHoldSeconds = 0 };
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => NoPreReviewContext(Candidate), getLandingFileScopes: _ => _changedPaths,
                dispatchAndStart: _ =>
                {
                    Assert.True(dispatchDeveloper, "This recovery must not start a worker.");
                    Assert.Equal(RetryCause.NewTestFinding, Developer.PendingRetryCause);
                    return DispatchStartOutcome.Started();
                },
                focusedEvidenceAttemptCoordinator: coordinator,
                runFocusedEvidence: run is null ? null : (_, request) => run(request),
                retryTaskWithCause: (gid, tid, feedback, roundKind, cause) =>
                    Kernel.RetryTaskAutomatically(gid, tid, feedback, cause, retryRoundKind: roundKind),
                recordFindingEvidenceRequest: (gid, tid, message) => Kernel.RecordFindingEvidenceRequest(gid, tid, message),
                recordFindingEvidenceRun: (gid, tid, message) => Kernel.RecordFindingEvidenceRun(gid, tid, message),
                executionDirectory: _root.FullName, writeEscalation: (_, _, reason) => Escalations.Add(reason));
            driver.PreTesterFailureHistory = (_, identities) => PriorFailureHistory(hasFailureHistory ? identities : []);
            driver.BeginTick(Kernel, 1);
            var facts = driver.BuildFailedGoalRecoveryFacts(Goal, policy, GoalLifecycleState.Failed)
                .WithReviewContractObservation(null).WithVerifyingFindingObservation(null);
            Assert.Equal("failed-terminal-fallthrough", FailedGoalRecoveryPolicy.Evaluate(facts).DiscriminatingEvidence);
            Assert.Null(AttributedFailureDeveloperRoute.ReadTesterReceipt(Goal, Tester, Candidate));
            return driver.AdvanceOnce(Goal, policy);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
