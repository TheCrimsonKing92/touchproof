using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// Parallel-safe: uses in-memory projections and receipts.
public sealed class MergeTrainUnattributedFailureSuppressionTests
{
    private static readonly string Main = new('a', 40);

    [Theory]
    [InlineData(MergeTrainGateOutcome.InfrastructureFailure, 3)]
    [InlineData(MergeTrainGateOutcome.Failed, 3)]
    [InlineData(MergeTrainGateOutcome.Failed, 2)]
    public void EligibleReceipt_EmitsEachPairInBothOrders(MergeTrainGateOutcome outcome, int memberCount)
    {
        var members = CreateMembers();
        var receipt = CreateReceipt(members[..memberCount], outcome);
        var selected = members[..memberCount];

        AssertAllPairs(selected, MergeTrainUnattributedFailureSuppression.PairFingerprints(
            selected, receipt, attributed: null));
    }

    [Theory]
    [InlineData(MergeTrainGateOutcome.Failed, true)]
    [InlineData(MergeTrainGateOutcome.Passed, false)]
    [InlineData(MergeTrainGateOutcome.Invalidated, false)]
    public void OtherReceipts_EmitNoPairs(MergeTrainGateOutcome outcome, bool hasAttribution)
    {
        var members = CreateMembers();
        var receipt = CreateReceipt(members, outcome);
        var attributed = hasAttribution ? receipt.Identity.Members[0] : null;

        Assert.Empty(MergeTrainUnattributedFailureSuppression.PairFingerprints(members, receipt, attributed));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FewerThanTwoSelectedMembers_EmitNoPairs(int memberCount)
    {
        var members = CreateMembers();
        var receipt = CreateReceipt(members, MergeTrainGateOutcome.InfrastructureFailure);

        Assert.Empty(MergeTrainUnattributedFailureSuppression.PairFingerprints(
            members[..memberCount], receipt, attributed: null));
    }

    internal static void AssertAllPairs(IReadOnlyList<GateReadyCandidateProjection> members,
        IReadOnlyCollection<string> actual)
    {
        var expected = from first in members
                       from second in members
                       where first.GoalId != second.GoalId
                       select ConductorAcceptanceCohortSelector.PairFingerprint(first, second);
        Assert.Equal(members.Count * (members.Count - 1), actual.Count);
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    internal static GateReadyCandidateProjection CreateProjection(char id, string main, string? ownChangeIdentity = null) =>
        new(new GoalId(new string(id, 32)), GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            [$"src/Member{id}.cs"], [$"member:{id}"], new GateReadyMergeEvidence(
                new string(id, 40), main, GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected))
        {
            OwnChangeIdentity = ownChangeIdentity
        };

    private static GateReadyCandidateProjection[] CreateMembers() =>
        [CreateProjection('1', Main, "own-change-1"), CreateProjection('2', Main), CreateProjection('3', Main)];

    private static MergeTrainReceipt CreateReceipt(IReadOnlyList<GateReadyCandidateProjection> members,
        MergeTrainGateOutcome outcome)
    {
        var bindings = new ConductorMergeTrainSelection(members).BindMembers()
            .Select(member => member.WithRebasedHead(member.BranchRevision)).ToArray();
        var identity = MergeTrainIdentity.Create(bindings, Main, new string('b', 40), "manifest");
        return new MergeTrainReceipt("receipt", identity, outcome, DateTimeOffset.UnixEpoch, 0, [], null, []);
    }
}
