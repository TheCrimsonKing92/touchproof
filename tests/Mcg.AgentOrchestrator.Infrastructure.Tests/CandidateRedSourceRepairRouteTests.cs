using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe: synthetic workers, goal-local state, and a unique directory for the TRX fixture.
public sealed class CandidateRedSourceRepairRouteTests
{
    private const string Candidate = "abc1234";
    private const string Baseline = "def5678";
    private const string TestClass = "CandidateRepairFixtureTests";
    private const string FailingTest = "Fixture.CandidateRepairFixtureTests.RejectsInvalidSource";

    [Fact]
    public void NegativeControlRound_PlainCandidateRedRoutesDeveloperAndSupersedesNegativeControl()
    {
        using var scenario = new Scenario();
        var plan = scenario.Plan();
        var observation = scenario.Observe();

        Assert.True(observation.Kind == FailedGoalFindingObservationKind.FindingActionableRed,
            $"Expected Developer repair. Observed {observation.Kind}: {observation.Evidence}. " +
            $"Stored receipt {scenario.Receipt.ReceiptId}; red-covered requests: {string.Join(", ", plan.RedCovered.Select(item => item.Batch.Identity))}; " +
            $"executable requests: {string.Join(", ", plan.Executable.Select(batch => batch.Identity))}; " +
            $"started runs: {string.Join(", ", scenario.Runs)}.");
        scenario.AssertDeveloperRoute(observation);
        Assert.Empty(scenario.Runs);
        Assert.Single(scenario.RunEvents);
        var superseded = Assert.Single(scenario.Accounting, item => item.Kind == "superseded");
        Assert.Equal(scenario.ControlRequest.Identity, superseded.Identity);
        Assert.Equal(scenario.ControlRequest.Findings[0].StableId, Assert.Single(superseded.FindingIds));
        Assert.Equal(scenario.Receipt.ReceiptId, superseded.ReceiptId);
    }

    [Fact]
    public void StoredPlainCandidateRed_SecondPlanningPassLaunchesNoRun()
    {
        using var scenario = new Scenario();
        Assert.Equal(scenario.ControlRequest.Identity, Assert.Single(scenario.Plan().Executable).Identity);
        scenario.AssertDeveloperRoute(scenario.Observe());

        var second = scenario.Plan();
        var covered = Assert.Single(second.RedCovered);
        Assert.Equal(scenario.PlainRequest.Identity, covered.Batch.Identity);
        Assert.Equal(scenario.Receipt.ReceiptId, covered.Receipt.ReceiptId);
        Assert.DoesNotContain(second.Executable, batch => batch.Identity == scenario.PlainRequest.Identity);
        scenario.AssertDeveloperRoute(scenario.Observe());
        Assert.Single(scenario.Accounting, item => item.Kind == "superseded");
        Assert.Empty(scenario.Runs);
        Assert.Single(scenario.RunEvents);
    }

    [Fact]
    public void FreshCandidateOnlyRed_RoutesWithoutAcquiringBaseline()
    {
        using var scenario = new Scenario(storedBaseline: null, runEvidence: (request, trx) =>
        {
            var red = CandidateRedFindingEvidence(request, Candidate, FailingTest);
            var candidate = Assert.Single(red.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate);
            var check = Assert.Single(candidate.Checks) with { TestResultPaths = [trx] };
            return red with { Checks = [check], Arms = [candidate with { Checks = [check] }] };
        });

        scenario.AssertDeveloperRoute(scenario.Observe());
        Assert.Equal(scenario.PlainRequest.Request, Assert.Single(scenario.Runs));
        var superseded = Assert.Single(scenario.Accounting, item => item.Kind == "superseded");
        Assert.Equal(scenario.ControlRequest.Identity, superseded.Identity);
        Assert.Equal(scenario.Receipt.ReceiptId, superseded.ReceiptId);
        var covered = Assert.Single(scenario.Plan().RedCovered);
        Assert.Equal(scenario.PlainRequest.Identity, covered.Batch.Identity);
        Assert.Single(covered.Receipt.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate);
        Assert.DoesNotContain(covered.Receipt.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
    }

    [Fact]
    public void SettledUnavailableNegativeControl_RoutesDeveloperWhenRuleAccepts()
    {
        using var scenario = new Scenario();
        scenario.SettleTimedOutControl();

        scenario.AssertDeveloperRoute(scenario.ObserveSettled());
        Assert.Empty(scenario.Runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettledUnavailableNegativeControl_KeepsOperatorEvidenceRequiredWhenRuleRejects(bool runningProcess)
    {
        using var scenario = new Scenario();
        scenario.SettleTimedOutControl();
        scenario.RejectRepair(runningProcess);

        var observation = scenario.ObserveSettled();
        Assert.Equal(FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired, observation.Kind);
        Assert.Contains("settled with unavailable required evidence", observation.Evidence, StringComparison.Ordinal);
        Assert.Null(observation.TargetTaskId);
        Assert.Empty(scenario.Runs);
    }

    [Theory]
    [InlineData(FindingEvidenceArm.Candidate, 0)]
    [InlineData(FindingEvidenceArm.SourceReverted, 8)]
    [InlineData(FindingEvidenceArm.Candidate, 8)]
    [InlineData(FindingEvidenceArm.SourceReverted, 0)]
    public void ZeroTestArm_SettlesSelectorMatchedZeroTestsWithLaunchedFilter(FindingEvidenceArm zeroArm, int exitCode)
    {
        const string filter = $"FullyQualifiedName={TestClass}&Name~RejectsInvalidSource";
        const string launchFilter = $"--filter-class {TestClass} --filter-method *RejectsInvalidSource* --filter-not-trait Category=HostIntegration";
        const string wireReason = "selector-matched-zero-tests";
        using var scenario = new Scenario(storedBaseline: null, onlyArm: zeroArm, runEvidence: (request, trx) =>
        {
            var zeroTrx = Path.Combine(Path.GetDirectoryName(trx)!, "zero.trx");
            var trxOutcome = exitCode == 8 ? "Failed" : "Completed";
            File.WriteAllText(zeroTrx, $"""
                <TestRun><ResultSummary outcome="{trxOutcome}"><Counters total="0" executed="0" failed="0"/></ResultSummary></TestRun>
                """);
            var completion = AcceptanceShardCompletionAdjudicator.DecideTestShard(false, exitCode,
                AcceptanceShardCompletionAdjudicator.InspectTrxCompletion([zeroTrx]),
                AcceptanceFailureClassifications.FocusedSelectionApparatusFailure);
            var plan = new GoalAcceptanceVerifier.AcceptanceManifestCheck
            {
                Name = "zero-test probe",
                IsFocusedEvidenceSelection = true,
                Runner = "mtp",
                Project = "fixture.csproj",
                Arguments = ["--filter", filter],
                FocusedEvidenceTokens = [new("RejectsInvalidSource", filter,
                    GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Method, $"{TestClass}.RejectsInvalidSource", TestClass, TestClass)]
            };
            var root = Path.GetDirectoryName(trx)!;
            var settings = new AcceptanceGateEngineSettings
            {
                MtpInvocations = [new()
                {
                    Project = plan.Project!,
                    ExecutablePathTemplate = "fixture{executableExtension}",
                    Arguments = ["{executable}", "--report-trx"]
                }]
            };
            var argv = AcceptanceCheckCommandBuilder.BuildMtpTestArguments(plan, settings,
                new("zero-test", root, root, "", [], "fixture"), new([zeroTrx], []),
                excludeHostIntegration: true, (_, _) => throw new InvalidOperationException("Expected native focused translation"));
            var check = new AcceptanceCheckResult(plan.Name, false, exitCode, "completed",
                TestResultPaths: [zeroTrx], FailureClassification: AcceptanceFailureClassifications.FocusedSelectionApparatusFailure,
                DiscoveredTestCount: completion.DiscoveredTestCount, ExecutedTestCount: completion.ExecutedTestCount,
                CompletionDecision: completion);
            Assert.Null(FocusedEvidenceExecution.AttachZeroTestFilter(plan,
                check with { CompletionDecision = completion with { DiscoveredTestCount = 1 } }, argv).FocusedEvidenceZeroTestFilter);
            Assert.Null(FocusedEvidenceExecution.AttachZeroTestFilter(plan,
                check with { CompletionDecision = completion with { TimedOut = true } }, argv).FocusedEvidenceZeroTestFilter);
            Assert.Null(FocusedEvidenceExecution.AttachZeroTestFilter(plan,
                check with { CompletionDecision = completion with { ExitCode = 1, TrxOutcome = "Failed" } }, argv).FocusedEvidenceZeroTestFilter);
            check = FocusedEvidenceExecution.AttachZeroTestFilter(plan, check, argv);
            var zero = new FocusedEvidenceArmRunResult(zeroArm, Candidate,
                FindingEvidenceArmDisposition.ApparatusFailure, true, false, "Zero tests", [check]);
            if (zeroArm == FindingEvidenceArm.Candidate)
                return new FocusedEvidenceRunResult(request, true, false, zero.Summary, [check], Arms: [zero],
                    OutcomeReason: FindingEvidenceOutcomeReason.ApparatusFailure);

            var retained = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                Path.GetDirectoryName(trx)!, request, Candidate, [TestClass]);
            var green = Assert.Single(retained.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate);
            return retained with
            {
                Arms = [green, zero],
                NegativeControlOutcome = FindingEvidenceNegativeControlOutcome.Inconclusive
            };
        });

        var observation = scenario.Observe();

        Assert.Single(scenario.Runs);
        Assert.True(scenario.IsSettled);
        Assert.Empty(scenario.RequiredUnavailable);
        Assert.DoesNotContain("settled with unavailable required evidence", observation.Evidence, StringComparison.Ordinal);
        var recorded = Assert.Single(scenario.LatestFindings);
        var outcome = Assert.IsType<FindingEvidenceOutcome>(recorded.EvidenceOutcome);
        Assert.False(outcome.Honoured);
        Assert.Equal(FindingEvidenceNotHonouredReason.SelectorMatchedZeroTests, outcome.Reason);
        Assert.Equal($"\"{wireReason}\"", JsonSerializer.Serialize(outcome.Reason));
        Assert.Contains($"filter='{launchFilter}'", outcome.Detail, StringComparison.Ordinal);
        Assert.True(FindingEvidenceExecutionClassifier.IsPermanentRefusal(outcome));
        var receipt = Assert.Single(scenario.LatestReceipts);
        Assert.Contains(receipt.Arms!, arm => arm.Arm == zeroArm);
        if (zeroArm == FindingEvidenceArm.SourceReverted)
            Assert.Contains(receipt.Arms!, arm => arm is { Arm: FindingEvidenceArm.Candidate, Passed: true });
        var disposition = Assert.Single(receipt.RequestDispositions!);
        Assert.Equal(FindingEvidenceRequestDecision.Refused, disposition.Decision);
        Assert.Equal(wireReason, disposition.Reason);
        Assert.Equal(ConductorDriver.BuildFindingEvidenceIdentity(receipt.Request), disposition.RequestIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupedRevertWithZeroTests_UsesOnlySiblingRedAsProof(bool revertFails)
    {
        const string siblingClass = "ControlSiblingTests";
        const string siblingId = "control-sibling";
        var sibling = EvidenceFindingWithRequest("Verify the sibling control", siblingId, classes: [siblingClass]);
        sibling = sibling with { EvidenceRequest = sibling.EvidenceRequest! with { NegativeControl = FindingEvidenceNegativeControl.RevertSrc } };
        using var scenario = new Scenario(storedBaseline: null, onlyArm: FindingEvidenceArm.SourceReverted,
            additionalFindings: [sibling], runEvidence: (request, trx) =>
            {
                var root = Path.GetDirectoryName(trx)!;
                var standalone = request == $"Infrastructure.Tests:{siblingClass}";
                var candidate = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                    root, request, Candidate, standalone ? [siblingClass] : [TestClass, siblingClass]);
                var green = Assert.Single(candidate.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate);
                var candidateCheck = Assert.Single(green.Checks);
                var retainedRevert = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                    root, request, Candidate, [siblingClass]);
                var siblingCheck = Assert.Single(retainedRevert.Checks) with { Name = candidateCheck.Name };
                if (revertFails || standalone)
                {
                    var revertTrx = Assert.Single(siblingCheck.TestResultPaths!);
                    File.WriteAllText(revertTrx, File.ReadAllText(revertTrx)
                        .Replace("outcome=\"Passed\"", "outcome=\"Failed\"", StringComparison.Ordinal)
                        .Replace("passed=\"1\"", "passed=\"0\"", StringComparison.Ordinal)
                        .Replace("failed=\"0\"", "failed=\"1\"", StringComparison.Ordinal));
                    siblingCheck = siblingCheck with
                    {
                        Passed = false, ExitCode = 2, FailingTestIdentities = [$"{siblingClass}.Runs"]
                    };
                }

                var zeroCheck = new AcceptanceCheckResult("zero-test probe", false, 8, "No tests matched",
                    ExecutedTestCount: 0, FocusedEvidenceZeroTestFilter: $"--filter-class {TestClass}");
                var control = new FocusedEvidenceArmRunResult(FindingEvidenceArm.SourceReverted, Candidate,
                    standalone ? FindingEvidenceArmDisposition.Red : FindingEvidenceArmDisposition.ApparatusFailure,
                    true, false, "Source reverted", standalone ? [siblingCheck] : [siblingCheck, zeroCheck],
                    NotRunSelections: standalone ? [] : [new("Infrastructure.Tests", TestClass)]);
                return candidate with
                {
                    Arms = [green, control],
                    Coverage = new([
                        new($"Infrastructure.Tests:{TestClass}", [zeroCheck.Name]),
                        new($"Infrastructure.Tests:{siblingClass}", [siblingCheck.Name])
                    ]),
                    NegativeControlOutcome = standalone
                        ? FindingEvidenceNegativeControlOutcome.Demonstrated : FindingEvidenceNegativeControlOutcome.Inconclusive
                };
            });

        var observation = scenario.Observe();
        var grouped = Assert.Single(scenario.Runs);
        Assert.Contains(TestClass, grouped, StringComparison.Ordinal);
        Assert.Contains(siblingClass, grouped, StringComparison.Ordinal);
        Assert.Empty(scenario.RequiredUnavailable);
        var batch = Assert.Single(scenario.LatestReceipts, receipt => !receipt.Passed);
        Assert.Equal(FindingEvidenceNegativeControlOutcome.Inconclusive, batch.NegativeControlOutcome);
        Assert.Contains(batch.RequestDispositions!, item => item.FindingStableId == "source-negative-control" &&
            item.Decision == FindingEvidenceRequestDecision.Refused && item.Reason == "selector-matched-zero-tests");
        if (!revertFails)
        {
            Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, observation.Kind);
            Assert.Null(scenario.LatestFindings.Single(finding => finding.StableId == siblingId).EvidenceOutcome);
            var pending = Assert.Single(batch.RequestDispositions!, item => item.FindingStableId == siblingId);
            Assert.Equal(FindingEvidenceRequestDecision.PendingExecution, pending.Decision);
            Assert.Equal("negative-control-not-demonstrated", pending.Reason);
            scenario.Observe();
            Assert.Equal([grouped, $"Infrastructure.Tests:{siblingClass}"], scenario.Runs);
        }

        var outcome = scenario.LatestFindings.Single(finding => finding.StableId == siblingId).EvidenceOutcome!;
        Assert.True(outcome.Honoured);
        Assert.Equal(FindingEvidenceOutcomeReason.ValidEvidence, outcome.ResultReason);
        var proof = Assert.Single(scenario.LatestReceipts, receipt => receipt.ReceiptId == outcome.ReceiptId);
        Assert.True(proof.Passed);
        Assert.Equal(FindingEvidenceNegativeControlOutcome.Demonstrated, proof.NegativeControlOutcome);
        Assert.Equal(siblingClass, Assert.Single(proof.Request.Selections).TestClass);
        if (revertFails)
        {
            var executed = Assert.Single(batch.RequestDispositions!, item => item.FindingStableId == siblingId);
            Assert.Equal(FindingEvidenceRequestDecision.Executed, executed.Decision);
            Assert.Equal("negative-control-demonstrated", executed.Reason);
            Assert.Equal(proof.ReceiptId, Assert.Single(executed.SourceReceiptIds!));
            Assert.Equal(executed, Assert.Single(proof.RequestDispositions!));
        }
        var red = Assert.Single(proof.Arms!, arm => arm.Arm == FindingEvidenceArm.SourceReverted);
        Assert.Equal(FindingEvidenceArmDisposition.Red, red.Disposition);
        Assert.Equal([$"{siblingClass}.Runs"], red.FailingTestIdentities);
        Assert.True(FindingEvidenceTrxCoverage.HasRedSelections(red, proof.Request));
        Assert.Contains(scenario.Accounting, entry => entry.ReceiptId == proof.ReceiptId &&
            entry.FindingIds.Contains(siblingId) && entry.Kind == "executed");
        Assert.True(scenario.IsSettled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupedZeroTestArm_SettlesSuccessfulSiblingAndKeepsUnexecutedSiblingPending(bool includeUnexecuted)
    {
        const string passingClass = "PassingSiblingTests";
        const string pendingClass = "PendingSiblingTests";
        const string filter = $"FullyQualifiedName={TestClass}&Name~RejectsInvalidSource";
        var passing = EvidenceFindingWithRequest("Verify the passing sibling", "passing-sibling", classes: [passingClass]);
        var pending = EvidenceFindingWithRequest("Verify the unexecuted sibling", "pending-sibling", classes: [pendingClass]);
        using var scenario = new Scenario(storedBaseline: null, onlyArm: FindingEvidenceArm.Candidate,
            additionalFindings: includeUnexecuted ? [passing, pending] : [passing], runEvidence: (request, trx) =>
            {
                var root = Path.GetDirectoryName(trx)!;
                if (request == $"Infrastructure.Tests:{pendingClass}")
                    return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(root, request, Candidate);

                var retained = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(root, request, Candidate, [passingClass]);
                var passingCheck = Assert.Single(retained.Checks);
                var zeroCheck = new AcceptanceCheckResult("zero-test probe", false, 8, "No tests matched",
                    ExecutedTestCount: 0, FocusedEvidenceZeroTestFilter: filter);
                var candidate = Assert.Single(retained.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate) with
                {
                    Disposition = FindingEvidenceArmDisposition.ApparatusFailure,
                    Passed = false,
                    Checks = [passingCheck, zeroCheck],
                    NotRunSelections = includeUnexecuted
                        ? [new("Infrastructure.Tests", TestClass), new("Infrastructure.Tests", pendingClass)]
                        : [new("Infrastructure.Tests", TestClass)]
                };
                return new FocusedEvidenceRunResult(request, true, false, "Grouped focused checks", candidate.Checks,
                    Coverage: new([
                        new($"Infrastructure.Tests:{TestClass}", [zeroCheck.Name]),
                        new($"Infrastructure.Tests:{passingClass}", [passingCheck.Name]),
                        new($"Infrastructure.Tests:{pendingClass}", ["unexecuted probe"])
                    ]), Arms: [candidate], OutcomeReason: FindingEvidenceOutcomeReason.ApparatusFailure);
            });

        var observation = scenario.Observe();

        var grouped = Assert.Single(scenario.Runs);
        Assert.Contains($"Infrastructure.Tests:{TestClass}", grouped, StringComparison.Ordinal);
        Assert.Contains($"Infrastructure.Tests:{passingClass}", grouped, StringComparison.Ordinal);
        Assert.Empty(scenario.RequiredUnavailable);
        var receipt = Assert.Single(scenario.LatestReceipts);
        Assert.False(receipt.Passed);
        var zeroOutcome = scenario.LatestFindings.Single(finding => finding.StableId == "source-red").EvidenceOutcome!;
        Assert.Equal(FindingEvidenceNotHonouredReason.SelectorMatchedZeroTests, zeroOutcome.Reason);
        Assert.Contains($"filter='{filter}'", zeroOutcome.Detail, StringComparison.Ordinal);
        var passingOutcome = scenario.LatestFindings.Single(finding => finding.StableId == passing.StableId).EvidenceOutcome!;
        Assert.True(passingOutcome.Honoured);
        Assert.Equal(FindingEvidenceOutcomeReason.ValidEvidence, passingOutcome.ResultReason);
        Assert.Equal(receipt.ReceiptId, passingOutcome.ReceiptId);
        Assert.Contains(receipt.RequestDispositions!, disposition => disposition.FindingStableId == passing.StableId &&
            disposition.Decision is FindingEvidenceRequestDecision.Executed or FindingEvidenceRequestDecision.CoveredByReceipt);
        Assert.Contains(scenario.Accounting, entry => entry.ReceiptId == receipt.ReceiptId &&
            entry.FindingIds.Contains(passing.StableId) && entry.Kind is "executed" or "covered");

        if (includeUnexecuted)
        {
            Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, observation.Kind);
            Assert.False(scenario.IsSettled);
            Assert.Null(scenario.LatestFindings.Single(finding => finding.StableId == pending.StableId).EvidenceOutcome);
            observation = scenario.Observe();
            Assert.Equal([grouped, $"Infrastructure.Tests:{pendingClass}"], scenario.Runs);
            Assert.True(scenario.LatestFindings.Single(finding => finding.StableId == pending.StableId).EvidenceOutcome?.Honoured);
            Assert.Equal(receipt.ReceiptId, scenario.LatestFindings.Single(finding => finding.StableId == passing.StableId).EvidenceOutcome?.ReceiptId);
        }
        else
        {
            Assert.Equal(FailedGoalFindingObservationKind.FindingRouteObserved, observation.Kind);
            Assert.Equal(scenario.DeveloperId, observation.TargetTaskId);
            Assert.Equal(RetryCause.NewSourceFinding, observation.ObservedCause);
            Assert.Contains($"receipt_ids={receipt.ReceiptId};", observation.Evidence, StringComparison.Ordinal);
        }

        Assert.True(scenario.IsSettled);
        Assert.DoesNotContain("settled with unavailable required evidence", observation.Evidence, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayCandidateRed_KeepsExistingAttributionWhenSourceRepairRejects(bool runningProcess)
    {
        using var scenario = new Scenario();
        scenario.RejectRepair(runningProcess);
        var plan = scenario.Plan();
        Assert.Equal(scenario.Receipt.ReceiptId, Assert.Single(plan.RedCovered).Receipt.ReceiptId);
        Assert.Equal(scenario.ControlRequest.Identity, Assert.Single(plan.Executable).Identity);

        scenario.AssertDeveloperRoute(scenario.Observe());

        var superseded = Assert.Single(scenario.Accounting, item => item.Kind == "superseded");
        Assert.Equal(scenario.ControlRequest.Identity, superseded.Identity);
        Assert.Equal(scenario.Receipt.ReceiptId, superseded.ReceiptId);
        Assert.DoesNotContain(scenario.Accounting, IsSourceRepairWitness);
        Assert.Empty(scenario.Runs);
    }

    [Fact]
    public void WitnessAndRouteShareEligibilityRule()
    {
        using var accepted = new Scenario();
        accepted.AssertDeveloperRoute(accepted.Observe());
        var witness = Assert.Single(accepted.Accounting, IsSourceRepairWitness);
        Assert.Equal(accepted.Receipt.ReceiptId, witness.ReceiptId);
        Assert.Equal(AgentRole.Developer, witness.Role);

        using var rejected = new Scenario(storedBaseline: FindingEvidenceArmDisposition.Red,
            runEvidence: (_, _) => throw new DotnetBuildSlotsBusyException(new DotnetBuildLeaseAcquisition.SlotsBusy("focused", [])));
        Assert.Equal(rejected.PlainRequest.Identity, Assert.Single(rejected.Plan().RedCovered).Batch.Identity);
        var pending = rejected.Observe();
        Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, pending.Kind);
        Assert.Null(pending.TargetTaskId);
        Assert.Equal(rejected.ControlRequest.Request, Assert.Single(rejected.Runs));
        Assert.False(rejected.IsSettled);
        var rejectedWitness = Assert.Single(rejected.Accounting,
            item => item.Kind == "suppressed-selection" && item.ReceiptId == rejected.Receipt.ReceiptId);
        Assert.Null(rejectedWitness.Role);
        Assert.DoesNotContain(rejected.Accounting, IsSourceRepairWitness);
    }

    private static bool IsSourceRepairWitness(FindingRoundBatchAccounting.Observation observation) =>
        observation.Kind == "suppressed-selection" &&
        observation.Eligibility?.Contains("source-repair route; open Developer-owned source finding", StringComparison.Ordinal) == true;

    private sealed class Scenario : IDisposable
    {
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly TaskSpec _developer = new(TaskId.New(), "Implement source", AgentRole.Developer);
        private readonly TaskSpec _tester = new(TaskId.New(), "Verify source", AgentRole.Tester);
        private readonly TaskSpec _reviewer = new(TaskId.New(), "Review source", AgentRole.Reviewer);
        private readonly Goal _goal;
        private readonly ConductorDriver _driver;
        private readonly FindingEvidenceBatchIdentity _identity;
        private readonly ReviewFindingRound _round;
        private readonly FindingEvidenceRequestGroup[] _groups;

        internal List<string> Runs { get; } = [];
        internal TaskId DeveloperId => _developer.Id;
        internal FindingEvidenceRequestGroup PlainRequest => _groups[0];
        internal FindingEvidenceRequestGroup ControlRequest => _groups[1];
        internal FindingEvidenceReceipt Receipt { get; }
        internal FindingRoundBatchAccounting.Observation[] Accounting => FindingRoundBatchAccounting.Read(_goal, _identity);
        internal FindingRoundBatchAccounting.Observation[] RequiredUnavailable => FindingRoundBatchAccounting.RequiredUnavailable(_goal, _tester, _identity);
        internal IReadOnlyList<ReviewFinding> LatestFindings => _tester.VerificationHistory.Last().MergedReviewFindings!;
        internal IReadOnlyList<FindingEvidenceReceipt> LatestReceipts => _tester.VerificationHistory.Last().FindingEvidenceReceipts!;
        internal bool IsSettled => FindingRoundBatchAccounting.Summarize(_goal, _tester, _identity, "fixture").IsSettled;
        internal IEnumerable<ProgressEvent> RunEvents => _goal.Timeline.Where(item => item.Kind == ProgressKind.FindingEvidenceRunRecorded);

        internal Scenario(FindingEvidenceArmDisposition? storedBaseline = FindingEvidenceArmDisposition.Green,
            Func<string, string, FocusedEvidenceRunResult>? runEvidence = null, FindingEvidenceArm? onlyArm = null,
            IReadOnlyList<ReviewFinding>? additionalFindings = null)
        {
            _goal = _kernel.CreateGoal("Route an existing candidate RED for source repair", [_developer, _tester, _reviewer]);
            _kernel.ActivateGoal(_goal.Id, DefaultAgents());
            PassVerification(_kernel, _goal, _developer, hasCommittedChanges: true);
            _kernel.RecordDispatchResultCommit(_goal.Id, _developer.Id, Candidate);

            var plain = EvidenceFindingWithRequest("The candidate fails the source check", "source-red",
                FindingCategory.Correctness, classes: [TestClass]) with
            {
                Location = new ReviewFindingLocation("src/Fixture.cs", "Fixture.Run", "validation")
            };
            var control = plain with
            {
                StableId = "source-negative-control",
                Location = new ReviewFindingLocation("src/Fixture.cs", "Fixture.Run", "negative control"),
                Description = "Verify the source check against the reverted source",
                EvidenceRequest = plain.EvidenceRequest! with { NegativeControl = FindingEvidenceNegativeControl.RevertSrc }
            };
            ReviewFinding[] findings = onlyArm switch
            {
                FindingEvidenceArm.Candidate => [plain, .. (additionalFindings ?? [])],
                FindingEvidenceArm.SourceReverted => [control, .. (additionalFindings ?? [])],
                _ => [plain, control]
            };
            DispatchTask(_kernel, _goal, _tester, "test", workingDirectory: _root, baseCommit: Candidate);
            var stdout = string.Join(Environment.NewLine, "WORKER_RESULT:", "files: none", "commands: inspect",
                "tests: deferred - focused evidence required", "commit: none", "blockers: none",
                $"findings: {JsonSerializer.Serialize(findings)}", "touched_anchors: []", "verdict: needs-work",
                "model_fit: fixture/model - adequate - source verification", "skills: none", "confidence: high", "END_WORKER_RESULT");
            _kernel.RecordDispatchExecutionResult(_goal.Id, _tester.Id, new("test", _root, 0, stdout, "",
                DateTimeOffset.UtcNow, StandardOutputPath: Path.Combine(_root, "tester.log"), WorkerResultPresent: true));
            Assert.Equal(WorkTaskStatus.Completed, _developer.Status);
            Assert.Equal(WorkTaskStatus.Failed, _tester.Status);
            Assert.True(WorkerResultBlockers.TryFindReviewFindingRound(_tester.LastVerification,
                out var round, out var diagnostic, AgentRole.Tester), diagnostic);
            _round = round;
            Assert.Equal(findings.Select(finding => finding.StableId), _round.Findings.Select(finding => finding.StableId));

            var trx = Path.Combine(_root, "candidate.trx");
            ConductorDriverTestsActionableRedFailureDetail.WriteFailureTrx(trx, FailingTest);
            _driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(Candidate),
                getLandingFileScopes: _ => [],
                resolveFindingEvidenceSiblingClasses: (_, _, _) => [],
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    _root, TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                runFocusedEvidence: (_, request) =>
                {
                    Runs.Add(request);
                    return runEvidence?.Invoke(request, trx) ??
                        new FocusedEvidenceRunResult(request, false, false, "Unexpected focused evidence run", []);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) => _kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRun: (goalId, taskId, message) => _kernel.RecordFindingEvidenceRun(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    _kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    _kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                executionDirectory: _root);
            _identity = Assert.IsType<FindingEvidenceBatchIdentity>(FindingRoundBatchCoordinator.Identity(_driver, _goal, _tester));
            var settings = _driver._getFindingEvidenceEngineSettings(_goal);
            _groups = new[] { plain, control }.Select(finding =>
            {
                Assert.True(ConductorDriver.TryNormalizeFindingEvidenceRequest(finding.EvidenceRequest!, settings, (_, _) => [],
                    out var request, out var executorRequest, out _, out var refusal), refusal);
                return new FindingEvidenceRequestGroup(ConductorDriver.BuildFindingEvidenceIdentity(request), executorRequest,
                    request, [finding]);
            }).ToArray();
            Assert.NotEqual(PlainRequest.Identity, ControlRequest.Identity);

            var receiptId = ReceiptId(PlainRequest.Identity);
            var arms = new List<FindingEvidenceArmReceipt>
            {
                new(FindingEvidenceArm.Candidate, Candidate, FindingEvidenceArmDisposition.Red, true, false,
                    "Candidate failed", FailingTestIdentities: [FailingTest], ExecutedTestCount: 1, TestResultPaths: [trx])
            };
            if (storedBaseline is { } disposition)
            {
                var baselineIsGreen = disposition == FindingEvidenceArmDisposition.Green;
                arms.Add(new(FindingEvidenceArm.Baseline, Baseline, disposition, true, baselineIsGreen,
                    baselineIsGreen ? "Baseline passed" : "Baseline failed",
                    FailingTestIdentities: baselineIsGreen ? [] : [FailingTest], ExecutedTestCount: 1));
            }
            Receipt = new FindingEvidenceReceipt(receiptId, Candidate, PlainRequest.TypedRequest, true, false,
                "Candidate RED",
                Arms: arms,
                RequestDispositions:
                [
                    new(plain.StableId, PlainRequest.Identity, "covered-by-receipt", Decision: FindingEvidenceRequestDecision.CoveredByReceipt,
                        CandidateSha: Candidate, FindingRoundFingerprint: _identity.RoundFingerprint,
                        SourceReceiptIds: [receiptId], ExecutionBasisIdentity: _identity.ExecutionBasisIdentity)
                ],
                FindingRoundFingerprint: _identity.RoundFingerprint, ExecutionBasisIdentity: _identity.ExecutionBasisIdentity);
            if (storedBaseline is null) return;
            _kernel.RecordFindingEvidenceOutcome(_goal.Id, _tester.Id, plain.StableId,
                new(true, receiptId, ResultReason: FindingEvidenceOutcomeReason.CandidateRed,
                    RequestedSelectionIdentity: PlainRequest.Identity), Receipt);
            _kernel.RecordFindingEvidenceRun(_goal.Id, _tester.Id,
                $"finding_id={plain.StableId}; receipt_id={receiptId}; execution_basis={_identity.ExecutionBasisIdentity};");
        }

        internal FindingRoundBatchPlan Plan() => FindingRoundBatchSchedule.PlanRequests(_goal, _tester, _groups, Candidate,
            _identity.RoundFingerprint, _identity.ExecutionBasisIdentity, usesKeyedRepository: false);

        internal FailedGoalFindingObservation Observe()
        {
            Assert.True(_driver.TryBuildFindingEvidenceRequest(_goal, _tester, ConductorAutonomyPolicy.Permissive, out var observation));
            return observation;
        }

        internal void SettleTimedOutControl()
        {
            var controlId = ControlRequest.Findings[0].StableId;
            var controlReceiptId = ReceiptId(ControlRequest.Identity);
            for (var run = 1; run <= FindingRoundBatchSchedule.MaximumCompletedRuns; run++)
                _kernel.RecordFindingEvidenceRun(_goal.Id, _tester.Id,
                    $"{FindingRoundBatchCoordinator.FailedAttemptRunPrefix}timeout-{run}; finding_id={controlId}; " +
                    $"candidate_sha={Candidate}; receipt_id={controlReceiptId}; execution_basis={_identity.ExecutionBasisIdentity}; reason=run-failed;");

            var plan = Plan();
            var unavailable = Assert.Single(plan.Unavailable);
            Assert.Equal(ControlRequest.Identity, unavailable.Batch.Identity);
            Assert.Equal(FindingRoundBatchSchedule.MaximumCompletedRuns, unavailable.Count);

            FindingRoundBatchAccounting.Begin(_goal, _identity, _round.Findings, _driver._recordFindingEvidenceRequest);
            FindingRoundBatchCoordinator.RecordCurrentExecutedReceipt(_driver, _goal, _tester, Candidate,
                _identity.RoundFingerprint, _identity.ExecutionBasisIdentity, PlainRequest.Identity,
                PlainRequest.Findings[0].StableId, Receipt);
            FindingRoundBatchCoordinator.RecordSettledPlan(_driver, _goal, _tester, Candidate, _identity.RoundFingerprint,
                _identity.ExecutionBasisIdentity, plan, Candidate, _driver._getFindingEvidenceEngineSettings(_goal));
            Assert.True(IsSettled);
        }

        internal void RejectRepair(bool runningProcess)
        {
            if (runningProcess)
            {
                _reviewer.RecordProcess(new(42001, "synthetic review", _root, "out", "err", "exit",
                    DateTimeOffset.UtcNow, null, null));
                Assert.True(_reviewer.LastProcess?.IsRunning);
                Assert.Equal(WorkTaskStatus.Completed, _developer.Status);
            }
            else
            {
                _developer.SetStatus(WorkTaskStatus.Assigned);
                Assert.DoesNotContain(_goal.Tasks, task => task.LastProcess is { IsRunning: true });
            }
        }

        internal FailedGoalFindingObservation ObserveSettled()
        {
            Assert.True(FindingRoundBatchCoordinator.TrySettleBeforeRouting(_driver, _goal, _tester, Candidate,
                () => DateTimeOffset.UtcNow, out _, out var observation));
            return observation;
        }

        internal void AssertDeveloperRoute(FailedGoalFindingObservation observation)
        {
            Assert.Equal(FailedGoalFindingObservationKind.FindingActionableRed, observation.Kind);
            Assert.Equal(_developer.Id, observation.TargetTaskId);
            Assert.Contains($"receipt_id={Receipt.ReceiptId};", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains($"failing_tests={FailingTest}", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains($"[FAIL] {FailingTest} (Failed)", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains("fatal: synthetic too big", observation.Evidence, StringComparison.Ordinal);
        }

        private string ReceiptId(string request) => ConductorDriver.CreateFindingEvidenceReceiptId(
            Candidate, _identity.RoundFingerprint, request, _identity.ExecutionBasisIdentity);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
