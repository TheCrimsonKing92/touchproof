using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;
using TestResult = Mcg.AgentOrchestrator.Infrastructure.TestResult;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class ConductorDriverTestsCandidateRerunReceipts
{
    private const string CandidateRerunRedPrefix = "finding-evidence disposition=candidate-rerun-red;";

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData("tests/receipts", true)]
    [InlineData("docs/operator-runbook.md", false)]
    [Trait("Category", "CrossTick")]
    public void IdenticalRedWithUnstartedBaselineRoutesWithinTwoAttempts(string findingPath, bool developerOwned)
    {
        using var fixture = new UnstartedBaselineFixture(findingPath);
        fixture.Tick();
        Assert.Equal(1, fixture.Runs);
        Assert.Empty(BaselineAbsences(fixture.Goal));
        Assert.Null(fixture.Escalation);

        fixture.Tick();
        Assert.Equal(2, fixture.Runs);
        Assert.Equal(2, fixture.RefusedLaunches);
        var absent = Assert.Single(BaselineAbsences(fixture.Goal));
        Assert.Single(fixture.Goal.Timeline, evt => evt.Message.StartsWith(CandidateRerunRedPrefix, StringComparison.Ordinal));
        var receipt = fixture.CandidateReceipt();
        Assert.Contains($"receipt_id={receipt.ReceiptId};", absent.Message, StringComparison.Ordinal);
        var candidate = Assert.Single(receipt.Arms!);
        Assert.Equal(FindingEvidenceArm.Candidate, candidate.Arm);
        Assert.True(receipt.Accepted);
        Assert.True(candidate.Accepted);
        Assert.Equal(fixture.Head, candidate.Sha);
        Assert.Equal(FindingEvidenceArmDisposition.Red, candidate.Disposition);
        Assert.Equal(fixture.Failure, Assert.Single(candidate.FailingTestIdentities!));
        if (developerOwned)
        {
            AssertDeveloperRoute(fixture, receipt.ReceiptId);
            return;
        }

        Assert.Null(fixture.RetriedTaskId);
        Assert.Equal(0, fixture.Dispatches);
        Assert.Contains("Baseline execution failure", fixture.Escalation, StringComparison.Ordinal);
        Assert.Contains($"candidate_receipt_id={receipt.ReceiptId}; baseline_receipt_id=none.", fixture.Escalation,
            StringComparison.Ordinal);
        Assert.Contains("No worker was dispatched.", fixture.Escalation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void IdenticalRedWithUnstartedBaselineReplaysDeveloperRoute()
    {
        using var fixture = new UnstartedBaselineFixture(captureRedTerminal: true);
        fixture.Tick(2);
        var receiptId = fixture.CandidateReceipt().ReceiptId;
        AssertDeveloperRoute(fixture, receiptId);
        var attempts = fixture.AttemptFiles();
        Assert.Equal(2, attempts.Length);

        // Resume after the terminal was written, before batch settlement or Developer retry.
        fixture.Reconstruct(Assert.IsType<OrchestratorSnapshot>(fixture.RedTerminalSnapshot));
        fixture.Tick();

        AssertDeveloperRoute(fixture, receiptId);
        Assert.Equal(2, fixture.Runs);
        Assert.Equal(2, fixture.RefusedLaunches);
        Assert.Equal(attempts, fixture.AttemptFiles());
        Assert.Single(fixture.Goal.Timeline, evt => evt.Message.StartsWith(CandidateRerunRedPrefix, StringComparison.Ordinal));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CrossTick")]
    public void GuardMessageNamingCandidateAddedFileRoutesDeveloperInFirstRound(bool normalizedOnly)
    {
        using var fixture = new UnstartedBaselineFixture();
        fixture.RecordGuardFailure("Missing classifier: CandidateAddedReader", normalizedOnly);
        var developer = fixture.Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);

        fixture.Tick();

        Assert.Equal(developer.Id, fixture.RetriedTaskId);
        Assert.StartsWith("ACTIONABLE_CANDIDATE_RED ", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Contains("failing_tests=OutsideTests.FailingMethod", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Equal(0, fixture.RefusedLaunches);
        Assert.DoesNotContain(fixture.Goal.Timeline, IsUnstartedBaseline);
        Assert.Empty(BaselineAbsences(fixture.Goal));
        Assert.Single(fixture.AttemptFiles());

        fixture.Tick(3);

        Assert.Equal(1, fixture.Runs);
        Assert.Single(fixture.AttemptFiles());
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CrossTick")]
    public void GuardMessageNamingNoChangedFileTakesBaselineArmPath(bool normalizedOnly)
    {
        using var fixture = new UnstartedBaselineFixture();
        fixture.RecordGuardFailure("Missing classifier: UnrelatedReader", normalizedOnly);

        fixture.Tick();

        Assert.Null(fixture.RetriedTaskId);
        Assert.Equal(1, fixture.RefusedLaunches);
        Assert.Equal(1, fixture.Runs);
        Assert.Single(fixture.Goal.Timeline, IsUnstartedBaseline);
        Assert.Empty(BaselineAbsences(fixture.Goal));

        fixture.Tick();

        Assert.Equal(2, fixture.Runs);
        Assert.Single(BaselineAbsences(fixture.Goal));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void IdenticalRedOnUnchangedHeadNeverLaunchesThirdAttempt()
    {
        using var fixture = new UnstartedBaselineFixture();
        fixture.Tick(2);
        var attempts = fixture.AttemptFiles();
        Assert.Equal(2, attempts.Length);
        fixture.Tick(10);
        fixture.Reconstruct();
        fixture.Tick(5);

        Assert.Equal(2, fixture.Runs);
        Assert.Equal(attempts, fixture.AttemptFiles());
        Assert.Single(BaselineAbsences(fixture.Goal));
        Assert.Single(fixture.Goal.Timeline, evt => evt.Message.StartsWith(CandidateRerunRedPrefix, StringComparison.Ordinal));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "CrossTick")]
    public void ChangedHeadOrFailingSetGetsFreshAttempt(bool changeHead)
    {
        using var fixture = new UnstartedBaselineFixture();
        var originalHead = fixture.Head;
        var originalFailure = fixture.Failure;
        fixture.Tick();
        if (changeHead)
            fixture.Head = "def5678";
        else
            fixture.Failure = "OutsideTests.DifferentFailure";
        fixture.Tick();
        Assert.Equal(2, fixture.Runs);
        Assert.Empty(BaselineAbsences(fixture.Goal));

        fixture.Head = originalHead;
        fixture.Failure = originalFailure;
        fixture.Tick();
        Assert.Equal(3, fixture.Runs);
        Assert.Empty(BaselineAbsences(fixture.Goal));
        fixture.Tick();
        Assert.Equal(4, fixture.Runs);
        Assert.Single(BaselineAbsences(fixture.Goal));
        AssertDeveloperRoute(fixture, fixture.CandidateReceipt().ReceiptId);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData("running")]
    [InlineData("fault")]
    [InlineData("absent-arm")]
    [InlineData("unresolved-main")]
    [InlineData("advanced-main")]
    [Trait("Category", "CrossTick")]
    public void RequestedBaselineRecordsMainHeadOrEndsAbsent(string outcome)
    {
        using var repository = outcome == "advanced-main" ? new InProcessGitFixture("linked") : null;
        if (repository is not null)
            repository.Git("commit", "--allow-empty", "-m", "advance candidate");
        var candidateHead = repository?.Git("rev-parse", "HEAD") ?? "abc1234";
        var mainHead = repository?.Git("rev-parse", "trunk") ?? "def5678";
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = FailedReviewerWithBaselineRequest();
            var launches = 0;
            var liveProcesses = new HashSet<int>();
            var currentMainHead = outcome == "unresolved-main" ? string.Empty : mainHead;
            string? escalation = null;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                root, TrunkBranchName.Default, isProcessAlive: liveProcesses.Contains,
                launchOwnedProcess: _ =>
                {
                    var process = 7100 + ++launches;
                    liveProcesses.Add(process);
                    return new ConductorParallelAcceptanceOwnedProcessLaunchResult(process);
                },
                acquireStableSlotLease: (_, _) => null, recentHeartbeatGrace: TimeSpan.Zero);
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(candidateHead),
                resolveAcceptanceHeads: _ => (candidateHead, currentMainHead),
                focusedEvidenceAttemptCoordinator: coordinator,
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) => CandidateOnlyRed(request, candidateHead, "OutsideTests.FailingMethod"),
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                    kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind),
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, result, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, result, receipt),
                writeEscalation: (_, _, message) => escalation = message);

            Tick();
            Complete(Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value])));
            Tick();
            var next = Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value]));
            if (outcome != "unresolved-main")
            {
                Assert.True(next.FocusedEvidenceRunsBaselineArm);
                Assert.Equal(mainHead, next.MainHeadSha);
                currentMainHead = "fed4321";
                Tick();
                var pending = Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value]));
                Assert.Equal(next.AttemptId, pending.AttemptId);
                Assert.Equal(mainHead, pending.MainHeadSha);
                Assert.Equal(2, launches);
                Assert.Empty(BaselineAbsences(goal));
                if (outcome == "running")
                    return;
                if (repository is not null)
                {
                    var forkPoint = repository.Git("rev-parse", "HEAD^");
                    Assert.NotEqual(forkPoint, mainHead);
                    var verifier = new MergeBaseBaselineVerifier();
                    var workspace = OrchestratorWorkspace.ForDirectory(root);
                    var target = new KeyedRepositoryEvidenceTarget("fixture", repository.Worktree, root, "trunk", new(), candidateHead);
                    var result = Complete(pending, (candidate, request, lease, token) =>
                        FindingBaselineRecovery.CreatePinnedBaselineRunner(candidate, pending.MainHeadSha!, workspace, verifier, target)
                            (goal, request, lease, token));

                    Assert.Equal(mainHead, verifier.IntegrationBranch);
                    var arm = Assert.Single(result.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
                    Assert.Equal(FindingEvidenceArmDisposition.Green, arm.Disposition);
                    Assert.Equal(forkPoint, arm.Sha);
                    var completed = Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value]));
                    Assert.Equal(pending.AttemptId, completed.AttemptId);
                    Assert.Equal(mainHead, completed.MainHeadSha);
                    Assert.True(File.Exists(completed.ResultPath));
                    return;
                }

                if (outcome == "fault")
                    liveProcesses.Clear();
                else
                    Complete(next);
                Tick();
                next = Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value]));
            }
            Assert.False(next.FocusedEvidenceRunsBaselineArm);
            Complete(next);
            Tick();
            Assert.Single(BaselineAbsences(goal));
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var retry = Assert.Single(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried && evt.TaskId == developer.Id);
            Assert.Contains("Baseline unavailable; candidate_rerun_receipt_id=", retry.Message, StringComparison.Ordinal);
            Assert.Null(escalation);
            Assert.Equal(outcome == "unresolved-main" ? 2 : 3, launches);

            void Tick() => driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            FocusedEvidenceRunResult Complete(ConductorParallelAcceptanceAttempt attempt,
                Func<ConductorParallelAcceptanceCandidate, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult>? runBaseline = null)
            {
                liveProcesses.Clear();
                var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], candidateHead, attempt.MainHeadSha);
                FocusedEvidenceRunResult? result = null;
                ConductorParallelAcceptanceAttemptCoordinator.RunPreReviewEvidenceAttempt(
                    coordinator, attempt, candidate, ConductorAutonomyPolicy.Permissive,
                    (attemptCandidate, request, lease, runBaselineArm, token) =>
                    {
                        result = runBaselineArm && runBaseline is not null
                            ? runBaseline(attemptCandidate, request, lease, token)
                            : CandidateOnlyRed(request, candidateHead, "OutsideTests.FailingMethod");
                        return ConductorParallelAcceptanceRunResult.Focused(attemptCandidate, result);
                    });
                return Assert.IsType<FocusedEvidenceRunResult>(result);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IEnumerable<ProgressEvent> BaselineAbsences(Goal goal) =>
        goal.Timeline.Where(evt =>
            evt.Message.StartsWith("finding-evidence disposition=baseline-arm-absent;", StringComparison.Ordinal));

    private static bool IsUnstartedBaseline(ProgressEvent evt) =>
        evt.Message.StartsWith("finding-baseline-unstarted ", StringComparison.Ordinal);

    private static void AssertDeveloperRoute(UnstartedBaselineFixture fixture, string receiptId)
    {
        var developer = fixture.Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        Assert.Equal(developer.Id, fixture.RetriedTaskId);
        Assert.StartsWith("ACTIONABLE_CANDIDATE_RED ", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Contains($"receipt_id={receiptId};", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Contains($"failing_tests={fixture.Failure}", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Contains("Baseline unavailable;", fixture.RetryMessage, StringComparison.Ordinal);
        Assert.Null(fixture.Escalation);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal) FailedReviewerWithBaselineRequest(string findingPath = "tests/receipts")
    {
        var (kernel, goal) = SoftwareGoal();
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        foreach (var task in goal.Tasks.Where(task => task.Id != reviewer.Id))
            PassVerification(kernel, goal, task, hasCommittedChanges: task.RequiredRole == AgentRole.Developer);
        var finding = EvidenceFindingWithRequest("Run focused evidence", "bounded-baseline", classes: ["OutsideTests"]);
        FailReviewerNeedsWork(kernel, goal, reviewer, "candidate RED needs a usable baseline",
            findings: [finding with { Location = finding.Location with { File = findingPath } }]);
        return (kernel, goal);
    }

    private static FocusedEvidenceRunResult CandidateOnlyRed(string request, string head, string failure)
    {
        var red = CandidateRedFindingEvidence(request, head, failure);
        return red with { Arms = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() };
    }

    private sealed class MergeBaseBaselineVerifier : IGoalAcceptanceVerifier
    {
        internal string? IntegrationBranch { get; private set; }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath, GoalId? goalId, IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Expected focused evidence.");

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath, GoalId? goalId, string request, IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null, DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Assert.True(runBaselineArm);
            var context = Assert.IsAssignableFrom<IAcceptanceRunExecutionContext>(executionOwner);
            IntegrationBranch = context.IntegrationBranch;
            var candidateHead = InProcessGitFixture.Run(worktreePath, "rev-parse", "HEAD");
            var forkPoint = InProcessGitFixture.Run(worktreePath, "merge-base", candidateHead, context.IntegrationBranch);
            var result = CandidateRedFindingEvidence(request, candidateHead, "OutsideTests.FailingMethod");
            var baseline = Assert.Single(result.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
            return Task.FromResult(result with
            {
                Arms = [.. result.Arms!.Where(arm => arm.Arm != FindingEvidenceArm.Baseline), baseline with { Sha = forkPoint }]
            });
        }
    }

    private sealed class UnstartedBaselineFixture : IDisposable
    {
        private const string CandidateAddedPath = "src/CandidateAddedReader.cs";
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly bool _captureRedTerminal;
        private AgentOrchestratorKernel _kernel;
        private ConductorDriver _driver;
        private bool _refuseNextLaunch;
        private string? _candidateTrxPath;
        private string? _candidateNormalizedPath;

        internal UnstartedBaselineFixture(string findingPath = "tests/receipts", bool captureRedTerminal = false)
        {
            _captureRedTerminal = captureRedTerminal;
            (_kernel, Goal) = FailedReviewerWithBaselineRequest(findingPath);
            _driver = CreateDriver();
        }

        internal Goal Goal { get; private set; }
        internal string Head { get; set; } = "abc1234";
        internal string Failure { get; set; } = "OutsideTests.FailingMethod";
        internal int Runs { get; private set; }
        internal int RefusedLaunches { get; private set; }
        internal int Dispatches { get; private set; }
        internal OrchestratorSnapshot? RedTerminalSnapshot { get; private set; }
        internal string? Escalation { get; private set; }
        internal TaskId? RetriedTaskId { get; private set; }
        internal string? RetryMessage { get; private set; }

        internal void RecordGuardFailure(string message, bool normalizedOnly)
        {
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, CandidateAddedPath), "public sealed class CandidateAddedReader { }");
            File.WriteAllText(Path.Combine(_root, "tests/OutsideTests.cs"),
                "public sealed class OutsideTests { public void FailingMethod() { } }");
            if (normalizedOnly)
            {
                _candidateNormalizedPath = Path.Combine(_root, "candidate.ctrf.json");
                NormalizedTestResultWriter.Write(_candidateNormalizedPath, "crosswalk",
                    [new TestResult(Failure, Failure, null, [], TestResultStatus.Failed, null, message,
                        null, [], null, null, "crosswalk")]);
                return;
            }

            _candidateTrxPath = Path.Combine(_root, "candidate.trx");
            File.WriteAllText(_candidateTrxPath, $"""
                <TestRun>
                  <TestDefinitions>
                    <UnitTest id="guard">
                      <TestMethod className="OutsideTests" name="FailingMethod" />
                    </UnitTest>
                  </TestDefinitions>
                  <Results>
                    <UnitTestResult testId="guard" outcome="Failed">
                      <Output><ErrorInfo><Message>{message}</Message></ErrorInfo></Output>
                    </UnitTestResult>
                  </Results>
                  <ResultSummary outcome="Failed"><Counters total="1" executed="1" passed="0" failed="1" /></ResultSummary>
                </TestRun>
                """);
        }

        internal void Tick(int count = 1)
        {
            for (var tick = 0; tick < count; tick++)
                _driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive);
        }

        internal void Reconstruct(OrchestratorSnapshot? snapshot = null)
        {
            _kernel = AgentOrchestratorKernel.FromSnapshot(snapshot ?? _kernel.ExportSnapshot());
            Goal = _kernel.GetGoal(Goal.Id);
            Escalation = RetryMessage = null;
            RetriedTaskId = null;
            _driver = CreateDriver();
        }

        internal FindingEvidenceReceipt CandidateReceipt()
        {
            var verification = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer).VerificationHistory.Last();
            var receiptId = Assert.Single(verification.MergedReviewFindings!).EvidenceOutcome?.ReceiptId;
            return Assert.Single(verification.FindingEvidenceReceipts!, receipt => receipt.ReceiptId == receiptId);
        }

        internal string[] AttemptFiles() =>
            Directory.GetFiles(_root, "*.attempt.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private ConductorDriver CreateDriver() => MakeDriver(
            dispatchAndStart: _ =>
            {
                Dispatches++;
                return DispatchStartOutcome.Started();
            },
            getPreReviewEvidenceContext: _ => NoPreReviewContext(Head),
            resolveAcceptanceHeads: _ => (Head, "feed123"),
            focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                _root, TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null,
                readPreReviewEvidenceCapacity: _ =>
                {
                    if (!_refuseNextLaunch)
                        return new WorkerBuildCapacitySnapshot(2, 2, 0, true);
                    _refuseNextLaunch = false;
                    RefusedLaunches++;
                    return new WorkerBuildCapacitySnapshot(0, 2, 0, true);
                }),
            getLandingFileScopes: _ => _candidateTrxPath is null && _candidateNormalizedPath is null
                ? [] : [CandidateAddedPath],
            executionDirectory: _root,
            runFocusedEvidence: (_, request) =>
            {
                Runs++;
                _refuseNextLaunch = true;
                var red = CandidateOnlyRed(request, Head, Failure);
                if (_candidateTrxPath is null && _candidateNormalizedPath is null)
                    return red;

                var candidate = Assert.Single(red.Arms!);
                var check = Assert.Single(candidate.Checks) with
                {
                    TestResultPaths = _candidateTrxPath is { } trx ? [trx] : null,
                    NormalizedTestResultPaths = _candidateNormalizedPath is { } normalized ? [normalized] : null
                };
                return red with { Checks = [check], Arms = [candidate with { Checks = [check] }] };
            },
            retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
            {
                RetriedTaskId = taskId;
                RetryMessage = message;
                return _kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
            },
            recordFindingEvidenceRequest: (goalId, taskId, message) =>
            {
                _kernel.RecordFindingEvidenceRequest(goalId, taskId, message);
                if (_captureRedTerminal && message.StartsWith(CandidateRerunRedPrefix, StringComparison.Ordinal))
                    RedTerminalSnapshot = _kernel.ExportSnapshot();
            },
            recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                _kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
            writeEscalation: (_, _, message) => Escalation = message);
    }

    [Theory]
    [InlineData("fault")]
    [InlineData("cancelled")]
    [InlineData("rejected")]
    [InlineData("apparatus")]
    public void CandidateRerunUsesPositiveExecutionEvidence(string rerunOutcome)
    {
        const string candidateSha = "abc1234";
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.Where(task => task.RequiredRole != AgentRole.Reviewer))
                PassVerification(kernel, goal, task, hasCommittedChanges: task == developer);
            FailReviewerNeedsWork(kernel, goal, reviewer, "candidate RED needs a usable baseline",
                findings: [EvidenceFindingWithRequest("Run focused evidence", "rerun-fault",
                    classes: ["ConductorDriverTests"])]);

            var runs = 0;
            var retried = new List<TaskId>();
            string? escalation = null;
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(candidateSha),
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    root, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) =>
                {
                    runs++;
                    var red = CandidateRedFindingEvidence(
                        request, candidateSha, "OutsideTests.FailingMethod(passed: True)");
                    if (runs == 3)
                    {
                        return rerunOutcome switch
                        {
                            "cancelled" => throw new OperationCanceledException("rerun cancelled"),
                            "fault" => throw new InvalidOperationException("rerun executor failed"),
                            "rejected" => red with { Accepted = false },
                            "apparatus" => red with
                            {
                                Arms = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate)
                                    .Select(arm => arm with
                                    {
                                        Disposition = FindingEvidenceArmDisposition.ApparatusFailure,
                                        Passed = false
                                    }).ToArray(),
                                OutcomeReason = FindingEvidenceOutcomeReason.ApparatusFailure
                            },
                            _ => throw new InvalidOperationException("Unknown rerun outcome.")
                        };
                    }
                    if (runs == 4)
                    {
                        var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                            root, request, candidateSha);
                        return green with
                        {
                            Arms = green.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray(),
                            OutcomeReason = FindingEvidenceOutcomeReason.ValidEvidence
                        };
                    }
                    return runs == 1
                        ? red with { Arms = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() }
                        : red with
                        {
                            Arms = red.Arms!.Select(arm => arm.Arm == FindingEvidenceArm.Baseline
                                ? arm with { Disposition = FindingEvidenceArmDisposition.ApparatusFailure, Passed = false }
                                : arm).ToArray()
                        };
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                {
                    retried.Add(taskId);
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                writeEscalation: (_, _, message) => escalation = message);

            for (var tick = 0; tick < 5 && runs < 3; tick++)
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(3, runs);
            Assert.DoesNotContain(developer.Id, retried);
            Assert.DoesNotContain(goal.Timeline, evt =>
                evt.Message.Contains("disposition=candidate-rerun-red", StringComparison.Ordinal));
            if (rerunOutcome == "cancelled")
            {
                Assert.Null(escalation);
                Assert.DoesNotContain(goal.Timeline, evt =>
                    evt.Message.Contains("disposition=candidate-rerun-unusable", StringComparison.Ordinal));
                for (var tick = 0; tick < 4 && retried.Count == 0; tick++)
                    driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
                Assert.Equal(4, runs);
                Assert.Equal([reviewer.Id], retried);
            }
            else
            {
                Assert.Contains("Baseline execution failure", escalation, StringComparison.Ordinal);
                Assert.Single(goal.Timeline.Where(evt =>
                    evt.Message.Contains("disposition=candidate-rerun-unusable", StringComparison.Ordinal)));
                Assert.Empty(retried);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(nameof(ConductorBatchLoopTestsReapFault), true)]
    [InlineData("OtherBatchLoopTestsReapFault", false)]
    public void CandidateRerunRequiresExecutedBaseClassCoverage(string executedClass, bool expectedGreen)
    {
        const string candidateSha = "abc1234";
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.Where(task => task.RequiredRole != AgentRole.Reviewer))
                PassVerification(kernel, goal, task, hasCommittedChanges: task == developer);
            FailReviewerNeedsWork(kernel, goal, reviewer, "candidate RED needs a usable baseline",
                findings: [EvidenceFindingWithRequest("Run focused evidence", "rerun-base-coverage",
                    classes: [nameof(ConductorBatchLoopTests)])]);

            var runs = 0;
            var retried = new List<TaskId>();
            string? escalation = null;
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(candidateSha),
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    root, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) =>
                {
                    runs++;
                    Assert.Equal("Infrastructure.Tests:ConductorBatchLoopTests", request);
                    if (runs == 3)
                    {
                        var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                            root, request, candidateSha, [executedClass]);
                        return green with
                        {
                            Arms = green.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray(),
                            OutcomeReason = FindingEvidenceOutcomeReason.ValidEvidence
                        };
                    }
                    var red = CandidateRedFindingEvidence(
                        request, candidateSha, "OutsideTests.FailingMethod(passed: True)");
                    return runs == 1
                        ? red with { Arms = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() }
                        : red with
                        {
                            Arms = red.Arms!.Select(arm => arm.Arm == FindingEvidenceArm.Baseline
                                ? arm with { Disposition = FindingEvidenceArmDisposition.ApparatusFailure, Passed = false }
                                : arm).ToArray()
                        };
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                {
                    retried.Add(taskId);
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                writeEscalation: (_, _, message) => escalation = message);

            for (var tick = 0; tick < 5 && runs < 3; tick++)
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(3, runs);
            Assert.DoesNotContain(goal.Timeline, evt =>
                evt.Message.Contains("disposition=candidate-rerun-red", StringComparison.Ordinal));
            if (expectedGreen)
            {
                Assert.Equal([reviewer.Id], retried);
                Assert.Single(goal.Timeline.Where(evt =>
                    evt.Message.Contains("disposition=candidate-rerun-green", StringComparison.Ordinal)));
                Assert.DoesNotContain(goal.Timeline, evt =>
                    evt.Message.Contains("disposition=candidate-rerun-unusable", StringComparison.Ordinal));
                Assert.Null(escalation);
            }
            else
            {
                Assert.Empty(retried);
                Assert.Single(goal.Timeline.Where(evt =>
                    evt.Message.Contains("disposition=candidate-rerun-unusable", StringComparison.Ordinal)));
                Assert.DoesNotContain(goal.Timeline, evt =>
                    evt.Message.Contains("disposition=candidate-rerun-green", StringComparison.Ordinal));
                Assert.Contains("Baseline execution failure", escalation, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "CrossTick")]
    public void GreenRerunReceiptRunsQueuedRequestBeforeDelivery(bool refuseDispositionWrite, bool refuseCheckpoint)
    {
        const string candidateSha = "abc1234";
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.Where(task => task.RequiredRole != AgentRole.Reviewer))
                PassVerification(kernel, goal, task, hasCommittedChanges: task == developer);
            FailReviewerNeedsWork(kernel, goal, reviewer, "both evidence requests need receipts",
                findings:
                [
                    EvidenceFindingWithRequest("Run candidate evidence", "rerun-green",
                        classes: ["ConductorDriverTests"]),
                    EvidenceFindingWithRequest("Run queued evidence", "queued-green",
                        project: "Core.Tests", classes: ["GoalLifecycleTests"])
                ]);

            var requests = new List<string>();
            var retried = new List<TaskId>();
            var refusedWrites = 0;
            var refuseWrite = refuseDispositionWrite;
            void RefuseRerunDispositionWrite()
            {
                if (!refuseWrite || requests.Count != 3 || !Directory.EnumerateFiles(Path.Combine(root, goal.Id.Value), "*.attempt.json")
                    .Select(File.ReadAllText).Any(metadata =>
                        metadata.Contains("candidate-rerun", StringComparison.Ordinal) &&
                        metadata.Contains("\"focusedEvidenceReceiptId\": \"finding-evidence-", StringComparison.Ordinal))) return;
                refusedWrites++;
                throw new IOException("Injected failure writing the GREEN rerun disposition.");
            }

            ConductorDriver CreateDriver() => MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(candidateSha),
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    root, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null,
                    conductEventLogWriter: new ConductEventLogWriter(Path.Combine(root, "conduct.jsonl"),
                        beforeRequiredEventDrain: RefuseRerunDispositionWrite)),
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) =>
                {
                    requests.Add(request);
                    if (requests.Count is 3 or 4)
                    {
                        var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                            root, request, candidateSha);
                        return green with
                        {
                            Arms = green.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray(),
                            OutcomeReason = FindingEvidenceOutcomeReason.ValidEvidence
                        };
                    }
                    var red = CandidateRedFindingEvidence(
                        request, candidateSha, "OutsideTests.FailingMethod(passed: True)");
                    return requests.Count == 1
                        ? red with { Arms = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() }
                        : red with
                        {
                            Arms = red.Arms!.Select(arm => arm.Arm == FindingEvidenceArm.Baseline
                                ? arm with { Disposition = FindingEvidenceArmDisposition.ApparatusFailure, Passed = false }
                                : arm).ToArray()
                        };
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                {
                    retried.Add(taskId);
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt));

            var driver = CreateDriver();
            var policy = ConductorAutonomyPolicy.Permissive;
            var observed = FailedGoalFindingObservation.None;
            var rejectCheckpoint = refuseCheckpoint;
            OrchestratorSnapshot? checkpoint = null;
            void Checkpoint(GoalId goalId)
            {
                Assert.Equal(goal.Id, goalId);
                Assert.Single(driver.FocusedEvidenceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value])
                    .Where(attempt => attempt.FocusedEvidenceBatchId?.EndsWith("-candidate-rerun", StringComparison.Ordinal) == true));
                if (rejectCheckpoint)
                    throw new IOException("Injected GREEN rerun checkpoint failure.");
                checkpoint = kernel.ExportSnapshot();
            }
            driver.CheckpointFindingEvidenceCompletion = Checkpoint;

            void ObserveRerun()
            {
                for (var tick = 0; tick < 5 && requests.Count < 3; tick++)
                    Assert.True(driver.TryBuildFindingEvidenceRequest(goal, reviewer, policy, out observed));
            }
            if (refuseCheckpoint)
                Assert.Equal("Injected GREEN rerun checkpoint failure.", Assert.Throws<IOException>(ObserveRerun).Message);
            else
                ObserveRerun();

            Assert.Equal(3, requests.Count);
            Assert.Empty(retried);
            if (refuseDispositionWrite || refuseCheckpoint)
            {
                if (refuseDispositionWrite)
                {
                    Assert.True(refusedWrites > 0);
                    Assert.Equal(FailedGoalFindingObservationKind.FindingEvidenceReceiptPersistenceFailed, observed.Kind);
                    Assert.Null(observed.BatchClosure);
                }
                Assert.Null(checkpoint);
                Assert.DoesNotContain(reviewer.VerificationHistory.SelectMany(record => record.FindingEvidenceReceipts ?? []),
                    receipt => receipt.Passed);
                Assert.DoesNotContain(goal.Timeline, item =>
                    item.Message.Contains("disposition=candidate-rerun-green;", StringComparison.Ordinal));
                Assert.Single(driver.FocusedEvidenceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value])
                    .Where(attempt => attempt.FocusedEvidenceBatchId?.EndsWith("-candidate-rerun", StringComparison.Ordinal) == true));
                kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
                goal = kernel.GetGoal(goal.Id);
                reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
                refuseWrite = false;
                rejectCheckpoint = false;
                driver = CreateDriver();
                driver.CheckpointFindingEvidenceCompletion = Checkpoint;
                Assert.True(driver.TryBuildFindingEvidenceRequest(goal, reviewer, policy, out observed));
                Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, observed.Kind);
                Assert.Equal(3, requests.Count);
            }

            kernel = AgentOrchestratorKernel.FromSnapshot(Assert.IsType<OrchestratorSnapshot>(checkpoint));
            goal = kernel.GetGoal(goal.Id);
            reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            driver = CreateDriver();
            var first = reviewer.VerificationHistory.Last().MergedReviewFindings!
                .Single(finding => finding.StableId == "rerun-green");
            var firstReceipt = Assert.Single(reviewer.VerificationHistory.Last().FindingEvidenceReceipts!
                .Where(receipt => receipt.ReceiptId == first.EvidenceOutcome?.ReceiptId));
            Assert.False(string.IsNullOrWhiteSpace(firstReceipt.ExecutionBasisIdentity));
            Assert.Contains(firstReceipt.RequestDispositions!, disposition =>
                disposition.FindingStableId == "rerun-green" &&
                disposition.Disposition.StartsWith("executed-", StringComparison.Ordinal));
            var rerunEvent = Assert.Single(goal.Timeline.Where(evt =>
                evt.Message.Contains("disposition=candidate-rerun-green", StringComparison.Ordinal)));
            Assert.Contains($"receipt_id={firstReceipt.ReceiptId}", rerunEvent.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(driver.FocusedEvidenceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value]),
                attempt => attempt.FocusedEvidenceBatchId?.EndsWith("-candidate-rerun", StringComparison.Ordinal) == true);

            var identity = Assert.IsType<FindingEvidenceBatchIdentity>(FindingRoundBatchCoordinator.Identity(driver, goal, reviewer));
            var pending = FindingRoundBatchAccounting.Summarize(goal, reviewer, identity, "pending");
            Assert.Equal(1, pending.ReviewerCallsAvoided);
            Assert.Equal(0, pending.TesterCallsAvoided);
            var witness = Assert.Single(pending.EligibilityWitnesses, item => item.ReceiptId == firstReceipt.ReceiptId);
            Assert.Equal(AgentRole.Reviewer, witness.Role);
            Assert.Empty(retried);

            for (var tick = 0; tick < 4 && retried.Count == 0; tick++)
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(4, requests.Count);
            Assert.Contains(requests, request => request.Contains("Core.Tests:GoalLifecycleTests", StringComparison.Ordinal));
            Assert.Equal([reviewer.Id], retried);
            Assert.DoesNotContain(developer.Id, retried);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
