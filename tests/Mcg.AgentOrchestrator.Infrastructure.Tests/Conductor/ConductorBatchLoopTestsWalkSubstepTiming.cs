using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopTestsWalkSubstepTiming(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void WalkReportsSubstepTotalsAndHotGoalRevisions()
    {
        var (kernel, first) = SimpleGoal();
        var second = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Second walk goal");
        var firstRevision = new string('a', 40);
        var secondRevision = new string('b', 40);
        var clock = new FixtureClock();
        var cpu = TimeSpan.Zero;
        var driver = MakeDriver(createWorkspace: goal =>
        {
            var isFirst = goal.Id == first.Id;
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(isFirst ? firstRevision : secondRevision);
            clock.Advance(isFirst ? 7 : 13);
            cpu += TimeSpan.FromMilliseconds(isFirst ? 4 : 8);
            return "/tmp/workspace";
        });
        var loop = new ConductorBatchLoop(processCpuTime: () => cpu).WithDiagnosticTimeProvider(clock);

        var tick = ConductorLoopStepFixture.OneTick(loop, kernel, driver);
        var line = ConductorLoopStepFixture.Phase(tick, "per-goal-walk");

        Assert.Equal(2, tick.Advanced);
        Assert.Contains(" walk_substeps=hold-create-workspace:20:12:2 ", line, StringComparison.Ordinal);
        Assert.Contains($" walk_substep_hot={second.Id.Value[..8]}@bbbbbbbb/hold-create-workspace:13:8:1," +
            $"{first.Id.Value[..8]}@aaaaaaaa/hold-create-workspace:7:4:1 ", line, StringComparison.Ordinal);
        Assert.Contains("walk-hold-entry-gates:12:20:2", line, StringComparison.Ordinal);
        Assert.EndsWith(" cpu_ms=12", line, StringComparison.Ordinal);
    }

    private const string WalkCandidate = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void WalkReportsFindingHoldsAndFreshContinuation()
    {
        const string FindingId = "lane-guard-candidate-execution";
        const string ExactTest = "SplitCollectionHasParallelSharedFixtureAndExactMembers";
        const string TestClass = "IsolatedProcessSpawningRemainderChainTests";
        const string Project = "Infrastructure.Tests";
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        CandidateIdentity identity = new("patch", "base", "manifest");
        AcceptanceGateEngineSettings settings = new()
        {
            MtpInvocations = [new() { Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }]
        };
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var tester = new TaskSpec(TaskId.New(), "Supply executed evidence", AgentRole.Tester);
            var reviewer = new TaskSpec(TaskId.New(), "Review exact candidate", AgentRole.Reviewer);
            var goal = kernel.CreateGoal("Resume held review", [tester, reviewer]);
            kernel.ActivateGoal(goal.Id, ConductorDriverFixture.DefaultAgents());
            var finding = new ReviewFinding(FindingId, ReviewFindingState.Open,
                new ReviewFindingLocation("tests/LaneTests.cs", FindingId), "Exact executed guard evidence is missing",
                FindingSeverity.Blocking, FindingCategory.TestEvidence,
                new FindingEvidenceRequest([new(Project, TestClass + "." + ExactTest)]));
            var processStartDelay = TimeSpan.FromSeconds(7);
            void Record(TaskSpec task, IReadOnlyList<ReviewFinding> findings, DateTimeOffset dispatchAt,
                DateTimeOffset completedAt, string verdict)
            {
                var context = task.RequiredRole == AgentRole.Reviewer
                    ? FindingEvidenceReviewContext.Capture(goal, task, WalkCandidate, dispatchAt) : null;
                kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("fixture", "fixture", root, dispatchAt,
                    BaseCommit: WalkCandidate, CandidateIdentity: identity, FindingEvidenceReviewContext: context));
                var output = $"WORKER_RESULT:\nfiles: none\ntests: deferred - {TestClass}\nblockers: none\n" +
                    $"verdict: {verdict}\nfindings: {JsonSerializer.Serialize(findings)}\ntouched_anchors: []\nEND_WORKER_RESULT";
                kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord("fixture", root, 0, output, "", completedAt,
                    WorkerResultPresent: true, ReviewedCommit: WalkCandidate, CandidateIdentity: identity, DispatchStartedAt: dispatchAt + processStartDelay));
            }
            Record(tester, [finding with { State = ReviewFindingState.Resolved }], now.AddMinutes(-4), now.AddMinutes(-3), "pass");
            Record(reviewer, [finding], now.AddMinutes(-1), now, "needs-work");
            kernel.RetryTask(goal.Id, reviewer.Id, "No source or context change", RetryCause.UnchangedContextRepeat);

            var driver = ConductorDriverFixture.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => ConductorDriverFixture.NoPreReviewContext(WalkCandidate),
                getFindingEvidenceEngineSettings: _ => settings,
                retryTaskWithCause: (goalId, taskId, message, round, cause) =>
                    kernel.RetryTaskAutomatically(goalId, taskId, message, cause, retryRoundKind: round),
                dispatchAndStart: _ => DispatchStartOutcome.Started());
            driver.OverrideCandidateIdentityResolverForTests(_ => identity);
            driver.BeginTick(kernel, 1);

            var held = WalkPhase(() =>
            {
                using var tick = driver.BeginTestImpactPlanTick();
                driver.UnchangedCandidatePlanningAttempts = new(root, root, "main", (_, _) => null);
                Assert.IsType<ConductorAdvanceOutcome.Held>(
                    driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);
            });
            AssertCalls(held, "candidate-finding-hold-before", "candidate-finding-prepare-ready", "candidate-finding-hold-invalid",
                "candidate-finding-observe-planning", "candidate-unchanged-reinstate", "candidate-unchanged-admission", "candidate-unchanged-route");
            Assert.DoesNotContain("candidate-finding-continuation:", held, StringComparison.Ordinal);

            FindingEvidenceReceipt Receipt()
            {
                var record = tester.LastVerification!;
                Assert.True(WorkerResultBlockers.TryFindReviewFindingRound(record, out var round, out var diagnostic), diagnostic);
                var retained = record.MergedReviewFindings!.Single(item => item.StableId == FindingId);
                var request = retained.EvidenceRequest!;
                var roundId = ConductorDriver.BuildFindingRoundFingerprint(tester.Id, record.CompletedAt, round);
                var basis = ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(settings);
                const string id = "finding-evidence-332750923bcdeeab8ae826d8";
                string[] methods = ["One", "Two", "Three", "Four", "Five", ExactTest];
                var arm = ArmReceipt(methods, TestClass);
                var requestId = ConductorDriver.BuildFindingEvidenceIdentity(request);
                var disposition = new FindingEvidenceRequestDisposition(FindingId, requestId, "executed-green",
                    Decision: FindingEvidenceRequestDecision.Executed, CandidateSha: WalkCandidate, FindingRoundFingerprint: roundId,
                    SourceReceiptIds: [id], ExecutionBasisIdentity: basis);
                return new(id, WalkCandidate, request, true, true, "six exact tests passed", [arm],
                    [disposition], roundId, basis);
            }

            FindingEvidenceArmReceipt ArmReceipt(string[] methods, string testClass)
            {
                XNamespace trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".trx");
                new XDocument(new XElement(trx + "TestRun",
                    new XElement(trx + "TestDefinitions", methods.Select((method, index) => new XElement(trx + "UnitTest",
                        new XAttribute("id", index), new XAttribute("name", method),
                        new XElement(trx + "TestMethod", new XAttribute("className", testClass), new XAttribute("name", method))))),
                    new XElement(trx + "Results", methods.Select((method, index) => new XElement(trx + "UnitTestResult",
                        new XAttribute("testId", index), new XAttribute("testName", testClass + "." + method), new XAttribute("outcome", "Passed")))),
                    new XElement(trx + "ResultSummary", new XElement(trx + "Counters",
                        new XAttribute("total", methods.Length), new XAttribute("executed", methods.Length),
                        new XAttribute("passed", methods.Length), new XAttribute("failed", 0))))).Save(path);
                var bytes = File.ReadAllBytes(path);
                return new(FindingEvidenceArm.Candidate, WalkCandidate,
                         FindingEvidenceArmDisposition.Green, true, true, "executed",
                         ExecutedTestCount: methods.Length, TestResultPaths: [path],
                         ReceiptArtifacts: [new("trx", path, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length)]);
            }
            var receipt = Receipt();
            kernel.RecordFindingEvidenceOutcome(goal.Id, tester.Id, FindingId,
                new FindingEvidenceOutcome(true, receipt.ReceiptId, ResultReason: FindingEvidenceOutcomeReason.ValidEvidence,
                        RequestedSelectionIdentity: ConductorDriver.BuildFindingEvidenceIdentity(receipt.Request)), receipt);
            var resumed = WalkPhase(() => driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive));
            AssertCalls(resumed, "candidate-finding-engine-settings",
                "candidate-finding-select-continuation", "candidate-finding-claimed-valid", "candidate-finding-cap-receipt", "candidate-finding-account-covered", "candidate-finding-apply");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WalkReportsProductionDispatchStartSubsteps()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            var workspace = ConductorDriverTestHelpers.CreateDispatchCheckpointWorkspace(root);
            var (kernel, goal) = SimpleGoal();
            ConductorDriverTestHelpers.PrepareDispatchCheckpointGoal(root, kernel, goal.Id,
                "Time production dispatch", "Reach the checkpoint before worker launch.");
            var driver = new ConductorDriver(kernel, workspace, new ConductorDriverFixture.FakeAcceptanceVerifier(),
                DefaultAgents(), ConductorDriverTestHelpers.CheckpointWorkerProfiles(),
                persistCriticalDispatchStart: (_, _) => throw new Microsoft.Data.Sqlite.SqliteException("busy checkpoint", 5),
                providerStatusAdapters: ConductorDriverTestHelpers.SignedInProviderStatus(root));

            var phase = WalkPhase(() => Assert.Throws<DispatchRecordWriteException>(() =>
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative)));
            AssertCalls(phase, "dispatch-start-evidence-lease", "dispatch-start-journal-begin", "dispatch-start-subscription-ready");
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WalkReportsFailedGateLaneCostGuardSubsteps()
    {
        var root = CreateSeededGitRepository();
        try
        {
            var goal = GoalId.New();
            var worktree = GoalWorktrees.WorktreePath(root, goal);
            var checkout = InfrastructureTestSupport.RunGitProbe(root, ["worktree", "add", "--detach", worktree, "HEAD"]);
            Assert.True(checkout.Succeeded, checkout.StandardError);
            var config = Directory.CreateDirectory(Path.Combine(worktree, "config"));
            File.WriteAllText(Path.Combine(config.FullName, "acceptance-manifest.json"), """
                {
                  "version": 1,
                  "engine": { "balancedLanePool": { "laneCount": 2, "historyWindow": 2 } },
                  "checks": []
                }
                """);

            var phase = WalkPhase(() => FailedGateLaneSerialCostGuard.Read(root, goal, "HEAD", null,
                [("Infrastructure.Tests", "LaneSiblingTests")]));
            AssertCalls(phase, "failed-gate-lane-cost-engine-settings", "failed-gate-lane-cost-duration-history",
                "failed-gate-lane-cost-changed-files", "failed-gate-lane-cost-gate-classes");
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WalkReportsDispatchStartAndBothRecordedRetries()
    {
        var (kernel, goal) = SimpleGoal();
        var recovery = new WorkerSandboxPrepRecoverableAction("tree", "sandbox", "failed", "label", true);
        var recorded = 0;
        var driver = ConductorDriverFixture.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            dispatchAndStart: _ => DispatchStartOutcome.RecoverableSandboxPrep(recovery),
            recoverSandboxPrep: _ => true,
            startRecordedDispatches: _ => ++recorded == 1
                ? DispatchStartOutcome.SpawnFailed("stub launch failed")
                : DispatchStartOutcome.Started());
        driver.BeginTick(kernel, tick: 1);
        var phase = WalkPhase(() => driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive));
        Assert.Equal(2, recorded);
        AssertCalls(phase, "hold-dispatch-start", "dispatch-start-dispatch-and-start", "dispatch-start-start-recorded", "dispatch-start-recover-sandbox-prep", "dispatch-start-remediation", "dispatch-start-read-goal");
    }

    [Fact]
    public void WalkReportsDeveloperPreflightAndPreReviewEvidence()
    {
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != tester.Id))
                ConductorDriverFixture.PassVerification(kernel, goal, task);
            var tree = GoalWorktrees.WorktreePath(root, goal.Id);
            Directory.CreateDirectory(tree);

            var driver = ConductorDriverFixture.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                executionDirectory: root,
                getPreReviewEvidenceContext: _ => FocusedPreReviewContext(WalkCandidate),
                runFocusedEvidence: (_, request) => DualArmFindingEvidence(request,
                    FindingEvidenceArmDisposition.Green, WalkCandidate),
                recordPreReviewEvidence: (id, task, receipt) => kernel.RecordPreReviewEvidence(id, task, receipt));
            driver.OverrideDeveloperCompletionStructuralPreflightForTests(
                _ => new(false, "clean"), TimeSpan.FromSeconds(30));
            var phase = WalkPhase(() =>
            {
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
                ConductorDriverFixture.PassVerification(kernel, goal, tester);
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
            });
            AssertCalls(phase, "candidate-conflict-validate", "candidate-pretester-evidence-index", "candidate-main-drift-check", "candidate-tester-not-applicable-complete",
                "candidate-failed-gate-lane-cost", "candidate-test-impact-events", "candidate-prereview-receipt-reuse", "candidate-prereview-launch-evaluate");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string WalkPhase(Action run)
    {
        // Run the fixture drivers synchronously under a real walk so their samples reach the phase line.
        var (kernel, _) = SimpleGoal();
        var host = MakeDriver(createWorkspace: _ =>
        {
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(WalkCandidate);
            run();
            return "/tmp/workspace";
        });
        var tick = ConductorLoopStepFixture.OneTick(new ConductorBatchLoop(), kernel, host);
        return ConductorLoopStepFixture.Phase(tick, "per-goal-walk");
    }

    private static void AssertCalls(string phase, params string[] names)
    {
        var field = Assert.Single(phase.Split(' '), part => part.StartsWith("walk_substeps=", StringComparison.Ordinal));
        var entries = field["walk_substeps=".Length..].Split(',');
        foreach (var name in names)
        {
            var entry = Assert.Single(entries, item => item.StartsWith(name + ":", StringComparison.Ordinal));
            var parts = entry.Split(':');
            Assert.Equal(4, parts.Length);
            Assert.True(long.TryParse(parts[3], out var calls) && calls >= 1, entry);
        }
    }

    private sealed class FixtureClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(long milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }
}
