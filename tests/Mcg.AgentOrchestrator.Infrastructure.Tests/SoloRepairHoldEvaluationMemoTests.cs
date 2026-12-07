using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

// Parallel-safe. Each test owns its database and evidence files.
public sealed class SoloRepairHoldEvaluationMemoTests
{
    [Fact]
    public void UnchangedPairAndFindingSetComputeOnce()
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New();
        var finding = fixture.RetainFocused(goal);
        var memo = SoloRepairHoldEvaluationMemo.For(fixture.Store);
        var computations = 0;
        using var observation = SoloRepairHoldEvaluationMemo.ObserveComputations(_ => computations++);

        var first = memo.Read(goal, finding.Candidate, finding.Main,
            entry => entry.AffectedRetirements(SoloRepairRecheckScope.Unknown));
        var second = memo.Read(goal, finding.Candidate, finding.Main,
            entry => entry.AffectedRetirements(SoloRepairRecheckScope.Unknown));

        Assert.Equal(finding.Key, Assert.Single(first).Finding.Key);
        Assert.Same(first, second);
        Assert.Equal(1, computations);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("main")]
    [InlineData("findings")]
    public void ChangedCandidateMainOrFindingSetRecomputes(string changed)
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New();
        var finding = fixture.RetainFocused(goal);
        var memo = SoloRepairHoldEvaluationMemo.For(fixture.Store);
        var computations = 0;
        using var observation = SoloRepairHoldEvaluationMemo.ObserveComputations(_ => computations++);

        var candidate = finding.Candidate;
        var main = finding.Main;
        IReadOnlyList<SoloRepairFindingRetirement> Read() => memo.Read(goal, candidate, main,
            entry => entry.AffectedRetirements(SoloRepairRecheckScope.Unknown));
        var first = Read();
        Assert.Single(first);

        switch (changed)
        {
            case "candidate": candidate = new string('c', 40); break;
            case "main": main = new string('d', 40); break;
            case "findings": fixture.RetainFocused(goal, finding.Identity + ".Other"); break;
        }

        var replaced = Read();
        Assert.Equal(changed == "findings" ? 2 : 1, replaced.Count);
        Assert.NotSame(first, replaced);
        Assert.Same(replaced, Read());
        Assert.Equal(2, computations);
    }

    [Fact]
    public void DistinctGoalsAndFailedComputeAreIsolated()
    {
        using var fixture = new MemoFixture();
        using var otherStore = new MemoFixture();
        var firstGoal = GoalId.New();
        var secondGoal = GoalId.New();
        var firstFinding = fixture.RetainFocused(firstGoal);
        var secondFinding = fixture.RetainFocused(secondGoal, firstFinding.Identity + ".Second");
        var otherFinding = otherStore.RetainFocused(firstGoal, firstFinding.Identity + ".Other");
        var memo = SoloRepairHoldEvaluationMemo.For(fixture.Store);
        var computations = new List<GoalId>();
        using var observation = SoloRepairHoldEvaluationMemo.ObserveComputations(computations.Add);

        IReadOnlyList<SoloRepairFindingRetirement> Read(SoloRepairHoldEvaluationMemo owner, GoalId goal) =>
            owner.Read(goal, firstFinding.Candidate, firstFinding.Main,
                entry => entry.AffectedRetirements(SoloRepairRecheckScope.Unknown));

        var first = Read(memo, firstGoal);
        Assert.Throws<InvalidOperationException>(() => memo.Read<bool>(secondGoal, firstFinding.Candidate, firstFinding.Main,
            entry =>
            {
                entry.AffectedRetirements(SoloRepairRecheckScope.Unknown);
                throw new InvalidOperationException("Evaluation failed.");
            }));

        Assert.Equal(secondFinding.Key, Assert.Single(Read(memo, secondGoal)).Finding.Key);
        Assert.Same(first, Read(memo, firstGoal));
        Assert.Equal(otherFinding.Key, Assert.Single(Read(SoloRepairHoldEvaluationMemo.For(otherStore.Store), firstGoal)).Finding.Key);
        Assert.Equal(new[] { firstGoal, secondGoal, secondGoal, firstGoal }, computations);
    }

    [Fact]
    public void HoldIfUnpreparedTwiceOnUnchangedInputsReadsScopeAndComputesEligibilityOnce()
    {
        using var scenario = new Scenario
        {
            Scope = new(true, ["src/Changed.cs"], ReverseDependencyTestSelection.Resolved([]),
                new Dictionary<string, IReadOnlyList<string>>
                {
                    ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
                }) { Reason = "resolved" }
        };
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();
        var (active, retired) = scenario.Store.ReadRepairCandidates(scenario.Goal.Id.Value);
        Assert.Empty(active);
        Assert.Equal(finding.Key, Assert.Single(retired).Finding.Key);
        scenario.MoveMain();
        scenario.Scope = SoloRepairRecheckScope.Unknown;

        var workspace = OrchestratorWorkspace.ForProject("solo-repair-test", Path.Combine(scenario.Root, "repo"),
            integrationBranch: "main", dataRootDirectory: Path.Combine(scenario.Root, "data"));
        Assert.Equal(scenario.StorePath, Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var scopeReads = 0;
        var coordinator = new SoloBaselineRepairCoordinator(workspace, new AgentOrchestratorKernel(),
            new SoloRepairWorkflowTests.ControlledVerifier(scenario.Root), _ => scenario.Pair,
            _ => null, () => throw new InvalidOperationException("Unexpected routing."),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline execution."),
            readRecheckScope: (_, _, _) =>
            {
                scopeReads++;
                return scenario.Scope;
            });
        var computations = new List<GoalId>();
        using var observation = SoloRepairHoldEvaluationMemo.ObserveComputations(computations.Add);

        ConductorAdvanceOutcome.Held ReadHold()
        {
            var result = coordinator.HoldIfUnprepared(scenario.Goal, scenario.Goal.Id.Value[..8],
                ConductorAutonomyPolicy.Permissive);
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
            Assert.Equal(SoloHoldReasons.RepairPending, hold.Decision?.DiscriminatingEvidence);
            Assert.Contains(hold.Decision!.Facts, fact => fact.Name == "recheckScope" && fact.Value == scenario.Scope.Reason);
            return hold;
        }

        Assert.Equal(ReadHold().Reason, ReadHold().Reason);
        Assert.Equal(1, scopeReads);
        Assert.Equal(scenario.Goal.Id, Assert.Single(computations));
    }

    [Fact]
    public void EvidenceCurrencyRecomputesAfterNewValidationIsRecorded()
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New().Value;
        var finding = SoloRepairReplayTests.Finding();
        fixture.Store.Retain(goal, [finding]);
        bool Current() => fixture.Store.IsEvidenceCurrent(goal, [finding], finding.Candidate, finding.Main);

        Assert.False(Current());
        var reads = fixture.Clock.Reads;
        Assert.False(Current());
        Assert.Equal(reads + 1, fixture.Clock.Reads);

        var writer = new SoloBaselineRepairStore(fixture.Path);
        SoloRepairWorkflowTests.RecordPassedValidation(writer, finding, finding.Main);

        Assert.True(Current());
        Assert.True(Current());
    }

    [Fact]
    public void EvidenceCurrencyRecomputesWhenClockCrossesStoredValidationDeadline()
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New().Value;
        var finding = SoloRepairReplayTests.Finding();
        var store = fixture.Store;
        store.Retain(goal, [finding]);
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.Reserve(finding.GroupKey, "{}", null), fixture.Clock);
        SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairBindingEvent.Acknowledge(finding.GroupKey, GoalId.New().Value, null), fixture.Clock);
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(finding.GroupKey));
        Assert.Equal(SoloRepairGroupState.Bound, group.State);
        Assert.Equal(fixture.Clock.Now.UtcTicks, group.BoundAt);
        Assert.Null(group.ValidatedAt);
        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, finding.Main);
        var version = store.ReadChangeVersion();
        bool Current() => store.IsEvidenceCurrent(goal, [finding], finding.Candidate, finding.Main);

        fixture.Clock.Now = fixture.Clock.Now.AddDays(7).AddTicks(-1);
        Assert.True(Current());
        var reads = fixture.Clock.Reads;
        Assert.True(Current());
        Assert.Equal(reads + 1, fixture.Clock.Reads);

        fixture.Clock.Now = fixture.Clock.Now.AddTicks(1);
        Assert.False(Current());
        fixture.Clock.Now = fixture.Clock.Now.AddTicks(-1);
        Assert.True(Current());
        Assert.Equal(version, store.ReadChangeVersion());
    }

    [Fact]
    public void EvidenceCurrencyRecomputesAfterValidationArtifactChangesWithSameLengthAndMtime()
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New().Value;
        var finding = SoloRepairReplayTests.Finding();
        var store = fixture.Store;
        store.Retain(goal, [finding]);
        var receipt = SoloRepairWorkflowTests.RecordPassedValidation(store, finding, finding.Main);
        var artifact = Assert.Single(receipt.Artifacts);
        var modified = File.GetLastWriteTimeUtc(artifact.Path);
        var bytes = File.ReadAllBytes(artifact.Path);
        var first = bytes[0];
        var version = store.ReadChangeVersion();
        bool Current() => store.IsEvidenceCurrent(goal, [finding], finding.Candidate, finding.Main);

        Assert.True(Current());
        var reads = fixture.Clock.Reads;
        Assert.True(Current());
        Assert.Equal(reads + 1, fixture.Clock.Reads);
        bytes[0] ^= 1;
        File.WriteAllBytes(artifact.Path, bytes);
        File.SetLastWriteTimeUtc(artifact.Path, modified);

        Assert.False(Current());
        bytes[0] = first;
        File.WriteAllBytes(artifact.Path, bytes);
        File.SetLastWriteTimeUtc(artifact.Path, modified);
        Assert.True(Current());
        Assert.Equal(version, store.ReadChangeVersion());
    }

    private sealed class MemoFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("solo-hold-memo-");
        internal ManualClock Clock { get; } = new();
        internal string Path => System.IO.Path.Combine(_directory.FullName, SoloBaselineRepairStore.FileName);
        internal SoloBaselineRepairStore Store { get; }

        internal MemoFixture() => Store = new(Path, Clock);

        internal SoloRepairFinding RetainFocused(GoalId goal, string? identity = null)
        {
            var finding = SoloRepairReplayTests.Finding() with { Inherited = false, Reason = "capture unavailable" };
            if (identity is not null) finding = finding with { Identity = identity };
            Store.Retain(goal.Value, [finding]);
            Assert.True(Store.Retire(goal.Value, finding, "focused-pass", focusedCheck: true));
            return finding;
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal int Reads { get; private set; }
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }
}
