using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceFlakeLandingPolicyTests
{
    internal const string MergeBase = "d3eb5f99a2abe1f9b7946a29c590ded784c12853";
    internal const string OtherMergeBase = "6f2422d265cbb8b778a693ed00fb0ca9cb9e618d";
    internal const string Candidate = "010b98bf24da86e8076183cf8439c442824da9ca";
    internal const string ChangedPath = "src/CandidateChanged.cs";
    internal const string Project = "tests/Fixture.Tests/Fixture.Tests.csproj";
    internal static readonly DateTimeOffset Now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
    private const string GoalId = "current-goal";
    private const string First = "Fixture.FirstTests.FailsOnce(value: 1)";
    private const string Second = "Fixture.FirstTests.FailsOnce(value: 2)";

    [Fact]
    public void RecordedGate_StructuralPreflightViolation_Lands()
    {
        const string identity = "WorkerStructuralPreflightElapsedTests.CompletedEvaluation_PersistsElapsedAndPrintsReceipt(status: Violation)";
        var summary = Red("bc1bd1f2-gate-20261214150235374", Check("structural preflight", Attribution(identity)));

        var decision = Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(summary));
        Assert.Equal([identity], decision.TestIdentities);
        Assert.Equal(summary.AttemptId, decision.AttemptId);
    }

    [Fact]
    public void RecordedGate_BuildEvidenceAndMtpFilters_Lands()
    {
        string[] identities =
        [
            "CompletionBuildEvidenceLaunchTests.CaptureOwnedDeadline_PreservesTimedOutAfterChildExit(restart: False)",
            "MtpManagedFilterDiscoveryTests.BooleanFilters_SelectExactManagedTestSets",
            "MtpManagedFilterDiscoveryTests.ManifestFilters_TranslateAndKeepExclusionSemantics"
        ];
        var tests = identities.Select(identity => Attribution(identity, OtherMergeBase)).ToArray();
        var summary = Red("bc1bd1f2-gate-20261214172109563",
            Check("completion build evidence", tests[0]), Check("managed filter discovery", tests[1], tests[2]));

        var decision = Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(summary));
        Assert.Equal(identities, decision.TestIdentities);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("not executed")]
    [InlineData("inherited")]
    [InlineData("unattributed")]
    [InlineData("changed type")]
    [InlineData("changed test path")]
    [InlineData("message path")]
    [InlineData("missing baseline")]
    [InlineData("malformed baseline")]
    [InlineData("different baseline")]
    [InlineData("missing rerun receipt")]
    public void NegativeControl_OneDisqualifiedTest_Refuses(string defect)
    {
        var good = Attribution(First);
        var control = Red("active", Check("test lane", good, Attribution(Second)));
        Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(control));

        var summary = Red("active", Check("test lane", good, Disqualify(Attribution(Second), defect)));
        var reading = Reading(summary);
        var test = reading.FailingTests.Single(test => test.TestIdentity == Second);
        test = defect switch
        {
            "changed type" => test with { ReferencedChangedTypes = ["CandidateChanged"] },
            "changed test path" => test with { InsideChangedPaths = true },
            "message path" => test with { FailureMessage = $"Unexpected change in {ChangedPath}" },
            _ => test
        };

        var refusal = Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(
            Decide(summary, reading with { FailingTests = [reading.FailingTests[0], test] }));
        Assert.Contains(Second, refusal.Reason, StringComparison.Ordinal);
        Assert.Empty(refusal.StabilizationCandidates);
    }

    [Fact]
    public void MissingFailureExplanationOrRequiredSoloReceiptRefuses()
    {
        var summary = Red("active", Check("test lane", Attribution(First)));
        var reading = Reading(summary);

        Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(
            summary with { FailedChecks = ["test lane", "build"] }, reading));
        Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(
            summary with { RequiresSoloFailureReceipt = true }, reading));
        Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(
            summary, reading with { CandidateChangeEvidenceComplete = false }));
        Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(
            summary with { UnmetCriteria = [summary.UnmetCriteria[0] with { FailingTestIdentities = [First, Second] }] }, reading));
    }

    [Fact]
    public void PerGateBound_FiveLands_SixRefusesNamingAll()
    {
        var tests = Enumerable.Range(1, 6).Select(index => Attribution($"Fixture.Cases.Test(value: {index})")).ToArray();
        var five = Red("active", Check("suite", tests[..5]), Check("overlapping suite", tests[0]));
        var land = Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(five));
        Assert.Equal(tests[..5].Select(test => test.TestIdentity), land.TestIdentities);

        var six = Red("active", Check("suite", tests));
        var refusal = Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(six));
        Assert.Equal(tests.Select(test => test.TestIdentity), refusal.StabilizationCandidates);
    }

    [Fact]
    public void RecurrenceBound_TwoOfTenLands_ThreeOfTenRefusesNamingTest()
    {
        var summary = Red("active", Check("test lane", Attribution(First), Attribution(Second)));
        var history = Enumerable.Range(1, 11).Select(index => Completion(
            $"prior-{index}", $"attempt-{index}", Now.AddMinutes(-index),
            index is 1 or 2 or 11 ? [First] : [], $"candidate-{index}")).ToArray();
        var annotation = history[0] with { Kind = AcceptanceFailingTestIndexKinds.FlakeLanded, TestIdentity = First, RecordedAt = Now };
        var regate = annotation with { Kind = AcceptanceFailingTestIndexKinds.ApparatusRegate };
        var duplicate = history[0] with { CandidateRerunPassedTests = [First, First] };

        var land = Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(
            summary, history: [.. history, annotation, regate, duplicate]));
        Assert.Equal([First, Second], land.TestIdentities);

        history[9] = history[9] with { CandidateRerunPassedTests = [First] };
        var refusal = Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(
            summary, history: [.. history, annotation, regate, duplicate]));
        Assert.Equal([First], refusal.StabilizationCandidates);
    }

    [Fact]
    public void LegacyRowsCountByCompletionAndAmbiguousRepeatRefuses()
    {
        var summary = Red("active", Check("test lane", Attribution(First)));
        var row = new AcceptanceFailingTestIndexRecord(AcceptanceFailingTestIndex.ContractVersion,
            AcceptanceFailingTestIndexKinds.GateFailure, "legacy", Now.AddMinutes(-1), CandidateSha: Candidate,
            CheckName: "test lane", TestIdentity: First, EvidenceKind: ApparatusRedClassifier.CandidateRerunEvidenceKind);
        var twoGates = new[] { row, row with { CheckName = "overlap" }, row with { RecordedAt = Now.AddMinutes(-2) } };

        Assert.IsType<AcceptanceFlakeLandingDecision.Land>(Decide(summary, history: twoGates));
        var refusal = Assert.IsType<AcceptanceFlakeLandingDecision.Refuse>(Decide(summary, history: [.. twoGates, row]));
        Assert.Equal([First], refusal.StabilizationCandidates);
    }

    internal static AcceptanceTestFailureAttribution Attribution(string identity, string baseline = MergeBase) =>
        new(identity, AcceptanceTestFailureOrigin.UnconfirmedIntroduced, $"focused identity was green at merge-base {baseline}",
            new CandidateFailureRerunEvidence("Passed", "candidate-rerun.trx"));

    internal static AcceptanceTestFailureAttribution Disqualify(AcceptanceTestFailureAttribution test, string defect) =>
        defect switch
        {
            "failed" => test with { Origin = AcceptanceTestFailureOrigin.Introduced, CandidateRerun = new("Failed", "failed.trx") },
            "not executed" => test with { Origin = AcceptanceTestFailureOrigin.Introduced, CandidateRerun = new("NotExecuted", null) },
            "inherited" => test with { Origin = AcceptanceTestFailureOrigin.Inherited },
            "unattributed" => test with { Origin = AcceptanceTestFailureOrigin.Unattributed },
            "missing baseline" => test with { Evidence = "" },
            "malformed baseline" => test with { Evidence = "focused identity was green at merge-base unknown" },
            "different baseline" => Attribution(test.TestIdentity, OtherMergeBase),
            "missing rerun receipt" => test with { CandidateRerun = new("Passed", null) },
            _ => test
        };

    internal static AcceptanceCheckResult Check(string name, params AcceptanceTestFailureAttribution[] tests) =>
        new(name, Passed: false, ExitCode: 1, OutputTail: "assertion failed",
            FailingTestIdentities: tests.Select(test => test.TestIdentity).ToArray(),
            FailingTestAttributions: tests, TestProjectPath: Project);

    internal static AcceptanceVerificationSummary Red(string attempt, params AcceptanceCheckResult[] checks) =>
        new(false, checks, FailedChecks: checks.Select(check => check.Name).ToArray(), BranchHeadSha: Candidate,
            MainHeadSha: OtherMergeBase, AttemptId: attempt);

    internal static AcceptanceFailingTestIndexRecord Completion(
        string goal, string attempt, DateTimeOffset recordedAt, IReadOnlyList<string> passes, string candidate = Candidate) =>
        new(AcceptanceFailingTestIndex.ContractVersion, AcceptanceFailingTestIndexKinds.GateCompleted, goal,
            recordedAt, CandidateSha: candidate, GateAttemptId: attempt, CandidateRerunPassedTests: passes);

    private static ApparatusRedGateReading Reading(AcceptanceVerificationSummary summary) =>
        new([ChangedPath], summary.RequiredUnmetCriteria.SelectMany(check => check.FailingTestAttributions!.Select(test =>
            new ApparatusRedFailingTest(check.Name, test.TestIdentity, null, ["tests/Fixture.Tests/Original.cs"],
                InsideChangedPaths: false, HasCrossGoalOccurrence: false,
                CandidateRerunPassed: test.CandidateRerun?.Outcome == "Passed",
                CandidateRerunFailed: test.CandidateRerun?.Outcome == "Failed",
                CandidateRerunNotExecuted: test.CandidateRerun?.Outcome == "NotExecuted",
                FailureMessage: check.OutputTail, ReferencedChangedTypes: [], BaselineAttribution: test))).ToArray(),
            EveryFailedCheckHasTestIdentities: true, summary.FailedChecks!, CandidateChangeEvidenceComplete: true);

    private static AcceptanceFlakeLandingDecision Decide(
        AcceptanceVerificationSummary summary, ApparatusRedGateReading? reading = null,
        IReadOnlyList<AcceptanceFailingTestIndexRecord>? history = null) =>
        AcceptanceFlakeLandingPolicy.Evaluate(GoalId, summary, reading ?? Reading(summary),
            [.. history ?? [], Completion(GoalId, summary.AttemptId!, Now,
                summary.RequiredUnmetCriteria.SelectMany(check => check.FailingTestIdentities!).ToArray())]);
}
