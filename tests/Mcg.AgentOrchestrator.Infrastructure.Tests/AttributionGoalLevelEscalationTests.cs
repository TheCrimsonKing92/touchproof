using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the fixture owns its repository, databases, and clock.
public sealed class AttributionGoalLevelEscalationTests
{
    [Fact]
    public void Advance_AggregatesThreeFindingsAcrossMainAndCandidateMoves()
    {
        using var fixture = new Fixture();
        Assert.Equal(3, fixture.FindingKeys.Distinct(StringComparer.Ordinal).Count());

        var identity = SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, "attribution", fixture.GoalId);
        var deliveryKey = SoloBaselineRepairStore.Key("escalation", fixture.GoalId, identity);
        var perFindingKeys = fixture.FindingKeys.Select(findingKey => SoloBaselineRepairStore.Key("escalation", fixture.GoalId,
            SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, "finding", findingKey))).ToArray();

        AssertAggregatedHold(fixture, identity);

        fixture.MoveMain();
        AssertAggregatedHold(fixture, identity);
        fixture.MoveMain();
        AssertAggregatedHold(fixture, identity);
        AssertGoalLevelDeliveries(fixture, deliveryKey, perFindingKeys);

        fixture.MoveCandidate();
        AssertAggregatedHold(fixture, identity);
        AssertGoalLevelDeliveries(fixture, deliveryKey, perFindingKeys);
    }

    private static void AssertAggregatedHold(Fixture fixture, string identity)
    {
        fixture.ObserveWait(SoloRepairAttributionState.AttributionWaiting);
        fixture.ReachAttributionBound();
        fixture.ObserveWait(SoloRepairAttributionState.AttributionEscalated);
        var hold = fixture.Advance();
        Assert.Equal(identity, hold.StableIdentity);
        AssertFindingKeys(fixture.FindingKeys, hold.Reason);
    }

    private static void AssertGoalLevelDeliveries(Fixture fixture, string deliveryKey, string[] perFindingKeys)
    {
        Assert.DoesNotContain(fixture.Writes, write => perFindingKeys.Contains(write.Key, StringComparer.Ordinal));
        Assert.Equal(deliveryKey, Assert.Single(fixture.Writes.Select(write => write.Key).Distinct(StringComparer.Ordinal)));
        Assert.All(fixture.Writes, write => AssertFindingKeys(fixture.FindingKeys, write.Message));
    }

    private static void AssertFindingKeys(string[] expected, string message)
    {
        var keys = Regex.Matches(message, @"(?m)^- \[([^\r\n\]]+)\]").Select(match => match.Groups[1].Value);
        Assert.Equal(expected.Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _route = new();
        private readonly AgentOrchestratorKernel _kernel;
        private readonly SoloBaselineRepairStore _store;
        private readonly SoloBaselineRepairCoordinator _coordinator;
        private readonly SoloRepairCheckTestDatabase.ManualClock _clock = new();
        private string _candidate;
        private string _main;

        internal Fixture()
        {
            var workspace = SoloRepairWorkflowTests.Workspace(_route);
            var snapshot = _route.Kernel.ExportSnapshot();
            _kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Verified }).ToArray()
            });
            var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            repository.SaveAsync(_kernel).GetAwaiter().GetResult();
            _store = new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            _candidate = _route.Git("rev-parse", "candidate");
            _main = _route.Git("rev-parse", "main");

            var findings = new[] { SoloAttributedFailureRouteFixture.First, SoloAttributedFailureRouteFixture.Long,
                SoloAttributedFailureRouteFixture.Unknown }.Select(identity => SoloRepairReplaySupport.Finding() with
            {
                Candidate = _candidate, Main = _main, Baseline = _main,
                Identity = identity, Request = $"Sample.Tests FullyQualifiedName~{identity}",
                Inherited = false, Reason = "Unresolved verifier evidence"
            }).ToArray();
            _store.Retain(GoalId, findings);
            FindingKeys = findings.Select(SoloBaselineRepairStore.AttributionFindingKey).ToArray();

            var attempts = new SoloRepairCheckAttemptCoordinator(workspace,
                new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")),
                (_, _) => throw new InvalidOperationException("Unexpected focused attribution launch."));
            _coordinator = new(workspace, _kernel, new SoloRepairWorkflowTests.ControlledVerifier(_route.Root),
                _ => new(_candidate, _main), _ => null,
                () => throw new InvalidOperationException("Unexpected acceptance failure routing."),
                _ => GoalLifecycleFacts.None, (_, _, message, key) =>
                {
                    Writes.Add((key, message));
                    return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
                },
                (_, _) => throw new InvalidOperationException("Unexpected inline verification."),
                checkAttempts: attempts, clock: _clock);
        }

        internal string GoalId => _route.Goal.Id.Value;
        internal string[] FindingKeys { get; }
        internal List<(string Key, string Message)> Writes { get; } = [];

        internal void ObserveWait(SoloRepairAttributionState expected)
        {
            var tick = Guid.NewGuid();
            foreach (var findingKey in FindingKeys)
            {
                var pair = new SoloRepairAttributionPair(GoalId, findingKey, _candidate, _main);
                var outcome = SoloBaselineRepairTransitions.Apply(_store,
                    new SoloRepairAttributionEvent.WaitObserved(pair, tick, "Waiting for focused verifier evidence."), _clock);
                Assert.Equal(expected, outcome.State);
            }
        }

        internal void ReachAttributionBound() => _clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);

        internal ConductorAdvanceOutcome.Held Advance()
        {
            var escalated = SoloBaselineRepairTransitions.ReadEscalatedAttributionFindings(_store, GoalId, _candidate, _main);
            Assert.Equal(FindingKeys.Order(StringComparer.Ordinal), escalated.Select(row => row.FindingKey).Order(StringComparer.Ordinal));

            var goal = _kernel.GetGoal(_route.Goal.Id);
            var result = _coordinator.TryAdvance(goal, GoalId[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());
            Assert.NotNull(result);
            return Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        }

        internal void MoveMain()
        {
            _route.Git("switch", "main");
            _route.Git("commit", "--allow-empty", "-m", "Advance main without changing the tests");
            var main = _route.Git("rev-parse", "HEAD");
            _route.Git("switch", "candidate");
            Assert.NotEqual(_main, main);
            Assert.Equal(_candidate, _route.Git("rev-parse", "HEAD"));
            _main = main;
        }

        internal void MoveCandidate()
        {
            _route.Git("commit", "--allow-empty", "-m", "Advance candidate without changing the tests");
            var candidate = _route.Git("rev-parse", "HEAD");
            Assert.NotEqual(_candidate, candidate);
            Assert.Equal(_main, _route.Git("rev-parse", "main"));
            _candidate = candidate;
        }

        public void Dispose() => _route.Dispose();
    }
}
