using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private repository; launch observation is chained and scoped to this test context.
public sealed class BatchedMergeTreeStatusTests
{
    [Fact]
    public void ThreeCandidates_OneLaunchMatchesIndividualCleanAndConflictResults()
    {
        using var fixture = new AdditiveConflictGitFixture();
        var candidates = Candidates(fixture);
        var context = new WorkerGitContext();
        var launches = 0;
        var testName = HostCapacitySlotTimingWriter.CurrentTestName();
        var previous = Volatile.Read(ref GitCli.LaunchObserver);
        Action<string> observer = command =>
        {
            previous?.Invoke(command);
            if (command == "merge-tree" && HostCapacitySlotTimingWriter.CurrentTestName() == testName) Interlocked.Increment(ref launches);
        };
        IReadOnlyList<ReviewerMergeTreeStatus> results;
        Assert.Same(previous, Interlocked.CompareExchange(ref GitCli.LaunchObserver, observer, previous));
        try
        {
            var batch = context.ReadBatchedMergeTreeStatus(fixture.Repository, fixture.MainHead, candidates);
            results = batch.Results;
            Assert.Equal(1, batch.Launches);
            Assert.Equal(1, launches);
        }
        finally { Interlocked.CompareExchange(ref GitCli.LaunchObserver, previous, observer); }
        Assert.Equal(new[] { true, false, true }, results.Select(result => result.IsClean));
        for (var index = 0; index < candidates.Length; index++)
        {
            var reference = context.ReadReviewerMergeTreeStatus(fixture.Repository, fixture.MainHead, candidates[index]);
            Assert.Equal(reference.IsClean, results[index].IsClean);
            Assert.Equal(reference.ConflictPaths, results[index].ConflictPaths);
        }
        Assert.Equal(new[] { AdditiveConflictGitFixture.WidgetPath }, results[1].ConflictPaths);
    }

    [Fact]
    public void FourInReviewPartnersSharingRepositoryAndMain_BatchLaunchesOnceAgainstFourPerGoalLaunches()
    {
        using var fixture = new AdditiveConflictGitFixture();
        var goalIds = Enumerable.Range(0, 4).Select(_ => GoalId.New()).ToArray();
        var revisions = goalIds.ToDictionary(id => id, id => CleanCandidate(fixture, $"Partner {id.Value}"));
        GateReadyCandidateProjector Create() => CreateProjector(fixture, id => new(revisions[id], fixture.MainHead));
        var individual = Create();
        var perGoal = ObserveMergeTreeLaunches(() => goalIds.Select(id => individual.Project(Input(id))).ToArray());
        var grouped = Create();
        var batched = ObserveMergeTreeLaunches(() =>
        {
            var observations = grouped.PartnerMergeBatch!.Read(goalIds);
            return goalIds.Select(id => grouped.Project(Input(id), observations[id])).ToArray();
        });

        Assert.Equal(4, perGoal.Launches);
        Assert.Equal(1, batched.Launches);
        Assert.True(1 - (double)batched.Launches / perGoal.Launches >= 0.6);
        Assert.All(batched.Result, result => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(result));
        Assert.Equal(perGoal.Result, batched.Result);
    }

    [Fact]
    public void MixedCleanConflictAndUnreadablePartners_BatchedProjectionsEqualPerGoalProjections()
    {
        using var fixture = new AdditiveConflictGitFixture(
        [
            new("src/Zeta.cs", "base\n", "main\n", "goal\n"),
            new("src/Alpha.cs", "base\n", "main\n", "goal\n"),
            new("src/Middle.cs", "base\n", "main\n", "goal\n")
        ]);
        var clean = GoalId.New();
        var conflict = GoalId.New();
        var unreadable = GoalId.New();
        var revisions = new Dictionary<GoalId, string>
        {
            [clean] = CleanCandidate(fixture, "Clean partner"),
            [conflict] = fixture.OriginalHead,
            [unreadable] = new string('0', 40)
        };
        GateReadyCandidateProjector Create() => CreateProjector(fixture, id => new(revisions[id], fixture.MainHead));
        var individual = Create();
        var batched = Create();
        // Put the missing object first so the reader's fallback can fail before reaching the other members.
        GoalId[] goals = [unreadable, conflict, clean];
        var perGoal = goals.ToDictionary(id => id, id => individual.Project(Input(id)));
        var observations = batched.PartnerMergeBatch!.Read(goals);
        var projection = ObserveMergeTreeLaunches(() =>
            goals.ToDictionary(id => id, id => batched.Project(Input(id), observations[id])));
        var healthyOnly = batched.PartnerMergeBatch.Read([conflict, clean]);

        Assert.Equal(0, projection.Launches);
        Assert.NotNull(observations[unreadable].Error);
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(projection.Result[clean]);
        Assert.Equal(perGoal[clean], projection.Result[clean]);
        Assert.Equal(perGoal[unreadable], projection.Result[unreadable]);
        Assert.Equal(GateReadyCandidateExclusionReason.MergeIndeterminate,
            Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(projection.Result[unreadable]).Reason);
        Assert.Equal(projection.Result[clean], batched.Project(Input(clean), healthyOnly[clean]));
        foreach (var result in new[] { perGoal[conflict], projection.Result[conflict], batched.Project(Input(conflict), healthyOnly[conflict]) })
        {
            var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(result);
            Assert.Equal(GateReadyCandidateExclusionReason.MergeConflict, excluded.Reason);
            Assert.Equal(new[] { "src/Alpha.cs", "src/Middle.cs", "src/Zeta.cs" }, excluded.ConflictPaths);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartnerRevisionMovesAfterBatchedObservation_ProjectionStillExcludedAsStale(bool moveBranch)
    {
        using var fixture = new AdditiveConflictGitFixture();
        var goalId = GoalId.New();
        var initial = new GateReadyCandidateRevisionPair(CleanCandidate(fixture, "Partner"), fixture.MainHead);
        var movedRevision = CleanCandidate(fixture, "Moved tip");
        var moved = moveBranch ? initial with { BranchRevision = movedRevision } : initial with { MainRevision = movedRevision };
        var reads = 0;
        var projector = CreateProjector(fixture, _ => ++reads <= 2 ? initial : moved);
        var observation = projector.PartnerMergeBatch!.Read([goalId])[goalId];
        Assert.True(observation.Observation?.IsClean);

        var projection = ObserveMergeTreeLaunches(() => projector.Project(Input(goalId), observation));

        Assert.Equal(3, reads);
        Assert.Equal(0, projection.Launches);
        Assert.Equal(GateReadyCandidateExclusionReason.RevisionStale,
            Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(projection.Result).Reason);
    }

    [Fact]
    public void PrecomputedPairDiffersFromFirstRead_ProjectionUsesPerGoalReader()
    {
        using var fixture = new AdditiveConflictGitFixture();
        var goalId = GoalId.New();
        var branch = CleanCandidate(fixture, "Originally clean partner");
        var projector = CreateProjector(fixture, _ => new(branch, fixture.MainHead));
        var observation = projector.PartnerMergeBatch!.Read([goalId])[goalId];
        Assert.True(observation.Observation?.IsClean);
        branch = fixture.OriginalHead;

        var projection = ObserveMergeTreeLaunches(() => projector.Project(Input(goalId), observation));

        Assert.Equal(1, projection.Launches);
        var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(projection.Result);
        Assert.Equal(GateReadyCandidateExclusionReason.MergeConflict, excluded.Reason);
        Assert.Equal(new[] { AdditiveConflictGitFixture.WidgetPath }, excluded.ConflictPaths);
    }

    [Fact]
    public void CohortGatherWindowPartnerSelection_BatchedMatchesPerGoalIdsAndOrder()
    {
        using var fixture = new AdditiveConflictGitFixture();
        var readyId = GoalId.New();
        var inReview = Enumerable.Range(0, 4)
            .Select(_ => new Goal(GoalId.New(), "Cohort partner", [new TaskSpec(TaskId.New(), "Review", AgentRole.Reviewer)]))
            .OrderByDescending(goal => goal.Id.Value, StringComparer.Ordinal)
            .ToArray();
        var candidates = Candidates(fixture).Append(CleanCandidate(fixture, "Third clean partner")).ToArray();
        var branches = inReview.Select((goal, index) => (goal.Id, Branch: candidates[index]))
            .ToDictionary(partner => partner.Id, partner => partner.Branch);
        branches[readyId] = CleanCandidate(fixture, "Ready goal");
        GateReadyCandidateProjector Create() => CreateProjector(
            fixture, id => new(branches[id], fixture.MainHead), id => id == readyId
                ? "src/Mcg.AgentOrchestrator.Core/Application/GatherReady.cs"
                : $"tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Partner{id.Value}.cs");

        var individual = Create();
        var grouped = Create();
        var ready = new ConductorSpeculativeAcceptanceCandidate(readyId, individual.Project(Input(readyId)));
        var empty = new HashSet<string>(StringComparer.Ordinal);
        var perGoal = ObserveMergeTreeLaunches(() => InReviewCohortPartnerSelector.Select(
            inReview, ready, null, (goal, observation) => individual.Project(Input(goal.Id), observation),
            empty, empty, empty));
        var visited = new List<GoalId>();
        var batched = ObserveMergeTreeLaunches(() => InReviewCohortPartnerSelector.Select(
            inReview, ready, grouped.PartnerMergeBatch, (goal, observation) =>
            {
                visited.Add(goal.Id);
                return grouped.Project(Input(goal.Id), observation);
            }, empty, empty, empty));

        Assert.Equal(4, perGoal.Launches);
        Assert.Equal(1, batched.Launches);
        Assert.Equal(inReview.Select(goal => goal.Id), visited);
        Assert.Equal(new[] { inReview[3].Id.Value, inReview[2].Id.Value, inReview[0].Id.Value }, perGoal.Result);
        Assert.Equal(perGoal.Result, batched.Result);
    }

    private static GateReadyCandidateProjector CreateProjector(
        AdditiveConflictGitFixture fixture,
        Func<GoalId, GateReadyCandidateRevisionPair> readRevisions,
        Func<GoalId, string>? scopePath = null) =>
        GateReadyCandidateProjector.CreateForRepository(fixture.Repository, _ => fixture.Worktree, readRevisions,
            id => new GateReadyLandingScopeObservation(true,
                [scopePath?.Invoke(id) ?? "src/Mcg.AgentOrchestrator.Core/Application/Partner.cs"]),
            new WorkerGitContext());

    private static GateReadyCandidateInput Input(GoalId goalId) =>
        new(goalId, GoalLifecycleState.Verified, true, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto);

    private static string CleanCandidate(AdditiveConflictGitFixture fixture, string message)
    {
        var tree = AdditiveConflictGitFixture.Git(fixture.Repository, "rev-parse", $"{fixture.MainHead}^{{tree}}").Trim();
        return AdditiveConflictGitFixture.Git(fixture.Repository,
            "commit-tree", tree, "-p", fixture.MainHead, "-m", message).Trim();
    }

    private static (T Result, int Launches) ObserveMergeTreeLaunches<T>(Func<T> action)
    {
        var launches = 0;
        var testName = HostCapacitySlotTimingWriter.CurrentTestName();
        var previous = Volatile.Read(ref GitCli.LaunchObserver);
        Action<string> observer = command =>
        {
            previous?.Invoke(command);
            if (command == "merge-tree" && HostCapacitySlotTimingWriter.CurrentTestName() == testName)
                Interlocked.Increment(ref launches);
        };
        Assert.Same(previous, Interlocked.CompareExchange(ref GitCli.LaunchObserver, observer, previous));
        try
        {
            var result = action();
            return (result, launches);
        }
        finally { Interlocked.CompareExchange(ref GitCli.LaunchObserver, previous, observer); }
    }

    internal static string[] Candidates(AdditiveConflictGitFixture fixture)
    {
        var tree = AdditiveConflictGitFixture.Git(fixture.Repository, "rev-parse", $"{fixture.MainHead}^{{tree}}").Trim();
        string Clean(string name) => AdditiveConflictGitFixture.Git(fixture.Repository,
            "commit-tree", tree, "-p", fixture.MainHead, "-m", name).Trim();
        return [Clean("Clean candidate one"), fixture.OriginalHead, Clean("Clean candidate two")];
    }
}
