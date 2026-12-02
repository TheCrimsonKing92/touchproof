using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static ConductorDriverTests;

public sealed class TesterFindingOwnerRouteTests
{
    private const string WaiverFindingId = "waiver-projection-answer-index-contract";
    private const string AmendmentFindingId = "amendment-inherited-ownership-sentence-boundary";

    [Theory]
    [InlineData(WaiverFindingId)]
    [InlineData(AmendmentFindingId)]
    public void SourceLocatedSpecDefectFixtureRoutesDeveloperWithNewSourceFinding(string stableId)
    {
        var scenario = new Scenario();
        var finding = SourceFixture(stableId);
        scenario.RecordTesterFindings(finding);
        Assert.Equal(finding, Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!));
        Assert.Contains(scenario.Goal.Timeline, entry => entry.TaskId == scenario.Tester.Id &&
            entry.Message.Contains("automatic ownership routing required", StringComparison.Ordinal));

        var outcome = scenario.Advance();

        Assert.IsType<ConductorAdvanceOutcome.Executed>(outcome);
        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.Task);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains($"- stable_id: {finding.StableId}", retry.Note);
        Assert.Contains($"  location: {finding.Location}", retry.Note);
        Assert.Contains($"  description: {finding.Description}", retry.Note);
    }

    [Fact]
    public void SourceLocatedLegacyCorrectnessFindingKeepsStructuredConvergenceBrief()
    {
        var scenario = new Scenario();
        var finding = new ReviewFinding("legacy-source-correctness", ReviewFindingState.Open,
            new("src/Mcg.AgentOrchestrator.Core/Application/ReviewFindingRouting.cs", "Resolve:39"),
            "Preserve Developer routing precedence for writable findings.",
            FindingSeverity.Blocking, FindingCategory.Correctness);
        scenario.RecordTesterFindings(finding);
        Assert.Equal(finding, Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.Task);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains($"- stable_id: {finding.StableId}", retry.Note);
        Assert.Contains("## OUTSTANDING_NON_TARGET_OBLIGATIONS", retry.Note);
        Assert.Contains("## PRESERVE_ACCEPTED", retry.Note);
        Assert.Contains("## DEFERRED_NON_BLOCKING_ADVISORIES", retry.Note);
    }

    [Fact]
    public void SourceLocatedSpecDefectAtRetryCapEscalatesNamingStableId()
    {
        var scenario = new Scenario();
        var waiver = SourceFixture(WaiverFindingId);
        var companion = SourceFixture(AmendmentFindingId) with
        {
            Category = FindingCategory.TestCoverage,
            Description = "Synthetic coverage gap. " + new string('x', 850)
        };
        var stopRound = ConductorAutonomyPolicy.Permissive.ReviewAutoRetryStopRound;
        for (var round = 1; round < stopRound; round++)
        {
            scenario.RecordTesterFindings(companion, waiver);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());
            Assert.Null(scenario.Escalation);
            Assert.Equal(round, scenario.Retries.Count);
            var retry = scenario.Retries[^1];
            Assert.Equal(scenario.Developer.Id, retry.Task);
            Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
            Assert.Contains($"auto-review-retry round {round} ", retry.Note);
            Assert.Single(retry.Note.Split(Environment.NewLine), line => line == $"- stable_id: {companion.StableId}");
            scenario.PassDeveloper();
        }

        scenario.RecordTesterFindings(companion, waiver);

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance());
        Assert.Equal(stopRound - 1, scenario.Retries.Count);
        Assert.Contains($"auto-review-retry stopped at review round {stopRound}/{stopRound}", scenario.Escalation);
        Assert.Contains($"routed_stable_ids={companion.StableId},{waiver.StableId}", scenario.Escalation);
    }

    [Theory]
    [InlineData(WaiverFindingId)]
    [InlineData(AmendmentFindingId)]
    public void TestLocatedSpecDefectFixtureRetriesTesterWithNewTestFinding(string stableId)
    {
        var scenario = new Scenario();
        var finding = TestFixture(stableId);
        scenario.RecordTesterFindings(finding);
        Assert.Equal(finding, Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Tester.Id, retry.Task);
        Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
        var noteLines = retry.Note.Split(Environment.NewLine);
        Assert.Contains($"- stable_id: {finding.StableId}", noteLines);
        Assert.Contains($"  location: {finding.Location}", noteLines);
        Assert.Contains($"  description: {finding.Description}", noteLines);
    }

    [Fact]
    public void DeveloperOwnedTestFileFindingRetriesTesterWithNewTestFinding()
    {
        var scenario = new Scenario();
        var finding = TestFixture(WaiverFindingId) with { Category = FindingCategory.TestCoverage };
        scenario.RecordTesterFindings(finding);
        var merged = Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!);
        Assert.Equal(finding, merged);
        Assert.Equal(AgentRole.Developer, Assert.Single(ReviewFindingRouting.Project([merged])).TargetRole);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());
        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Tester.Id, retry.Task);
        Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
        Assert.Contains($"- stable_id: {finding.StableId}", retry.Note.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestFileFindingWithoutOutsideDiffProofKeepsDeveloperRetry(bool includeFindingInDiff)
    {
        var finding = TestFixture(WaiverFindingId) with { Category = FindingCategory.Correctness };
        var changedPath = @".\" + finding.Location.File.ToUpperInvariant().Replace('/', '\\');
        var scenario = new Scenario(landingFileScopes: includeFindingInDiff ? [changedPath] : []);
        scenario.RecordTesterFindings(finding);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.Task);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
    }

    [Fact]
    public void FailedTestsWithAnAcceptedTestFileFindingRetryTester()
    {
        var scenario = new Scenario();
        var finding = TestFixture(WaiverFindingId);
        scenario.RecordTesterFindings("fail - focused tests failed", "focused tests failed", finding);
        Assert.Null(scenario.Tester.LastVerification!.ReviewFindingContractViolation);
        Assert.NotNull(VerifyingFindingTrigger.TryCreate(scenario.Goal, scenario.Tester));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Tester.Id, retry.Task);
        Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
        Assert.Contains($"- stable_id: {finding.StableId}", retry.Note.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("resolved", WaiverFindingId, true)]
    [InlineData("resolved", WaiverFindingId + "-other", false)]
    [InlineData("receipt", WaiverFindingId, false)]
    public void OnlyMatchingOutsideDiffResolutionRecordKeepsDeveloperRetry(
        string phase, string markerStableId, bool retryDeveloper)
    {
        var scenario = new Scenario();
        var finding = TestFixture(WaiverFindingId) with { Category = FindingCategory.Correctness };
        scenario.RecordTesterFindings(finding);
        scenario.RecordFindingEvidenceRun($"{OutsideDiffFindingRerun.DecisionReason}; phase={phase}; key=prior; " +
            $"candidate=abcdef0123456789abcdef0123456789abcdef01; stable_id={Uri.EscapeDataString(markerStableId)}; receipt_id=prior");

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());
        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal((retryDeveloper ? scenario.Developer : scenario.Tester).Id, retry.Task);
        Assert.Equal(retryDeveloper ? RetryCause.NewSourceFinding : RetryCause.NewTestFinding, retry.Cause);
    }

    [Theory]
    [InlineData("Worker.Execute", "Fixture.OtherTests.Case", true)]
    [InlineData("Fixture.WorkerTests.Case", "Fixture.WorkerTests.CaseSibling", true)]
    [InlineData("Fixture.WorkerTests.Case(value: 1)", "Fixture.WorkerTests.Case(value: 1)", false)]
    [InlineData("Fixture.WorkerTests.Case(value: 1)", "Fixture.WorkerTests.Case(value: 2)", false)]
    public void ReportedTestFailureOnlyClaimsFindingsNamingTheSameMethod(
        string findingSymbol, string failingTest, bool retryTester)
    {
        var scenario = new Scenario();
        var finding = TestFixture(WaiverFindingId) with
        {
            Category = FindingCategory.Correctness,
            Description = $"Investigate {findingSymbol}."
        };
        scenario.RecordTesterFindings($"fail - {failingTest}", "none", finding);
        Assert.Equal(finding, Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());
        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal((retryTester ? scenario.Tester : scenario.Developer).Id, retry.Task);
        if (retryTester)
        {
            Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
            Assert.Contains($"- stable_id: {finding.StableId}", retry.Note.Split(Environment.NewLine));
        }
    }

    [Fact]
    public void TestFindingRoutesTesterAlongsideDeveloperOwnedNonSourceFinding()
    {
        var scenario = new Scenario();
        var scriptFinding = SourceFixture(WaiverFindingId) with
        {
            Location = new("scripts/CompilerCapExperiment.psm1", "Get-CapNormalizedPath"),
            Category = FindingCategory.SpecCompliance
        };
        var testFinding = TestFixture(AmendmentFindingId) with { Category = FindingCategory.TestCoverage };
        scenario.RecordTesterFindings(scriptFinding, testFinding);
        var merged = scenario.Tester.LastVerification!.MergedReviewFindings!;
        Assert.Contains(scriptFinding, merged);
        Assert.Contains(testFinding, merged);
        Assert.Empty(TesterFindingOwnerRoute.Select(merged));
        Assert.All(ReviewFindingRouting.Project(merged), finding => Assert.Equal(AgentRole.Developer, finding.TargetRole));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Tester.Id, retry.Task);
        Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
        var noteLines = retry.Note.Split(Environment.NewLine);
        Assert.Contains($"- stable_id: {testFinding.StableId}", noteLines);
        Assert.DoesNotContain($"- stable_id: {scriptFinding.StableId}", noteLines);
    }

    [Fact]
    public void MixedSourceAndTestLocatedFindingsRouteDeveloperFirst()
    {
        var scenario = new Scenario();
        var sourceFinding = SourceFixture(WaiverFindingId);
        var testFinding = TestFixture(AmendmentFindingId);
        scenario.RecordTesterFindings(testFinding, sourceFinding);
        var merged = scenario.Tester.LastVerification!.MergedReviewFindings!;
        Assert.Contains(sourceFinding, merged);
        Assert.Contains(testFinding, merged);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.Task);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains($"- stable_id: {sourceFinding.StableId}", retry.Note);
        Assert.DoesNotContain($"- stable_id: {testFinding.StableId}", retry.Note);
    }

    [Fact]
    public void MixedLegacySourceAndTestLocatedFindingsRetryDeveloperWithNewSourceFinding()
    {
        var scenario = new Scenario();
        var sourceFinding = SourceFixture(WaiverFindingId) with { Category = FindingCategory.SpecCompliance };
        var testFinding = TestFixture(AmendmentFindingId) with { Category = FindingCategory.TestCoverage };
        scenario.RecordTesterFindings(testFinding, sourceFinding);
        var merged = scenario.Tester.LastVerification!.MergedReviewFindings!;
        Assert.Contains(sourceFinding, merged);
        Assert.Contains(testFinding, merged);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        Assert.Null(scenario.Escalation);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.Task);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains("## PRESERVE_ACCEPTED", retry.Note);
    }

    [Fact]
    public void TestLocatedSpecDefectAtRetryCapEscalatesNamingStableId()
    {
        var scenario = new Scenario();
        var waiver = TestFixture(WaiverFindingId);
        var amendment = TestFixture(AmendmentFindingId);
        var stopRound = ConductorAutonomyPolicy.Permissive.ReviewAutoRetryStopRound;
        for (var round = 1; round < stopRound; round++)
        {
            scenario.RecordTesterFindings(waiver, amendment);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());
            Assert.Null(scenario.Escalation);
            Assert.Equal(round, scenario.Retries.Count);
            var retry = scenario.Retries[^1];
            Assert.Equal(scenario.Tester.Id, retry.Task);
            Assert.Equal(RetryCause.NewTestFinding, retry.Cause);
            Assert.Contains($"auto-review-retry round {round} ", retry.Note);
            var noteLines = retry.Note.Split(Environment.NewLine);
            Assert.Single(noteLines, line => line == $"- stable_id: {waiver.StableId}");
            Assert.Single(noteLines, line => line == $"- stable_id: {amendment.StableId}");
        }

        scenario.RecordTesterFindings(waiver, amendment);

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance());
        Assert.Equal(stopRound - 1, scenario.Retries.Count);
        Assert.Contains($"auto-review-retry stopped at review round {stopRound}/{stopRound}", scenario.Escalation);
        var routedIds = Regex.Match(scenario.Escalation!, @" routed_stable_ids=(\S+)\.$").Groups[1].Value.Split(',');
        Assert.Equal(new[] { waiver.StableId, amendment.StableId }.Order(StringComparer.Ordinal),
            routedIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MissingLocationFindingKeepsFailedTerminalFallthrough()
    {
        var scenario = new Scenario();
        var finding = SourceFixture(WaiverFindingId) with
        {
            Location = new(ReviewFindingConvergence.NoFileAnchor, "Fixture:42")
        };
        scenario.RecordTesterFindings(finding);
        Assert.Equal(finding, Assert.Single(scenario.Tester.LastVerification!.MergedReviewFindings!));

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance());
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision?.DiscriminatingEvidence);
        Assert.Empty(scenario.Retries);
    }

    [Theory]
    [InlineData("src/App/Worker.cs", true)]
    [InlineData("src/App/Worker.cs:42", true)]
    [InlineData(@" .\src\App\Worker.cs#L42 ", true)]
    [InlineData("tests/App/Worker.cs", false)]
    [InlineData("src/App/Tests/Worker.cs", false)]
    [InlineData("src/App/WorkerTests.cs", false)]
    [InlineData("src/App/obj/Worker.cs", false)]
    [InlineData("src/../tests/Worker.cs", false)]
    [InlineData("/src/App/Worker.cs", false)]
    [InlineData("docs/worker.md", false)]
    [InlineData("unknown", false)]
    [InlineData("", false)]
    public void SelectsOnlySourceFileLocations(string file, bool selected)
    {
        var finding = SourceFixture(WaiverFindingId) with { Location = new(file, "Fixture:42") };

        Assert.Equal(selected ? [finding] : Array.Empty<ReviewFinding>(), TesterFindingOwnerRoute.Select([finding]));
    }

    [Theory]
    [InlineData(@" .\tests\App\Worker.cs#L42 ", true)]
    [InlineData("src/App/WorkerTests.cs:42", true)]
    [InlineData("tests/App/obj/Worker.cs", false)]
    [InlineData("src/../tests/Worker.cs", false)]
    [InlineData("/tests/App/Worker.cs", false)]
    [InlineData(@"C:\repo\tests\App\Worker.cs", false)]
    public void SelectsOnlyRepositoryTestFileLocations(string file, bool selected)
    {
        var (_, goal) = SoftwareGoal();
        var finding = SourceFixture(WaiverFindingId) with { Location = new(file, "Fixture:42") };

        Assert.Equal(selected ? [finding] : Array.Empty<ReviewFinding>(), TesterTestFileFindingRoute.Select(goal, [finding]));
    }

    private static ReviewFinding TestFixture(string stableId) => SourceFixture(stableId) with
    {
        Location = new(stableId == WaiverFindingId
            ? "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GateTestObligationEvaluatorWaiverTests.cs"
            : "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/PlannerBriefAmendmentAnswerRoutingTests.cs", "Fixture:42")
    };

    // The IDs and finding shape come from the reported incidents. Locations and descriptions are fixture text.
    private static ReviewFinding SourceFixture(string stableId) => stableId switch
    {
        WaiverFindingId => new(stableId, ReviewFindingState.Open,
            new("src/Mcg.AgentOrchestrator.Core/Application/CriterionWaiverProjection.cs", "CriterionWaiverProjection:42"),
            "Use the same answer index in the waiver projection and the delivered specification.",
            FindingSeverity.Blocking, FindingCategory.SpecDefect, ClassId: FindingClass.None),
        AmendmentFindingId => new(stableId, ReviewFindingState.Open,
            new("src/Mcg.AgentOrchestrator.Core/Application/PlannerBriefAmendmentBriefEditor.cs", "Apply:31"),
            "Preserve the sentence boundary of the inherited ownership instruction during amendment.",
            FindingSeverity.Blocking, FindingCategory.SpecDefect, ClassId: FindingClass.None),
        _ => throw new ArgumentOutOfRangeException(nameof(stableId), stableId, "Unknown Tester finding fixture.")
    };

    private sealed class Scenario
    {
        private readonly AgentOrchestratorKernel _kernel;
        private readonly ConductorDriver _driver;

        internal Goal Goal { get; }
        internal TaskSpec Developer { get; }
        internal TaskSpec Tester { get; }
        internal List<(TaskId Task, RetryCause Cause, string Note)> Retries { get; } = [];
        internal string? Escalation { get; private set; }

        internal Scenario(IReadOnlyList<string>? landingFileScopes = null)
        {
            (_kernel, Goal) = SoftwareGoal();
            Developer = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            Tester = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            PassDeveloper();
            _driver = MakeDriver(
                getLandingFileScopes: _ => landingFileScopes ?? ["src/Changed.cs"],
                getPreReviewEvidenceContext: _ => NoPreReviewContext("0123456789abcdef0123456789abcdef01234567"),
                retryTaskWithCause: (goalId, taskId, note, roundKind, cause) =>
                {
                    var task = _kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: roundKind);
                    Retries.Add((taskId, cause, note));
                    return task;
                },
                writeEscalation: (_, _, message) => Escalation = message);
        }

        internal void PassDeveloper() => PassVerification(_kernel, Goal, Developer, hasCommittedChanges: true);

        internal void RecordTesterFindings(params ReviewFinding[] findings) =>
            RecordTesterFindings("pass - focused tests passed", "none", findings);

        internal void RecordTesterFindings(string tests, string blocker, params ReviewFinding[] findings)
        {
            DispatchTask(_kernel, Goal, Tester, "test");
            var stdout = string.Join(Environment.NewLine,
                "WORKER_RESULT:", "files: none", "commands: test", $"tests: {tests}",
                "commit: none", $"blockers: {blocker}", $"findings: {JsonSerializer.Serialize(findings)}",
                "touched_anchors: []", "verdict: needs-work", "model_fit: fixture/model - adequate - finding fixture",
                "skills: none", "confidence: high", "END_WORKER_RESULT");
            _kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id, new TaskVerificationRecord(
                "test", @"C:\tmp", 0, stdout, "", DateTimeOffset.UtcNow,
                StandardOutputPath: @"C:\tmp\tester.out.log", WorkerResultPresent: true));
            Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
        }

        internal void RecordFindingEvidenceRun(string marker) => _kernel.RecordFindingEvidenceRun(Goal.Id, Tester.Id, marker);

        internal ConductorAdvanceOutcome Advance() => _driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive).Outcome;
    }
}
