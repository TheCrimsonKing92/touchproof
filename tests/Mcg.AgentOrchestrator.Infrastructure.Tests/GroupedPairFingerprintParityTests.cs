using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: projections and their identity resolvers are local to each case.
public sealed class GroupedPairFingerprintParityTests
{
    private static readonly string Main = new('f', 40);

    // Captured from the old PairFingerprint interpolation before it was moved.
    [Theory]
    [InlineData(true, "00000000000000000000000000000001:first-change:00000000000000000000000000000002:0000000000000000000000000000000000000002:ffffffffffffffffffffffffffffffffffffffff")]
    [InlineData(false, "00000000000000000000000000000001:0000000000000000000000000000000000000001:00000000000000000000000000000002:0000000000000000000000000000000000000002:ffffffffffffffffffffffffffffffffffffffff")]
    public void Compute_matches_legacy_pair_fingerprint(bool hasOwnChangeIdentity, string expected)
    {
        var first = Projection(1);
        var second = Projection(2);
        if (hasOwnChangeIdentity)
        {
            first = first.WithOwnChangeIdentity(() => "first-change");
        }

        Assert.Equal(expected, GroupedPairFingerprint.Compute(first, second));
        Assert.NotEqual(expected, GroupedPairFingerprint.Compute(second, first));
    }

    private static GateReadyCandidateProjection Projection(int member) =>
        new(new GoalId(member.ToString("x32")), GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            [$"src/Member{member}.cs"], [$"member:{member}"],
            new GateReadyMergeEvidence(member.ToString("x40"), Main,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));
}
