using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopTestsHeldDecisionJournal(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void InFlightCohort_RefreshesProgressWithoutRewritingDecision() => RunCohort(false);

    [Fact]
    public void ReplacementFingerprint_WritesOneMoreDecisionAndVersion() => RunCohort(true);

    private static void RunCohort(bool replace)
    {
        using var store = new Checkpoints();
        var kernel = store.Kernel;
        var first = CreateVerifiedSimpleGoal(kernel, "First cohort member");
        var second = CreateVerifiedSimpleGoal(kernel, "Second cohort member");
        store.Seed();
        var now = DateTimeOffset.UnixEpoch;
        var runStartedAt = now;
        DateTimeOffset? firstObservedAt = null;
        var branch = new string('b', 40);
        var main = new string('a', 40);
        var driver = MakeDriver(utcNow: () => now, getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            classifyRisk: _ => ChangeRiskTier.DocsOnly, isVerificationGateSatisfied: _ => true,
            getLandingFileScopes: goal => [$"src/{goal.Id.Value}.cs"],
            gateReadyCandidateProjector: new GateReadyCandidateProjector(
                _ => new(branch, main), id => new(true, [$"src/{id.Value}.cs"]), (_, _, _) => new(true, [])));

        GateReadyCandidateProjection Project(Goal goal) => new(goal.Id, GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.DocsOnly, ConductorTransitionDecision.Auto,
            [$"src/{goal.Id.Value}.cs"], [], new GateReadyMergeEvidence(branch, main,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));

        TaskCompletionSource Register()
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(driver.TryRegisterCohortGateRunForTests(
                new ConductorAcceptanceCohortSelection([Project(first), Project(second)]), completion));
            return completion;
        }

        var active = Register();
        var versions = new List<long>();
        var lines = new List<string>();
        try
        {
            new ConductorBatchLoop(utcNow: () => now).Run(kernel, driver,
                ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 1 }, NoStopPath(),
                maxIterations: replace ? 7 : 5, watchInterval: TimeSpan.FromSeconds(30),
                sleepFunc: _ => false, keepAliveWhenIdle: true, checkpointGoalTick: store.Save,
                onTick: tick =>
                {
                    var line = Assert.Single(tick.ProgressLines, line => line.StartsWith(
                        $"GOAL goal={first.Id.Value[..8]} result=held ", StringComparison.Ordinal));
                    Assert.Contains($"elapsed_ms={(long)(now - runStartedAt).TotalMilliseconds}", line);
                    lines.Add(line);
                    versions.Add(store.Version(first.Id));
                    var blocker = store.StoredBlocker(first.Id);
                    firstObservedAt ??= now;
                    Assert.Equal(firstObservedAt.Value, blocker.Since);
                    Assert.EndsWith(driver.GetCohortGateHoldIdentity(first.Id)!, blocker.Identity);
                    Assert.Equal(tick.Tick <= 5 ? 1 : 2, store.HeldCount(first.Id));
                    if (replace && tick.Tick == 5)
                    {
                        active.SetResult();
                        driver.SweepCompletedCohortGateRuns();
                        branch = new string('c', 40);
                        runStartedAt = now;
                        firstObservedAt = null;
                        active = Register();
                    }
                    now += TimeSpan.FromSeconds(30);
                });
        }
        finally
        {
            active.TrySetResult();
        }

        Assert.Equal(replace ? 7 : 5, versions.Count);
        Assert.Equal(5, lines.Take(5).Distinct().Count());
        Assert.All(versions.Take(5), version => Assert.Equal(versions[0], version));
        Assert.All(versions.Skip(5), version => Assert.Equal(versions[0] + 1, version));
    }

    [Fact]
    public void TypedTransitions_JournalEvenWithIdenticalDisplay()
    {
        var first = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "waiting", "stable")
            { Owner = ConductorHoldOwner.BackgroundAttempt };
        Pair(first, first with { Owner = ConductorHoldOwner.AcceptanceQueue });
        var decision = new PolicyDecisionRecord("landing", "hold", 1, "one", "waiting", []);
        Pair(first with { Decision = decision }, first with { Decision = decision with { DiscriminatingEvidence = "two" } });
        var wake = new ConductorHoldWakeCondition.WorkerProcessExited(new GoalId("goal"), new TaskId("task"),
            100, DateTimeOffset.UnixEpoch, WorkTaskStatus.Running, null);
        Pair(first with { WakeCondition = wake }, first with { WakeCondition = wake with { ProcessId = 200 } });

        static void Pair(ConductorAdvanceOutcome.Held before, ConductorAdvanceOutcome.Held after)
        {
            var journal = new HeldDecisionJournal();
            var last = new Dictionary<string, string>();
            Assert.True(journal.Record("g", before, "same", last, []).Journal);
            Assert.False(journal.Record("g", before, "same", last, []).Journal);
            Assert.True(journal.Record("g", after, "same", last, []).Journal);
            Assert.False(journal.Record("g", after, "same", last, []).Journal);
        }
    }

    [Fact]
    public void InterveningOutcomeAndExternalDisplay_RepeatHold()
    {
        var journal = new HeldDecisionJournal();
        var last = new Dictionary<string, string>();
        var held = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "waiting", "stable");
        Assert.True(journal.Record("g", held, "first", last, []).Journal);
        Assert.Equal((true, false), journal.Record("g", held, "second", last, []));
        Assert.True(journal.Record("g", new ConductorAdvanceOutcome.Executed(held.State, "advance"), "done", last, []).Journal);
        Assert.True(journal.Record("g", held, "first", last, []).Journal);
        last["g"] = "retry";
        Assert.True(journal.Record("g", held, "first", last, []).Journal);
        Assert.True(journal.Record("g", held, "first", last, [], true).Journal);
    }

    [Fact]
    public void WithoutStableIdentity_EachReasonChangeJournals()
    {
        var journal = new HeldDecisionJournal();
        var last = new Dictionary<string, string>();
        foreach (var reason in new[] { "one", "two", "three" })
            Assert.True(journal.Record("g", new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason),
                reason, last, []).Journal);
    }

    [Theory]
    [InlineData("s-1")]
    [InlineData(null)]
    public void Blocker_RefreshesDetailAndTracksIdentity(string? identity)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Landing blocker continuity");
        var start = DateTimeOffset.UnixEpoch;
        var changed = new HashSet<GoalId>();
        for (var i = 0; i < 3; i++)
        {
            changed.Clear();
            var held = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, $"elapsed_ms={i}", identity);
            ConductorLandingBlockerRecorder.Observe(kernel, goal, held, start.AddSeconds(i), changed);
            Assert.Equal(i == 0 || identity is null, changed.Contains(goal.Id));
            Assert.Equal(start, goal.LandingBlocker!.Since);
            Assert.Equal(held.Reason, goal.LandingBlocker.Detail);
        }

        changed.Clear();
        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "elapsed_ms=2", "s-2"), start.AddSeconds(3), changed);
        Assert.Contains(goal.Id, changed);
        Assert.Equal(start.AddSeconds(3), goal.LandingBlocker!.Since);
    }

    [Fact]
    public void OwnerlessAge_OnlyStartAndStallRequireCheckpoints()
    {
        using var store = new Checkpoints();
        var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(store.Kernel, DefaultAgents(), "Measure age");
        store.Seed();
        var driver = MakeDriver();
        var start = DateTimeOffset.UnixEpoch;
        var versions = new List<long>();
        for (var minute = 0; minute < 6; minute++)
        {
            var changed = new HashSet<GoalId>();
            var held = new ConductorAdvanceOutcome.Held(GoalLifecycleState.WorkspaceReady, $"age={minute}", "hold-1")
                { Owner = ConductorHoldOwner.None };
            ConductorBatchLoop.TrackGoalOutcome(store.Kernel, driver, goal, held, start.AddMinutes(minute),
                TimeSpan.FromMinutes(4), changed, []);
            if (minute is 0 or 4) Assert.Equal(goal.Id, Assert.Single(changed));
            else Assert.Empty(changed);
            store.Save(store.Kernel, changed);
            versions.Add(store.Version(goal.Id));
            Assert.Equal(start, goal.CurrentHold!.StartedAt);
            Assert.Equal(minute < 4 ? (DateTimeOffset?)null : start.AddMinutes(4), goal.CurrentHold.StalledAt);
        }
        Assert.All(versions.Take(4), version => Assert.Equal(versions[0], version));
        Assert.Equal(versions[4], versions[5]);
    }

    private sealed class Checkpoints : IDisposable
    {
        private readonly string _root = CreateTempDirectory("mcg-held-journal");
        private readonly SqliteOrchestratorStateRepository _repository;
        private readonly GoalLifecycleEventWriter _writer;
        private readonly Dictionary<string, GoalSnapshot> _baselines = new(StringComparer.Ordinal);
        private readonly string _path;
        internal AgentOrchestratorKernel Kernel { get; } = new();

        internal Checkpoints()
        {
            var workspace = OrchestratorWorkspace.ForDirectory(_root);
            _path = workspace.SqliteStatePath;
            _repository = OpenStateRepository(_path);
            _writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
        }

        internal void Seed()
        {
            Kernel.SetEventWriter(_writer);
            _repository.SaveAsync(Kernel).GetAwaiter().GetResult();
            foreach (var snapshot in Kernel.ExportSnapshot().Goals) _baselines[snapshot.Id] = snapshot;
        }

        internal IReadOnlyList<GoalSnapshotCheckpointResult> Save(AgentOrchestratorKernel kernel, IReadOnlyCollection<GoalId> ids)
        {
            var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(
                kernel, ids, _baselines, _repository, _path, true, out var holds);
            var results = _repository.CheckpointGoalSnapshotsAsync(requests).GetAwaiter().GetResult();
            foreach (var result in results)
            {
                Assert.True(result.IsDurable);
                if (result.SaveResult is not { } save) continue;
                CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(kernel, save);
                if (save.PersistedSnapshot is { } snapshot) _baselines[snapshot.Id] = snapshot;
            }
            return holds.Concat(results).ToArray();
        }

        internal long Version(GoalId goalId) =>
            SqliteOrchestratorStateRepository.TryLoadGoalStateVersionAsync(_path, goalId.Value).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("Missing stored version");

        internal GoalLandingBlocker StoredBlocker(GoalId goalId) =>
            _repository.LoadAsync().GetAwaiter().GetResult().GetGoal(goalId).LandingBlocker
                ?? throw new InvalidOperationException("Missing stored blocker");

        internal int HeldCount(GoalId goalId) => File.ReadLines(_writer.EventFilePath(goalId))
            .Select(StateLogDivergenceComparer.ParseLine).OfType<StateLogLine>()
            .Count(line => line.Entry.Kind == nameof(ProgressKind.GoalPolicyDecision)
                && line.Entry.Message.StartsWith("Batch loop tick ", StringComparison.Ordinal)
                && line.Entry.Message.Contains("held at Verified", StringComparison.Ordinal));

        public void Dispose() => TryDeleteDirectory(_root);
    }
}
