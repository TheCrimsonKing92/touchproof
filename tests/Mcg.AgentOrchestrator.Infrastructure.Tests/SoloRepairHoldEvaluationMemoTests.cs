using System.Text.Json;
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
        var finding = SoloRepairReplaySupport.Finding();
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
        var finding = SoloRepairReplaySupport.Finding();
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
        var finding = SoloRepairReplaySupport.Finding();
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

    [Fact]
    public void EscalatedAttributionListsBothFindingsInOneGoalEscalation()
    {
        using var fixture = new AttributionFixture();
        var hold = fixture.ReadHold(owningTick: true);
        var repeated = fixture.ReadHold();

        var goal = fixture.Scenario.Goal.Id.Value;
        var identity = SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, "attribution", goal);
        Assert.Equal(identity, hold.StableIdentity);
        Assert.Equal(identity, repeated.StableIdentity);
        Assert.Equal(SoloBaselineRepairStore.Key("escalation", goal, identity), Assert.Single(fixture.Deliveries));
        Assert.Equal(hold.Reason, fixture.InboxReason());
        foreach (var pair in fixture.Pairs)
            Assert.Contains($"[{pair.FindingKey}]", hold.Reason);
        Assert.Contains("Each listed finding needs its own resolution.", hold.Reason);
        Assert.Contains("all in one sitting.", hold.Reason);
        fixture.AssertSingleEscalationEvent();
    }

    [Fact]
    public void PartialAttributionResolutionRefreshesTheExistingEscalation()
    {
        using var fixture = new AttributionFixture();
        var original = fixture.ReadHold();
        var resolved = fixture.Pairs[0];
        var remaining = fixture.Pairs[1];
        var resolution = new AttributionResolutionOperatorIntentPayload(
            AttributionResolutionOperatorIntentPayload.Retired, "Retire the first finding.", ["operator-decision"]);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, fixture.Scenario.Store.ResolveUnresolvedAttribution(
            resolved.Goal, resolved.Candidate, resolved.Main, resolution, "retire-first", fixture.Clock.Now));

        var refreshed = fixture.ReadHold(owningTick: true);
        Assert.Equal(original.StableIdentity, refreshed.StableIdentity);
        Assert.DoesNotContain(resolved.FindingKey, refreshed.Reason);
        Assert.Contains(remaining.FindingKey, refreshed.Reason);
        Assert.Equal(refreshed.Reason, fixture.InboxReason());
        Assert.Equal(2, fixture.Deliveries.Count);
        Assert.Single(fixture.Deliveries.Distinct());
        fixture.AssertSingleEscalationEvent();
    }

    [Fact]
    public void MovingMainWithTheSameEscalatedFindingsDoesNotRedeliver()
    {
        using var fixture = new AttributionFixture();
        var original = fixture.ReadHold();
        var oldMain = fixture.Scenario.Main;
        fixture.Scenario.MoveMain();
        Assert.NotEqual(oldMain, fixture.Scenario.Main);
        fixture.EscalateCurrentPair();

        var moved = fixture.ReadHold();
        Assert.Equal(original.StableIdentity, moved.StableIdentity);
        foreach (var pair in fixture.Pairs)
            Assert.Contains(pair.FindingKey, moved.Reason);
        Assert.Equal(moved.Reason, fixture.InboxReason());
        Assert.Single(fixture.Deliveries);
        fixture.AssertSingleEscalationEvent();
    }

    [Fact]
    public void EscalatedAttributionReadOrdersFindingsAndRequiresBothRevisions()
    {
        using var fixture = new MemoFixture();
        var goal = GoalId.New().Value;
        var pair = new SoloRepairAttributionPair(goal, "z", "candidate", "main");
        EscalateAttribution(fixture.Store, fixture.Clock, pair, "Last finding.");
        EscalateAttribution(fixture.Store, fixture.Clock, pair with { FindingKey = "a" }, "First finding.");
        EscalateAttribution(fixture.Store, fixture.Clock, pair with { FindingKey = "b", Main = "other-main" }, "Other pair.");
        EscalateAttribution(fixture.Store, fixture.Clock, pair with { FindingKey = "c", Goal = GoalId.New().Value }, "Other goal.");
        var waiting = SoloBaselineRepairTransitions.Apply(fixture.Store,
            new SoloRepairAttributionEvent.WaitObserved(pair with { FindingKey = "d" }, Guid.NewGuid(), "Still waiting."),
            fixture.Clock);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, waiting.State);

        var findings = SoloBaselineRepairTransitions.ReadEscalatedAttributionFindings(fixture.Store, goal, pair.Candidate, pair.Main);
        Assert.Collection(findings,
            finding =>
            {
                Assert.Equal("a", finding.FindingKey);
                Assert.Contains("First finding.", finding.Detail);
            },
            finding =>
            {
                Assert.Equal("z", finding.FindingKey);
                Assert.Contains("Last finding.", finding.Detail);
            });
        Assert.Empty(SoloBaselineRepairTransitions.ReadEscalatedAttributionFindings(fixture.Store, goal, null, pair.Main));
        Assert.Empty(SoloBaselineRepairTransitions.ReadEscalatedAttributionFindings(fixture.Store, goal, pair.Candidate, null));
    }

    private static void EscalateAttribution(SoloBaselineRepairStore store, ManualClock clock, SoloRepairAttributionPair pair, string detail)
    {
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), detail), clock);
        clock.Now = clock.Now.AddMinutes(SoloBaselineRepairTransitions.AttributionBudgetMinutes);
        var observed = SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), detail), clock);
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated, observed.State);
    }

    private sealed class AttributionFixture : IDisposable
    {
        private readonly OrchestratorWorkspace _workspace;
        private readonly GoalLifecycleEventWriter _events;
        private readonly SoloBaselineRepairCoordinator _coordinator;
        private readonly string[] _findingKeys;

        internal Scenario Scenario { get; } = new();
        internal ManualClock Clock { get; } = new();
        internal List<string> Deliveries { get; } = [];
        internal SoloRepairAttributionPair[] Pairs => _findingKeys.Select(key =>
            new SoloRepairAttributionPair(Scenario.Goal.Id.Value, key, Scenario.Candidate, Scenario.Main)).ToArray();

        internal AttributionFixture()
        {
            var findings = new[] { Scenario.OlderFinding('1') with { Identity = "first-test" },
                Scenario.OlderFinding('2') with { Identity = "second-test" } };
            Scenario.Retain(findings);
            _findingKeys = findings.Select(SoloBaselineRepairStore.AttributionFindingKey).Order(StringComparer.Ordinal).ToArray();
            _workspace = OrchestratorWorkspace.ForProject("solo-repair-test", Path.Combine(Scenario.Root, "repo"),
                integrationBranch: "main", dataRootDirectory: Path.Combine(Scenario.Root, "data"));
            Assert.Equal(Scenario.StorePath, Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            _events = new GoalLifecycleEventWriter(Path.Combine(Scenario.Root, "escalation-events"), integrationBranch: "main");
            _coordinator = new SoloBaselineRepairCoordinator(_workspace, new AgentOrchestratorKernel(),
                new SoloRepairWorkflowTests.ControlledVerifier(Scenario.Root), _ => Scenario.Pair,
                _ => null, () => throw new InvalidOperationException("Unexpected routing."), _ => GoalLifecycleFacts.None,
                (goal, state, message, key) =>
                {
                    Deliveries.Add(key);
                    var source = $"conductor:{state}";
                    var result = OperatorInbox.RecordLandingEscalation(_workspace, goal, message, source);
                    _events.AppendIdempotent(goal.Id, key,
                        writer => writer.AppendGoalEscalated(goal.Id, state, goal.Status, message, source));
                    Assert.True(result.Delivered);
                    return result;
                },
                (_, _) => throw new InvalidOperationException("Unexpected inline execution."), clock: Clock);
            EscalateCurrentPair();
        }

        internal void EscalateCurrentPair()
        {
            foreach (var pair in Pairs)
                EscalateAttribution(Scenario.Store, Clock, pair, $"Evidence for finding {pair.FindingKey}.");
        }

        internal ConductorAdvanceOutcome.Held ReadHold(bool owningTick = false)
        {
            var goal = Scenario.Goal;
            var prefix = goal.Id.Value[..8];
            var result = owningTick
                ? _coordinator.TryAdvance(goal, prefix, ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid())
                : _coordinator.HoldIfUnprepared(goal, prefix, ConductorAutonomyPolicy.Permissive);
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
            Assert.Equal(ConductorHoldOwner.Operator, hold.Owner);
            return hold;
        }

        internal string? InboxReason()
        {
            using var inbox = JsonDocument.Parse(File.ReadAllText(Path.Combine(_workspace.OrchestratorDirectory, "landing-escalations.json")));
            return Assert.Single(inbox.RootElement.GetProperty("items").EnumerateArray()).GetProperty("reason").GetString();
        }

        internal void AssertSingleEscalationEvent()
        {
            using var entry = JsonDocument.Parse(Assert.Single(File.ReadLines(_events.EventFilePath(Scenario.Goal.Id))));
            Assert.Equal("GoalEscalated", entry.RootElement.GetProperty("eventType").GetString());
            Assert.Equal(Deliveries[0], entry.RootElement.GetProperty("deliveryId").GetString());
        }

        public void Dispose() => Scenario.Dispose();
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
            var finding = SoloRepairReplaySupport.Finding() with { Inherited = false, Reason = "capture unavailable" };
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
