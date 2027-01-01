using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: all candidates, pass state and progress recorders are local.
public sealed class MergeTrainFormationLeftOutTests
{
    [Fact]
    public void ReportsEachOmissionInOrderIncludingExcludedAfterCap()
    {
        var reports = new List<(GoalId, string)>();
        var selection = ConductorMergeTrainSelector.Select(
            [Ready(1), Ready(2), Excluded(3), Ready(4), Ready(5), Excluded(6), Ready(7), Ready(7)],
            ineligibleGoalIds: new HashSet<string> { Id(2).Value },
            onLeftOut: (id, reason) => reports.Add((id, reason)));

        Assert.Equal(new[] { Id(1), Id(4), Id(5) }, Assert.IsType<ConductorMergeTrainSelection>(selection)
            .Members.Select(member => member.GoalId));
        Assert.Equal(new[]
        {
            (Id(2), "IneligibleCriterionEvidence"), (Id(3), "excluded:ScopeEmpty"),
            (Id(6), "member-cap"), (Id(7), "member-cap"), (Id(7), "member-cap")
        }, reports);
    }

    [Fact]
    public void ClassifiesOrderedDistinctOmissionsWithoutGoalAttribution()
    {
        var bound = new MergeTrainOldestWaiterPassBound();
        var reports = new List<string>();
        var selection = bound.Select([Ready(2), Excluded(3), Ready(1), Ready(4), Ready(3)],
            new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), 17,
            _ => { }, (_, reason) => reports.Add(reason));
        Assert.Equal(new[] { "excluded:ScopeEmpty", "member-cap" }, reports);
        var lines = new List<string>();
        MergeTrainFormationLeftOut.Record(selection, [Id(1), Id(5), Id(3), Id(2), Id(3), Id(4)],
            bound.LastLeftOut, 17, lines.Add);
        var line = Assert.Single(lines);
        Assert.Equal($"TRAIN_FORMATION tick=17 members={Id(2).Value},{Id(1).Value},{Id(4).Value} " +
            "left=00000005:filtered-before-selection left=00000003:excluded:ScopeEmpty", line);
        Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goal));
        Assert.Equal("train-formation", kind);
        Assert.Null(goal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void PreservesMemberOrderAndRecordsOnlyFormedTrains(int count)
    {
        var candidates = Enumerable.Range(1, count).Select(Ready).ToArray();
        foreach (var order in new[] { candidates, candidates.Reverse().ToArray(), candidates.Skip(1).Concat(candidates.Take(1)).ToArray() })
        {
            var original = ConductorMergeTrainSelector.Select(order);
            var reasons = new Dictionary<GoalId, string>();
            var selection = ConductorMergeTrainSelector.Select(order, onLeftOut: reasons.Add);
            Assert.Equal(original?.Members.Select(member => member.GoalId).ToArray(),
                selection?.Members.Select(member => member.GoalId).ToArray());
            var lines = new List<string>();
            MergeTrainFormationLeftOut.Record(selection, order.Select(candidate => candidate.GoalId), reasons, 9, lines.Add);
            if (count < 2)
            {
                Assert.Empty(lines);
                continue;
            }
            var expected = string.Join(',', order.Take(3).Select(candidate => candidate.GoalId.Value));
            var suffix = count == 4 ? $" left={order[3].GoalId.Value[..8]}:member-cap" : "";
            Assert.Equal($"TRAIN_FORMATION tick=9 members={expected}{suffix}", Assert.Single(lines));
        }
    }

    private static GoalId Id(int index) => new(index.ToString("x8") + new string('0', 24));

    private static ConductorSpeculativeAcceptanceCandidate Excluded(int index) => new(Id(index),
        new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.ScopeEmpty));

    private static ConductorSpeculativeAcceptanceCandidate Ready(int index) => new(Id(index),
        new GateReadyCandidateProjectionResult.Ready(new(Id(index), GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            [$"src/{index}.cs"], [$"resource:{index}"],
            new(index.ToString("x40"), new string('f', 40), GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected))));
}
