using System.Text.Json;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static ConductorDriverSharedHelpers;

// Parallel-safe. Dispatch and focused execution are faked, and evidence files use a private directory.
public sealed class TesterDeveloperOwnedFindingRouteTests
{
    private const string Candidate = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherCandidate = "abcdef0123456789abcdef0123456789abcdef01";
    private const string TestFile = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProcessSpawningExclusivityRecord.cs";
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;
    private static readonly ReviewFinding Finding = new("bridge-reason-evidence-gap", ReviewFindingState.Open,
        new(TestFile, "Bridge row"), "The Bridge row should cite the measured duration from its receipt.",
        FindingSeverity.Blocking, FindingCategory.Correctness);

    [Fact]
    public void FirstDeveloperOwnedFindingRoutesUniqueDeveloperAndSpendsOneReviewRound()
    {
        var replay = new Replay();
        replay.Raise(Finding);
        Assert.Same(replay.Developer, TesterFindingDeveloperTargetPolicy.Select(replay.Goal, replay.Tester));
        Assert.Empty(replay.BudgetedRetries);
        Assert.Equal(1, replay.Budget.Round);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(replay.Advance());

        Assert.Equal(replay.Developer.Id, Assert.Single(replay.Dispatches));
        var retry = Assert.Single(replay.BudgetedRetries);
        Assert.Equal(replay.Developer.Id, retry.TaskId);
        Assert.Contains(Finding.StableId, retry.Message);
        Assert.Contains(Finding.Location.ToString(), retry.Message);
        Assert.Contains(Finding.Description, retry.Message);
        Assert.Equal(2, replay.Budget.Round);
    }

    [Fact]
    public void RepeatedFindingOnSameReviewedCommitDispatchesNoTesterRetryAndSpendsNoRound()
    {
        var replay = new Replay();
        replay.Raise(Finding);
        replay.RetryTesterAsBefore();
        var updated = Finding with { Description = "The auto-review-retry note cites a receipt without the measured duration." };
        replay.Raise(updated, companion: Finding with
        {
            StableId = "another-bridge-finding",
            Location = new(TestFile, "Another Bridge row")
        });
        Assert.Same(replay.Developer, TesterFindingDeveloperTargetPolicy.Select(replay.Goal, replay.Tester));
        var priorRetry = Assert.Single(replay.BudgetedRetries);
        Assert.Equal(replay.Tester.Id, priorRetry.TaskId);
        var before = replay.Budget;

        Assert.IsType<ConductorAdvanceOutcome.Executed>(replay.Advance());

        Assert.Equal(replay.Developer.Id, Assert.Single(replay.Dispatches));
        var route = Assert.Single(replay.RetryNotes);
        Assert.Equal(replay.Developer.Id, route.Task);
        Assert.Contains($"stable_id={Finding.StableId}", route.Note);
        Assert.Contains("The auto-review\u2011retry note cites a receipt without the measured duration.", route.Note);
        Assert.Equal(priorRetry, Assert.Single(replay.BudgetedRetries));
        Assert.Equal(before, replay.Budget);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterveningDeveloperRoundOrNewReviewedCommitIsNotARepeat(bool developerRan)
    {
        var currentCandidate = developerRan ? Candidate : OtherCandidate;
        var replay = new Replay(currentCandidate);
        replay.Raise(Finding, Candidate);
        replay.RetryTesterAsBefore();
        if (developerRan)
        {
            replay.Kernel.RetryTask(replay.Goal.Id, replay.Developer.Id, "Replay a Developer round without changes.",
                RetryCause.NewSourceFinding, invalidateDownstream: false);
            replay.CompleteDeveloper(currentCandidate, baseCommit: currentCandidate);
        }
        // Keep the stable id and test the candidate/round keys without triggering the separate
        // stagnation rule for identically worded findings with an untouched-file proof.
        replay.Raise(Finding with { Description = "Cite the measured Bridge duration from the receipt." }, currentCandidate);
        Assert.Same(replay.Developer, TesterFindingDeveloperTargetPolicy.Select(replay.Goal, replay.Tester));
        var before = replay.Budget.Round;

        var outcome = replay.Advance(currentCandidate);
        Assert.True(outcome is ConductorAdvanceOutcome.Executed,
            outcome is ConductorAdvanceOutcome.Held held ? held.Reason : outcome.ToString());

        Assert.Equal(replay.Developer.Id, Assert.Single(replay.Dispatches));
        Assert.Equal(replay.Developer.Id, replay.BudgetedRetries.Last().TaskId);
        Assert.Equal(before + 1, replay.Budget.Round);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyStartedDeveloperProcessBreaksRepeatWhenThereIsNoVerification(bool processStarted)
    {
        var replay = new Replay();
        replay.Raise(Finding);
        replay.RetryTesterAsBefore();
        var previous = Assert.Single(replay.Developer.VerificationHistory);
        replay.PrepareDeveloperRound(processStarted);
        replay.Raise(Finding);

        Assert.Equal(previous, Assert.Single(replay.Developer.VerificationHistory));
        var trigger = TesterFindingOwnerRoute.BuildTrigger(
            replay.Goal, replay.Tester, replay.Tester.LastVerification!.MergedReviewFindings!, executionDirectory: null)!;
        var repeated = TesterDeveloperOwnedFindingDecision.TryObserveRepeat(
            MakeDriver(), replay.Goal, trigger, out var observation);

        Assert.Equal(!processStarted, repeated);
        if (!processStarted)
        {
            Assert.Equal(FailedGoalFindingObservationKind.FindingRouteUnavailable, observation.Kind);
            Assert.Contains($"stable_id={Finding.StableId}", observation.Evidence);
        }
    }

    [Fact]
    public void RepeatedFindingWithoutDeveloperTargetStopsNamingStableId()
    {
        var replay = new Replay(OtherCandidate);
        replay.Raise(Finding);
        replay.RetryTesterAsBefore();
        replay.Raise(Finding);
        Assert.Null(TesterFindingDeveloperTargetPolicy.Select(replay.Goal, replay.Tester));
        var before = replay.Budget;

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(replay.Advance());

        Assert.Contains($"stable_id={Finding.StableId}", replay.Escalation);
        Assert.Contains("Operator decision required", replay.Escalation);
        Assert.Empty(replay.Dispatches);
        Assert.Empty(replay.RetryNotes);
        Assert.Equal(before, replay.Budget);
    }

    [Theory]
    [InlineData(FindingCategory.TestEvidence)]
    [InlineData(FindingCategory.Correctness)]
    public void TypedEvidenceRequestFindingKeepsExistingRoute(FindingCategory category)
    {
        var replay = new Replay();
        var finding = Finding with
        {
            Category = category,
            EvidenceRequest = new FindingEvidenceRequest([new("Infrastructure.Tests", "AlphaTests")])
        };
        replay.Raise(finding);
        replay.RetryTesterAsBefore();
        replay.Raise(finding);
        var recorded = Assert.Single(replay.Tester.LastVerification!.MergedReviewFindings!);
        Assert.NotNull(recorded.EvidenceRequest);
        Assert.False(TesterDeveloperOwnedFindingDecision.HasDeveloperOwnedFinding(replay.Goal, [recorded]));

        var requests = new List<string>();
        var artifactRoot = ConductorDriverTests.CreateTempDirectory();
        try
        {
            replay.Advance(runFocusedEvidence: (_, request) =>
            {
                requests.Add(request);
                return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(artifactRoot, request, Candidate);
            });

            Assert.Equal("Infrastructure.Tests:AlphaTests", Assert.Single(requests));
            Assert.DoesNotContain(replay.RetryNotes, retry => retry.Task == replay.Developer.Id);
            Assert.DoesNotContain(replay.Dispatches, task => task == replay.Developer.Id);
        }
        finally
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void SettledEvidenceBatchUsesDeveloperOwnershipForSeparateBlocker(bool repeat, bool ownsCandidate)
    {
        var replay = new Replay(ownsCandidate ? Candidate : OtherCandidate);
        if (repeat)
        {
            replay.Raise(Finding);
            replay.RetryTesterAsBefore();
        }
        var evidence = Finding with
        {
            StableId = "bridge-evidence-request",
            Location = new(TestFile, "Bridge coverage"),
            Description = "The focused evidence should cover the Bridge cases.",
            Category = FindingCategory.TestEvidence,
            Severity = FindingSeverity.Advisory,
            EvidenceRequest = new FindingEvidenceRequest([new("Infrastructure.Tests", "AlphaTests")])
        };
        replay.Raise(Finding, companion: evidence);
        Assert.Equal(ownsCandidate ? replay.Developer : null,
            TesterFindingDeveloperTargetPolicy.Select(replay.Goal, replay.Tester));
        var budgetBefore = replay.Budget;
        var retriesBefore = replay.BudgetedRetries.ToArray();
        var requests = new List<string>();
        var artifactRoot = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var outcome = replay.Advance(runFocusedEvidence: (_, request) =>
            {
                requests.Add(request);
                var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(artifactRoot, request, Candidate);
                return green with { Arms = green.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray() };
            });

            Assert.Equal("Infrastructure.Tests:AlphaTests", Assert.Single(requests));
            Assert.Single(replay.Goal.Timeline.Where(item =>
                item.Message.StartsWith("finding-evidence batch-closed;", StringComparison.Ordinal)));
            if (ownsCandidate)
            {
                Assert.IsType<ConductorAdvanceOutcome.Executed>(outcome);
                Assert.Equal(replay.Developer.Id, Assert.Single(replay.Dispatches));
                var retry = Assert.Single(replay.RetryNotes);
                Assert.Equal(replay.Developer.Id, retry.Task);
                Assert.Contains(Finding.StableId, retry.Note);
                Assert.Contains(Finding.Location.ToString(), retry.Note);
                Assert.Contains(Finding.Description, retry.Note);
            }
            else
            {
                Assert.IsType<ConductorAdvanceOutcome.Escalated>(outcome);
                Assert.Contains($"stable_id={Finding.StableId}", replay.Escalation);
                Assert.Contains("Operator decision required", replay.Escalation);
                Assert.Empty(replay.Dispatches);
                Assert.Empty(replay.RetryNotes);
            }

            if (repeat)
            {
                Assert.Equal(retriesBefore, replay.BudgetedRetries);
                Assert.Equal(budgetBefore, replay.Budget);
            }
            else
            {
                Assert.Equal(replay.Developer.Id, Assert.Single(replay.BudgetedRetries).TaskId);
                Assert.Equal(budgetBefore.Round + 1, replay.Budget.Round);
            }
        }
        finally
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
    }

    [Fact]
    public void ClarificationOwnedFindingKeepsExistingRoute()
    {
        var replay = new Replay();
        var finding = Finding with
        {
            Category = FindingCategory.SpecDefect,
            Location = new(ReviewFindingConvergence.NoFileAnchor, "Bridge criterion")
        };
        replay.Raise(finding);
        replay.RetryTesterAsBefore();
        replay.Raise(finding);
        var before = replay.Budget;

        Assert.IsType<ConductorAdvanceOutcome.Held>(replay.Advance());

        var request = Assert.Single(replay.Kernel.HumanInputRequests);
        Assert.Equal(HumanWaitKind.SpecClarification, request.Kind);
        Assert.Contains($"stable_id={finding.StableId}", request.Question);
        Assert.Empty(replay.Dispatches);
        Assert.Empty(replay.RetryNotes);
        Assert.Equal(before, replay.Budget);
    }

    private sealed class Replay
    {
        private const string WorkingDirectory = @"C:\replay";
        private readonly ReplayClock _clock = new();
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal TaskSpec Tester { get; }
        internal TaskSpec Developer { get; }
        internal List<TaskId> Dispatches { get; } = [];
        internal List<(TaskId Task, string Note)> RetryNotes { get; } = [];
        internal string? Escalation { get; private set; }
        internal ReviewRetryBudgetState Budget => ReviewRetryBudgetLedger.Evaluate(Goal);
        internal IEnumerable<ProgressEvent> BudgetedRetries => Goal.Timeline.Where(entry =>
            entry.Kind == ProgressKind.TaskRetried && entry.Message.Contains("auto-review-retry", StringComparison.OrdinalIgnoreCase));

        internal Replay(string developerCommit = Candidate)
        {
            Kernel = new AgentOrchestratorKernel(_clock);
            Goal = GoalLifecycleCommands.CreateAndActivateGoal(Kernel, DefaultAgents(), "Review retry goal");
            Tester = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            Developer = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            foreach (var prerequisite in Goal.Tasks.TakeWhile(task => task.Id != Developer.Id))
            {
                RecordDispatch(prerequisite, "prepare", baseCommit: null);
                _clock.Step();
                Kernel.RecordTaskVerification(Goal.Id, prerequisite.Id, new TaskVerificationRecord(
                    "prepare", WorkingDirectory, 0, "ok", "", _clock.UtcNow));
                Assert.Equal(WorkTaskStatus.Completed, prerequisite.Status);
            }
            CompleteDeveloper(developerCommit);
        }

        internal void PrepareDeveloperRound(bool processStarted)
        {
            Kernel.RetryTask(Goal.Id, Developer.Id, "Prepare an intervening Developer round.",
                RetryCause.NewSourceFinding, invalidateDownstream: false);
            RecordDispatch(Developer, "develop", Candidate);
            if (!processStarted) return;

            _clock.Step();
            var process = new TaskProcessRecord(
                12345, "develop", WorkingDirectory, "stdout", "stderr", "exit",
                _clock.UtcNow, CompletedAt: null, ExitCode: null);
            Kernel.RecordTaskProcessStarted(Goal.Id, Developer.Id, process);
            _clock.Step();
            Kernel.RecordTaskProcessCancelled(Goal.Id, Developer.Id,
                process with { CompletedAt = _clock.UtcNow, WasCancelled = true });
        }

        internal void CompleteDeveloper(string commit, string? baseCommit = null)
        {
            RecordDispatch(Developer, "develop", baseCommit);
            Kernel.RecordDispatchResultCommit(Goal.Id, Developer.Id, commit);
            _clock.Step();
            Kernel.RecordTaskVerification(Goal.Id, Developer.Id, new TaskVerificationRecord(
                "develop", WorkingDirectory, 0, "ok", "", _clock.UtcNow, HasCommittedChanges: baseCommit != commit));
            Assert.Equal(WorkTaskStatus.Completed, Developer.Status);
        }

        internal void RetryTesterAsBefore()
        {
            _clock.Step();
            Kernel.RetryTask(Goal.Id, Tester.Id, "auto-review-retry round 1: retry the same Tester task.",
                RetryCause.NewTestFinding, invalidateDownstream: false);
        }

        internal void Raise(ReviewFinding finding, string commit = Candidate, ReviewFinding? companion = null)
        {
            RecordDispatch(Tester, "test", commit);
            ReviewFinding[] findings = companion is null ? [finding] : [finding, companion];
            var stdout = string.Join(Environment.NewLine,
                "WORKER_RESULT:", "files: none", "commands: test", "tests: pass - focused tests passed",
                "commit: none", "blockers: none", $"findings: {JsonSerializer.Serialize(findings)}", "touched_anchors: []",
                "verdict: needs-work", "model_fit: fixture/model - adequate - finding replay",
                "skills: none", "confidence: high", "END_WORKER_RESULT");
            _clock.Step();
            Kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id, new TaskVerificationRecord(
                "test", WorkingDirectory, 0, stdout, "", _clock.UtcNow, WorkerResultPresent: true, ReviewedCommit: commit));
            Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
            var verification = Assert.IsType<TaskVerificationRecord>(Tester.LastVerification);
            Assert.Null(verification.ReviewFindingContractViolation);
            Assert.Equal(commit, verification.ReviewedCommit);
            Assert.Contains(verification.MergedReviewFindings!, recorded =>
                recorded.StableId == finding.StableId && recorded is { State: ReviewFindingState.Open, Severity: FindingSeverity.Blocking });
        }

        internal ConductorAdvanceOutcome Advance(string candidate = Candidate,
            Func<Goal, string, FocusedEvidenceRunResult>? runFocusedEvidence = null)
        {
            var driver = MakeDriver(
                getLandingFileScopes: _ => ["src/Changed.cs"],
                getPreReviewEvidenceContext: _ => NoPreReviewContext(candidate),
                runFocusedEvidence: runFocusedEvidence,
                retryTaskWithCause: (goalId, taskId, note, roundKind, cause) =>
                {
                    var task = Kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: roundKind);
                    RetryNotes.Add((taskId, note));
                    return task;
                },
                dispatchAndStart: goal =>
                {
                    var firstBatch = DispatchReadinessRules.BuildReadyTaskParallelPlan(goal, DefaultAgents()).Batches.First();
                    var target = goal.Tasks.Single(task => firstBatch.IntentIds.Contains(task.Id.Value));
                    Dispatches.Add(target.Id);
                    RecordDispatch(target, "routed", candidate);
                    return DispatchStartOutcome.Started([target]);
                },
                writeEscalation: (_, _, message) => Escalation = message,
                recordFindingEvidenceRequest: (gid, tid, message) => Kernel.RecordFindingEvidenceRequest(gid, tid, message),
                recordFindingEvidenceRun: (gid, tid, message) => Kernel.RecordFindingEvidenceRun(gid, tid, message),
                recordFindingEvidenceRequestDispositions: (gid, tid, dispositions) =>
                    Kernel.RecordFindingEvidenceRequestDispositions(gid, tid, dispositions),
                recordFindingEvidenceOutcome: (gid, tid, stableId, outcome, receipt) =>
                    Kernel.RecordFindingEvidenceOutcome(gid, tid, stableId, outcome, receipt));
            driver.FindingEvidenceRequestReceiptRecorder = (gid, tid, receipt, message) =>
                Kernel.RecordFindingEvidenceRequest(gid, tid, receipt, message);
            driver.BeginTick(Kernel, tick: 1);
            _clock.Step();
            return driver.AdvanceOnce(Goal, Policy).Outcome;
        }

        private void RecordDispatch(TaskSpec task, string command, string? baseCommit)
        {
            _clock.Step();
            Kernel.RecordTaskDispatch(Goal.Id, task.Id, new TaskDispatchRecord(
                "test-worker", command, WorkingDirectory, _clock.UtcNow, BaseCommit: baseCommit));
        }
    }

    private sealed class ReplayClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        internal void Step() => UtcNow = UtcNow.AddSeconds(1);
    }
}
