using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each coordinator scenario owns its repository, database and verifier.
public sealed class SoloRepairTestSourceScanMemoTests
{
    private static readonly SoloRepairTestSourceScan Absent = new(true, [], ["tests/Sample.Tests"]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoordinatorReadsEachUnchangedRevisionOnceAcrossPasses(bool moveCandidate)
    {
        using var scenario = new Scenario();
        var original = scenario.Revisions;
        List<string> reads = [];
        var coordinator = scenario.Coordinator(revision =>
        {
            reads.Add(revision);
            return revision == original.MainRevision ? new(true, [], ["tests/Other.Tests"]) : Absent;
        });

        scenario.Advance(coordinator);
        Assert.Equal(new[] { original.BranchRevision, original.MainRevision }, reads);
        scenario.AssertFindingRetained();

        scenario.Advance(coordinator);
        Assert.Equal(new[] { original.BranchRevision, original.MainRevision }, reads);
        scenario.AssertFindingRetained();

        if (moveCandidate) scenario.MoveCandidate();
        scenario.Advance(coordinator);

        string?[] expected = moveCandidate
            ? [original.BranchRevision, original.MainRevision, scenario.Revisions.BranchRevision]
            : [original.BranchRevision, original.MainRevision];
        Assert.Equal(expected, reads);
        scenario.AssertFindingRetained();
    }

    [Fact]
    public void UnknownScanIsRetriedAndCompleteResultDecides()
    {
        using var scenario = new Scenario();
        var pair = scenario.Revisions;
        List<string> reads = [];
        var coordinator = scenario.Coordinator(revision =>
        {
            reads.Add(revision);
            return reads.Count == 1 ? SoloRepairTestSourceScan.Unknown("transient") : Absent;
        });

        scenario.Advance(coordinator);
        Assert.Equal(new[] { pair.BranchRevision }, reads);
        scenario.AssertFindingRetained();

        scenario.Advance(coordinator);

        Assert.Equal(new[] { pair.BranchRevision, pair.BranchRevision, pair.MainRevision }, reads);
        var retired = Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(scenario.Finding.Identity, retired.Finding.Identity);
        Assert.Equal($"test-absent:{scenario.Finding.Identity}@{pair.BranchRevision}/{pair.MainRevision}",
            retired.SupersedingAttempt);
        Assert.Empty(scenario.Store.ReadFindings(scenario.Goal.Id.Value));
    }

    [Fact]
    public void NinthRevisionEvictsLeastRecentlyUsedAndHitsRefreshRecency()
    {
        var memo = new SoloRepairTestSourceScanMemo();
        var revisions = Enumerable.Range(10, 9).Select(number => number.ToString("x40")).ToArray();
        var hits = 0;
        SoloRepairTestSourceScan Scan()
        {
            hits++;
            return Absent;
        }

        foreach (var revision in revisions.Take(8))
            Assert.Same(Absent, memo.Read(revision, Scan));

        Assert.Same(Absent, memo.Read(revisions[0].ToUpperInvariant(), Scan));
        Assert.Equal(8, hits);
        Assert.Same(Absent, memo.Read(revisions[8], Scan));
        Assert.Same(Absent, memo.Read(revisions[0], Scan));
        Assert.Equal(9, hits);
        Assert.Same(Absent, memo.Read(revisions[1], Scan));
        Assert.Equal(10, hits);
    }

    [Fact]
    public void ThrowingScanLeavesRevisionRetryable()
    {
        var memo = new SoloRepairTestSourceScanMemo();
        var revision = new string('a', 40);
        var failure = new InvalidOperationException();
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => memo.Read(revision, () => throw failure)));
        Assert.Same(Absent, memo.Read(revision, () => Absent));
    }

    [Fact]
    public void MutableRevisionNameIsNotMemoized()
    {
        var memo = new SoloRepairTestSourceScanMemo();
        var later = new SoloRepairTestSourceScan(true, [], ["tests/Other.Tests"]);
        Assert.Same(Absent, memo.Read("main", () => Absent));
        Assert.Same(later, memo.Read("main", () => later));
    }

    private sealed class Scenario : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;

        internal Scenario()
        {
            _workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            Revisions = new(_fixture.Context.CandidateSha, _fixture.Context.MainSha);
            Store = new(Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            Finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = _fixture.Context.CandidateSha,
                Main = _fixture.Context.MainSha,
                Baseline = _fixture.Context.MainSha,
                Identity = SoloAttributedFailureRouteFixture.First,
                Inherited = false,
                Reason = "capture unavailable",
                Request = null
            };
            Store.Retain(Goal.Id.Value, [Finding]);
        }

        internal GateReadyCandidateRevisionPair Revisions { get; private set; }
        internal SoloBaselineRepairStore Store { get; }
        internal SoloRepairFinding Finding { get; }
        internal Goal Goal => _fixture.Goal;

        internal SoloBaselineRepairCoordinator Coordinator(Func<string, SoloRepairTestSourceScan> readScan) =>
            new(_workspace, _fixture.Kernel, new SoloRepairWorkflowTests.ControlledVerifier(_fixture.Root),
                _ => Revisions, _ => null, () => throw new InvalidOperationException("Unexpected introduced-failure route."),
                _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Unexpected focused slot request."),
                readTestSources: (_, revision) => readScan(revision));

        internal void Advance(SoloBaselineRepairCoordinator coordinator) =>
            coordinator.TryAdvanceOnPass(Goal, Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive,
                Guid.NewGuid(), _ => Revisions);

        internal void MoveCandidate()
        {
            _fixture.Git("commit", "--allow-empty", "-m", "Move candidate");
            var revision = _fixture.Git("rev-parse", "HEAD");
            Assert.NotEqual(Revisions.BranchRevision, revision);
            Revisions = Revisions with { BranchRevision = revision };
        }

        internal void AssertFindingRetained()
        {
            Assert.Equal(Finding.Identity, Assert.Single(Store.ReadFindings(Goal.Id.Value)).Identity);
            Assert.Empty(Store.ReadRetiredFindings(Goal.Id.Value));
        }

        public void Dispose() => _fixture.Dispose();
    }
}
