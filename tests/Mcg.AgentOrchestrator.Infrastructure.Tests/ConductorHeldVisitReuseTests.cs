using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorHeldVisitReuseTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Theory]
    [InlineData(ConductorHoldOwner.BackgroundAttempt)]
    [InlineData(ConductorHoldOwner.AcceptanceQueue)]
    [InlineData(ConductorHoldOwner.DurableOutbox)]
    public void UnchangedBackgroundHoldReusesVisitAndPreservesAccounting(ConductorHoldOwner owner)
    {
        var fixture = new Fixture(owner);
        AssertFullHold(fixture.Tick());
        Assert.Equal(1, fixture.Advances);

        var secondTick = fixture.Tick();

        Assert.Equal(1, fixture.Advances);
        Assert.Equal(1, secondTick.Held);
        Assert.Contains(" goals=1 ", WalkPhase(secondTick), StringComparison.Ordinal);
        Assert.Contains(":held-reused", WalkPhase(secondTick), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fingerprint")]
    [InlineData("policy")]
    [InlineData("retry")]
    [InlineData("regate")]
    public void ChangedInputsRequireAnotherFullWalk(string input)
    {
        var fixture = new Fixture();
        AssertFullHold(fixture.Tick());
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
        switch (input)
        {
            case "fingerprint":
                fixture.Kernel.RecordGoalPolicyDecision(fixture.Goal.Id, "Observed new goal evidence between ticks.");
                break;
            case "retry":
                fixture.Goal.RestoreAcceptanceRetryCounts(1, 0);
                break;
            case "regate":
                fixture.Goal.RestoreAcceptanceRetryCounts(0, 1);
                break;
        }

        var policy = input == "policy" ? ConductorAutonomyPolicy.Conservative with { Name = "Renamed policy" } : null;
        AssertFullHold(fixture.Tick(policy));
        Assert.Equal(2, fixture.Advances);
        Assert.Equal(input != "fingerprint", fingerprint == fixture.LastAdvanceFingerprint);
    }

    [Theory]
    [InlineData(ConductorHoldOwner.None)]
    [InlineData(ConductorHoldOwner.WorkerCapacity)]
    [InlineData(ConductorHoldOwner.Environment)]
    [InlineData(ConductorHoldOwner.PullRequestReview)]
    [InlineData(ConductorHoldOwner.Operator)]
    public void OtherHoldOwnersRequireAnotherFullWalk(ConductorHoldOwner owner)
    {
        var fixture = new Fixture(owner);
        AssertFullHold(fixture.Tick());
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);

        AssertFullHold(fixture.Tick());

        Assert.Equal(2, fixture.Advances);
        Assert.Equal(fingerprint, fixture.LastAdvanceFingerprint);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(61)]
    public void ReuseSkipsWritesAndRefreshRunsHoldTracking(int refreshSeconds)
    {
        var fixture = new Fixture();
        var disposition = $"GOAL goal={fixture.Goal.Id.Value[..8]} result=held ";
        var first = fixture.Tick();
        Assert.Contains(first.ProgressLines!, line => line.StartsWith(disposition, StringComparison.Ordinal));
        var decisions = PolicyDecisions(fixture.Goal);
        Assert.True(decisions > 0);
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
        fixture.Kernel.ObserveGoalHold(fixture.Goal.Id, "previous-hold", "Hold tracking should clear this on refresh.",
            fixture.Now, TimeSpan.FromMinutes(10));
        Assert.Equal(fingerprint, GoalProjectionCache.BuildFingerprint(fixture.Goal));

        fixture.Now = fixture.Now.AddSeconds(59);
        var reused = fixture.Tick();
        Assert.Contains(":held-reused", WalkPhase(reused), StringComparison.Ordinal);
        Assert.DoesNotContain(reused.ProgressLines!, line => line.StartsWith(disposition, StringComparison.Ordinal));
        Assert.Equal(decisions, PolicyDecisions(fixture.Goal));
        Assert.NotNull(fixture.Goal.CurrentHold);

        fixture.Now = fixture.Now.AddSeconds(refreshSeconds - 59);
        var refreshed = fixture.Tick();
        AssertFullHold(refreshed);
        Assert.Matches(@"walk-outcome-capacity:\d+:\d+:1(?:,| )", WalkPhase(refreshed));
        Assert.Contains(refreshed.ProgressLines!, line => line.StartsWith(disposition, StringComparison.Ordinal));
        Assert.Equal(decisions + 1, PolicyDecisions(fixture.Goal));
        Assert.Null(fixture.Goal.CurrentHold);
        Assert.Equal(2, fixture.Advances);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void UnavailablePolicyNamePreventsMemoReuse(string? name)
    {
        var fixture = new Fixture();
        var memo = new ConductorHeldVisitMemo(() => fixture.Now);
        var policyName = ConductorAutonomyPolicy.Conservative.Name;
        var held = new ConductorAdvanceOutcome.Held(GoalLifecycleState.WorkspaceReady, "Waiting on the current owner.")
            { Owner = ConductorHoldOwner.BackgroundAttempt };
        memo.Refresh(fixture.Kernel, fixture.Goal.Id, policyName, held);
        Assert.True(memo.TryReuse(fixture.Kernel, fixture.Goal.Id, policyName, false, null, out var recorded));
        Assert.Same(held, recorded);

        Assert.False(memo.TryReuse(fixture.Kernel, fixture.Goal.Id, name, false, null, out recorded));
        Assert.Null(recorded);
        memo.Refresh(fixture.Kernel, fixture.Goal.Id, name, held);
        Assert.False(memo.TryReuse(fixture.Kernel, fixture.Goal.Id, name, false, null, out _));
    }

    [Fact]
    public void ClockMovingBackwardRequiresAnotherFullWalk()
    {
        var fixture = new Fixture();
        AssertFullHold(fixture.Tick());
        fixture.Now = fixture.Now.AddSeconds(-1);

        AssertFullHold(fixture.Tick());

        Assert.Equal(2, fixture.Advances);
    }

    [Fact]
    public void NonHeldVisitInvalidatesRecordedHold()
    {
        var fixture = new Fixture();
        AssertFullHold(fixture.Tick());
        var previouslyHeld = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        fixture.Kernel.RecordGoalPolicyDecision(fixture.Goal.Id, "Trigger another full walk.");
        fixture.Dispatch = DispatchStartOutcome.Started();
        Assert.Equal(1, fixture.Tick().Advanced);
        Assert.Equal(2, fixture.Advances);

        fixture.Kernel.ReplaceGoalWithSnapshot(previouslyHeld);
        fixture.Dispatch = Fixture.BackgroundHold;
        AssertFullHold(fixture.Tick());
        Assert.Equal(3, fixture.Advances);
    }

    [Fact]
    public void ReturningGoalNeedsFullWalkAfterLeavingWorkingSet()
    {
        var fixture = new Fixture();
        AssertFullHold(fixture.Tick());
        var previous = fixture.Kernel.ExportSnapshot();
        fixture.Kernel.ReplaceWithSnapshot(new([], []));

        fixture.Loop.Run(fixture.Kernel, fixture.Driver, ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1);
        Assert.Equal(1, fixture.Advances);

        fixture.Kernel.ReplaceWithSnapshot(previous);
        AssertFullHold(fixture.Tick());
        Assert.Equal(2, fixture.Advances);
    }

    [Fact]
    public void ActionableOperatorIntentRequiresFullWalkEvenBeforeItChangesGoal()
    {
        var root = CreateTempDirectory("mcg-held-reuse-late-intent");
        try
        {
            var store = IntentStore(root);
            Action? enqueue = null;
            var fixture = new Fixture(store: store, beforeWalk: () => enqueue?.Invoke());
            AssertFullHold(fixture.Tick());
            var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
            var intent = PriorityIntent(fixture.Goal.Id, fixture.Now);
            enqueue = () => store.EnqueueAsync(intent).GetAwaiter().GetResult();

            AssertFullHold(fixture.Tick());

            Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
            Assert.NotEqual(fingerprint, fixture.LastAdvanceFingerprint);
            Assert.Equal(2, fixture.Advances);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public void IntentQueuedAfterAnEarlierReuseRequiresFullWalk()
    {
        var root = CreateTempDirectory("mcg-held-reuse-intent-between-visits");
        try
        {
            var store = IntentStore(root);
            var (kernel, first) = SimpleGoal("Reuse this hold before an intent arrives");
            var middle = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Queue the intent during this walk");
            var target = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Walk this goal after its intent arrives");
            kernel.SetGoalPriority(first.Id, GoalPriority.Critical, "test", "Walk this goal first.");
            kernel.SetGoalPriority(middle.Id, GoalPriority.High, "test", "Walk this goal before the intent target.");

            var now = DateTimeOffset.Parse("2026-10-03T12:00:00Z");
            var intent = PriorityIntent(target.Id, now);
            var advances = new List<GoalId>();
            var enqueueDuringWalk = false;
            string? targetAdvanceFingerprint = null;
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: goal =>
                {
                    advances.Add(goal.Id);
                    if (enqueueDuringWalk && goal.Id == middle.Id)
                        store.EnqueueAsync(intent).GetAwaiter().GetResult();
                    if (goal.Id == target.Id)
                        targetAdvanceFingerprint = GoalProjectionCache.BuildFingerprint(goal);
                    return Fixture.BackgroundHold;
                });
            var loop = new ConductorBatchLoop(utcNow: () => now, operatorIntents: new OperatorIntentCoordinator(store));
            Assert.Equal(3, ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver).Held);
            Assert.Equal(new[] { first.Id, middle.Id, target.Id }, advances);
            var targetFingerprint = GoalProjectionCache.BuildFingerprint(target);

            advances.Clear();
            targetAdvanceFingerprint = null;
            middle.RestoreAcceptanceRetryCounts(1, 0);
            enqueueDuringWalk = true;
            var second = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver);

            Assert.Equal(3, second.Held);
            Assert.Matches($@"{first.Id.Value[..8]}:\d+ms:held-reused\b", WalkPhase(second));
            Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
            Assert.Equal(new[] { middle.Id, target.Id }, advances);
            Assert.NotEqual(targetFingerprint, targetAdvanceFingerprint);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public void PreWalkIntentChangeInvalidatesMemoForTheNextWalk()
    {
        var root = CreateTempDirectory("mcg-held-reuse-applied-intent");
        try
        {
            var store = IntentStore(root);
            var fixture = new Fixture(store: store);
            AssertFullHold(fixture.Tick());
            var previous = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
            var intent = store.EnqueueAsync(PriorityIntent(fixture.Goal.Id, fixture.Now)).GetAwaiter().GetResult();

            fixture.Loop.Run(fixture.Kernel, fixture.Driver, ConductorAutonomyPolicy.Conservative, NoStopPath(),
                maxIterations: 1, persistGoalTick: (_, _) => { });
            Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
            Assert.Equal(1, fixture.Advances);

            fixture.Kernel.ReplaceGoalWithSnapshot(previous);
            AssertFullHold(fixture.Tick());
            Assert.Equal(2, fixture.Advances);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public void ParallelLandingResultRequiresFullWalkForUnchangedGoal()
    {
        var root = CreateTempDirectory("mcg-held-reuse-parallel-landing");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Hold on a live acceptance attempt");
            kernel.BeginGoalAcceptanceVerification(goal.Id, "Acceptance attempt started.");
            var now = DateTimeOffset.Parse("2026-10-03T12:00:00Z");
            var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Goal.cs"], "branch", "main");
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                root, TrunkBranchName.Default, utcNow: () => now, isProcessAlive: _ => true,
                launchOwnedProcess: _ => new ConductorParallelAcceptanceOwnedProcessLaunchResult(9401));
            var attempt = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative,
                (_, _, _, _, _) => throw new InvalidOperationException("The fake process must leave acceptance running."));
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, attempt.Kind);
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => throw new InvalidOperationException("The existing attempt owns acceptance."),
                parallelAcceptanceAttemptCoordinator: coordinator, mergeTrainsEnabled: false);
            var loop = new ConductorBatchLoop(utcNow: () => now);

            var running = $"result=running attempt={attempt.Attempt.AttemptId}";
            var first = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver);
            Assert.Contains(first.ProgressLines!, line => line.Contains(running, StringComparison.Ordinal));
            AssertFullHold(first);
            var decisions = PolicyDecisions(goal);
            var second = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver);

            Assert.Contains(second.ProgressLines!, line => line.Contains(running, StringComparison.Ordinal));
            AssertFullHold(second);
            Assert.Equal(decisions + 1, PolicyDecisions(goal));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task PendingLaunchCaptureHoldReusesVisitWithoutCandidateReads()
    {
        using var fixture = new PendingLaunchFixture();
        var first = fixture.Tick();
        AssertFullHold(first);
        Assert.Contains(first.ProgressLines!, line => line.Contains(
            FocusedEvidenceDeadlineCapturePendingException.ReasonCode, StringComparison.Ordinal));
        await TestHangGuard.WaitAsync(fixture.CaptureEntered.Task, "focused evidence capture entered");
        var firstReads = fixture.CandidateContextReads;
        Assert.True(firstReads > 0);

        fixture.Now += FocusedEvidenceDeadlineCaptureStep.PendingBound - TimeSpan.FromSeconds(1);
        AssertReusedWithoutCandidateReads(fixture.Tick(), fixture.Steps);
        Assert.Equal(firstReads, fixture.CandidateContextReads);
        Assert.Empty(fixture.Launches);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task CompletedLaunchCaptureRequiresAnotherFullWalk()
    {
        using var fixture = new PendingLaunchFixture();
        AssertFullHold(fixture.Tick());
        await TestHangGuard.WaitAsync(fixture.CaptureEntered.Task, "focused evidence capture entered");
        fixture.Now += TimeSpan.FromSeconds(1);
        AssertReusedWithoutCandidateReads(fixture.Tick(), fixture.Steps);
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
        var reads = fixture.CandidateContextReads;

        await fixture.CompleteCapture();
        Assert.Equal(fingerprint, GoalProjectionCache.BuildFingerprint(fixture.Goal));
        AssertFullHold(fixture.Tick());
        Assert.True(fixture.CandidateContextReads > reads);
        Assert.Single(fixture.Launches);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task PendingLaunchCaptureAtBoundLaunchesWithDeclaredMaximum()
    {
        using var fixture = new PendingLaunchFixture();
        var first = fixture.Tick();
        AssertFullHold(first);
        Assert.Contains(first.ProgressLines!, line => line.Contains(
            FocusedEvidenceDeadlineCapturePendingException.ReasonCode, StringComparison.Ordinal));
        await TestHangGuard.WaitAsync(fixture.CaptureEntered.Task, "focused evidence capture entered");
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);

        fixture.Now += FocusedEvidenceDeadlineCaptureStep.PendingBound;
        Assert.Equal(fingerprint, GoalProjectionCache.BuildFingerprint(fixture.Goal));
        AssertFullHold(fixture.Tick());
        Assert.Contains("walk-candidate-context", fixture.Steps);
        var launch = Assert.Single(fixture.Launches);
        Assert.Equal(TimeSpan.FromMinutes(PendingLaunchFixture.DeclaredMaximumMinutes).TotalSeconds,
            launch.FocusedEvidenceDeadlineCheckTimeoutSeconds);
        Assert.Equal((double)FocusedEvidenceAttemptDeadline.DefaultGraceSeconds, launch.FocusedEvidenceDeadlineGraceSeconds);
        Assert.Equal(RemoteFirstFocusedEvidence.PhaseCleanupMargin.TotalSeconds, launch.FocusedEvidenceDeadlineCleanupMarginSeconds);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CrossTick")]
    public void RunningWorkerHoldReusesVisitWithoutCandidateReads(bool watch)
    {
        var fixture = new RunningWorkerFixture(watch);
        using var reader = fixture.UseProcessIdentityReader();
        AssertFullHold(fixture.Tick());
        var factsReads = fixture.FactsReads;
        Assert.True(factsReads > 0);
        var refreshes = fixture.Refreshes;

        fixture.Now += TimeSpan.FromSeconds(61);
        AssertReusedWithoutCandidateReads(fixture.Tick(), fixture.Steps);
        Assert.Equal(factsReads, fixture.FactsReads);
        Assert.Equal(refreshes + 1, fixture.Refreshes);
        Assert.Equal(watch ? 1 : 0, fixture.Steps.Count(step => step == "walk-running-glance"));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CrossTick")]
    public void ExitedWorkerRequiresFullWalkWithUnchangedFingerprint(bool recycledPid)
    {
        var fixture = new RunningWorkerFixture();
        using var reader = fixture.UseProcessIdentityReader();
        AssertFullHold(fixture.Tick());
        AssertReusedWithoutCandidateReads(fixture.Tick(), fixture.Steps);
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
        var factsReads = fixture.FactsReads;
        var refreshes = fixture.Refreshes;

        fixture.LiveIdentity = recycledPid
            ? fixture.LiveIdentity! with { StartedAt = fixture.LiveIdentity!.StartedAt.AddSeconds(1) }
            : null;
        Assert.Equal(fingerprint, GoalProjectionCache.BuildFingerprint(fixture.Goal));
        AssertFullHold(fixture.Tick());
        Assert.True(fixture.FactsReads > factsReads);
        Assert.Equal(refreshes + 1, fixture.Refreshes);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData("fingerprint")]
    [InlineData("policy")]
    [InlineData("retry")]
    [InlineData("regate")]
    [Trait("Category", "CrossTick")]
    public void ChangedInputsRequireFullWalkWhileWakeConditionUnmet(string input)
    {
        var fixture = new RunningWorkerFixture();
        using var reader = fixture.UseProcessIdentityReader();
        AssertFullHold(fixture.Tick());
        AssertReusedWithoutCandidateReads(fixture.Tick(), fixture.Steps);
        var factsReads = fixture.FactsReads;
        var fingerprint = GoalProjectionCache.BuildFingerprint(fixture.Goal);
        var policy = ConductorAutonomyPolicy.Conservative;
        switch (input)
        {
            case "fingerprint":
                fixture.Kernel.RecordGoalPolicyDecision(fixture.Goal.Id, "Change the walk inputs.");
                break;
            case "policy":
                policy = policy with { Name = "Renamed policy" };
                break;
            case "retry":
                fixture.Goal.RestoreAcceptanceRetryCounts(1, 0);
                break;
            case "regate":
                fixture.Goal.RestoreAcceptanceRetryCounts(0, 1);
                break;
        }

        Assert.Equal(input != "fingerprint", fingerprint == GoalProjectionCache.BuildFingerprint(fixture.Goal));
        AssertFullHold(fixture.Tick(policy));
        Assert.True(fixture.FactsReads > factsReads);
    }

    private static void AssertReusedWithoutCandidateReads(BatchTickSummary tick, IReadOnlyList<string> steps)
    {
        Assert.Equal(1, tick.Held);
        var phase = WalkPhase(tick);
        Assert.Contains(":held-reused", phase, StringComparison.Ordinal);
        Assert.DoesNotContain("walk-advance", steps);
        Assert.DoesNotContain("walk-candidate-context", steps);
        Assert.DoesNotContain("walk-recovery-observe-finding", steps);
        Assert.DoesNotContain("candidate-identity:", phase, StringComparison.Ordinal);
        Assert.DoesNotContain("candidate-finding-continuation:", phase, StringComparison.Ordinal);
    }

    private sealed class PendingLaunchFixture : IDisposable
    {
        internal const int DeclaredMaximumMinutes = 90;
        private static readonly DateTimeOffset StartedAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        private static readonly SpawnProcessIdentity Holder = new(7103, StartedAt, @"C:\fixture\dotnet.exe");
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly AgentOrchestratorKernel _kernel;
        private readonly ConductorDriver _driver;
        private readonly ConductorBatchLoop _loop;
        private readonly FocusedEvidenceDeadlineCaptureStep _capture;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal DateTimeOffset Now { get; set; } = StartedAt;
        internal Goal Goal { get; }
        internal TaskCompletionSource CaptureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<ConductorParallelAcceptanceAttempt> Launches { get; } = [];
        internal int CandidateContextReads { get; private set; }
        internal List<string> Steps { get; } = [];

        internal PendingLaunchFixture()
        {
            (_kernel, Goal) = ConductorDriverTests.SoftwareGoal("Hold on a pending launch deadline capture");
            foreach (var task in Goal.Tasks.TakeWhile(task => task.RequiredRole != AgentRole.Reviewer))
                ConductorDriverTests.PassVerification(_kernel, Goal, task);
            _capture = new((_, token) =>
            {
                CaptureEntered.TrySetResult();
                _release.Task.WaitAsync(token).GetAwaiter().GetResult();
                return new(4321, 77, 19);
            }, utcNow: () => Now);
            var lease = new AcceptanceHolderLease(
                utcNow: () => StartedAt, classify: _ => SpawnTrackedProcessStatus.LiveMatch,
                job: (_, _, _, _) => new(true, false, "fixture-job"), attach: _ => new WriterLease());
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_root, "attempts"), TrunkBranchName.Default, utcNow: () => StartedAt,
                holderLease: lease, isProcessAlive: pid => pid == Holder.ProcessId,
                launchOwnedProcess: launch =>
                {
                    Launches.Add(launch.Attempt);
                    return new(Holder.ProcessId, Holder.StartedAt, Holder.ImagePath);
                },
                readPreReviewEvidenceCapacity: _ => new(1, 1, 0, true))
            {
                DeadlineCapture = _capture
            };
            var settings = AcceptanceGateEngineSettings.Parse($$"""
                {
                  "checks": [
                    {
                      "type": "dotnet-test",
                      "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                      "timeoutMinutes": 20
                    },
                    {
                      "type": "dotnet-test",
                      "project": "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj",
                      "timeoutMinutes": {{DeclaredMaximumMinutes}}
                    }
                  ]
                }
                """);
            _driver = ConductorDriverTests.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-context", () =>
                {
                    CandidateContextReads++;
                    return ConductorDriverTests.FocusedPreReviewContext(new string('b', 40));
                }),
                getFindingEvidenceEngineSettings: _ => settings,
                focusedEvidenceAttemptCoordinator: coordinator,
                runFocusedEvidence: (_, _) => throw new InvalidOperationException("The fake holder owns execution."),
                dispatchAndStart: _ => throw new InvalidOperationException("Evidence must hold task dispatch."));
            _loop = new ConductorBatchLoop(utcNow: () => Now).WithStepProbe(Steps.Add);
        }

        internal BatchTickSummary Tick()
        {
            Steps.Clear();
            return ConductorBatchLoopTestsStepLedger.OneTick(_loop, _kernel, _driver);
        }

        internal async Task CompleteCapture()
        {
            var capture = _capture.CaptureForTests(Goal.Id);
            _release.TrySetResult();
            await TestHangGuard.WaitAsync(capture, "focused evidence capture completed");
        }

        public void Dispose()
        {
            _release.TrySetResult();
            TryDeleteDirectory(_root);
        }

        private sealed class WriterLease : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class RunningWorkerFixture
    {
        private static readonly DateTimeOffset StartedAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        private static readonly SpawnProcessIdentity Worker = new(424242, StartedAt, @"C:\fixture\worker.exe");
        private readonly ConductorBatchLoop _loop;
        private readonly ConductorDriver _driver;

        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal DateTimeOffset Now { get; set; } = StartedAt;
        internal SpawnProcessIdentity? LiveIdentity { get; set; } = Worker;
        internal int FactsReads { get; private set; }
        internal int Refreshes { get; private set; }
        internal List<string> Steps { get; } = [];
        private readonly TimeSpan? _watchInterval;

        internal RunningWorkerFixture(bool watch = false)
        {
            _watchInterval = watch ? TimeSpan.FromSeconds(1) : null;
            (Kernel, Goal) = SimpleGoal("Hold on a running worker");
            var task = Goal.Tasks[0];
            ConductorDriverTests.DispatchTask(Kernel, Goal, task);
            var dispatch = task.LastDispatch!;
            Kernel.RecordTaskProcessStarted(Goal.Id, task.Id, new(
                Worker.ProcessId, dispatch.Command, dispatch.WorkingDirectory, "worker.stdout", "worker.stderr",
                "worker.exit", StartedAt, null, null, ProcessIdentityStartedAt: StartedAt, ProcessIdentityImagePath: Worker.ImagePath));
            _driver = MakeDriver(getFacts: _ =>
            {
                FactsReads++;
                return new GoalLifecycleFacts(WorkspaceExists: true);
            });
            var glances = watch
                ? ProgressiveReviewGlanceTests.NewCoordinator(new(), new(), utcNow: () => Now)
                : null;
            _loop = new ConductorBatchLoop(utcNow: () => Now, refreshGoalDispatchesBeforeAdvance: (_, _) =>
            {
                Refreshes++;
                return null;
            }, progressiveReviewGlances: glances).WithStepProbe(Steps.Add);
        }

        internal IDisposable UseProcessIdentityReader() =>
            ConductorHeldVisitMemo.UseProcessIdentityReader(pid => pid == Worker.ProcessId ? LiveIdentity : null);

        internal BatchTickSummary Tick(ConductorAutonomyPolicy? policy = null)
        {
            Steps.Clear();
            BatchTickSummary? captured = null;
            _loop.Run(Kernel, _driver, policy ?? ConductorAutonomyPolicy.Conservative, NoStopPath(),
                watchInterval: _watchInterval, maxIterations: 1, sleepFunc: _ => false, onTick: tick => captured = tick);
            return Assert.IsType<BatchTickSummary>(captured);
        }
    }

    private static void AssertFullHold(BatchTickSummary tick)
    {
        Assert.Equal(1, tick.Held);
        Assert.Contains(":Held ", WalkPhase(tick), StringComparison.Ordinal);
    }

    private static string WalkPhase(BatchTickSummary tick) => ConductorBatchLoopTestsStepLedger.Phase(tick, "per-goal-walk");

    private static int PolicyDecisions(Goal goal) => goal.Timeline.Count(item => item.Kind == ProgressKind.GoalPolicyDecision);

    private static SqliteOperatorIntentStore IntentStore(string root) =>
        new(Path.Combine(root, "operator-intents.db"), Path.Combine(root, "logs"));

    private static OperatorIntentRecord PriorityIntent(GoalId goalId, DateTimeOffset now) => new(
        "prioritize-held-goal", "prioritize-held-goal-key", OperatorIntentVerbs.GoalPriority, goalId.Value, null,
        JsonSerializer.Serialize(new GoalPriorityOperatorIntentPayload("high", "Move this goal up.")),
        [], "operator", "cli", "local-process", now);

    private sealed class Fixture
    {
        internal static DispatchStartOutcome BackgroundHold => HeldBy(ConductorHoldOwner.BackgroundAttempt);

        internal Fixture(ConductorHoldOwner owner = ConductorHoldOwner.BackgroundAttempt,
            SqliteOperatorIntentStore? store = null, Action? beforeWalk = null)
        {
            (Kernel, Goal) = SimpleGoal("Hold while another owner advances this goal");
            Dispatch = HeldBy(owner);
            Driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: goal =>
                {
                    Advances++;
                    LastAdvanceFingerprint = GoalProjectionCache.BuildFingerprint(goal);
                    return Dispatch;
                });
            Loop = new ConductorBatchLoop(utcNow: () => Now,
                operatorIntents: store is null ? null : new OperatorIntentCoordinator(store),
                sweep: beforeWalk is null ? null : _ => beforeWalk());
        }

        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal ConductorDriver Driver { get; }
        internal ConductorBatchLoop Loop { get; }
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-10-03T12:00:00Z");
        internal DispatchStartOutcome Dispatch { get; set; }
        internal int Advances { get; private set; }
        internal string? LastAdvanceFingerprint { get; private set; }

        internal BatchTickSummary Tick(ConductorAutonomyPolicy? policy = null)
        {
            if (policy is null) return ConductorBatchLoopTestsStepLedger.OneTick(Loop, Kernel, Driver);

            BatchTickSummary? captured = null;
            Loop.Run(Kernel, Driver, policy, NoStopPath(), maxIterations: 1, onTick: tick => captured = tick);
            return Assert.IsType<BatchTickSummary>(captured);
        }

        private static DispatchStartOutcome HeldBy(ConductorHoldOwner owner) =>
            DispatchStartOutcome.Deferred("Waiting on the current owner.") with { HoldOwner = owner };
    }
}
