using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GateReadyCandidateProjectionDifference
{
    private static readonly JsonSerializerOptions ValueFormat = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string DescribeHold(GateReadyCandidateProjection selected, GateReadyCandidateProjectionResult result)
    {
        var difference = result switch
        {
            GateReadyCandidateProjectionResult.Excluded excluded => $"live=Excluded reason={excluded.Reason}",
            GateReadyCandidateProjectionResult.Ready live => Describe(selected, live.Projection),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
        return $"post-gate binding changed; train held for fresh Ready projection; goal={selected.GoalId.Value}; {difference}";
    }

    internal static string Describe(GateReadyCandidateProjection selected, GateReadyCandidateProjection live)
    {
        // Report the same fields and use the same comparisons as GateReadyCandidateProjection.Equals.
        var differences = new List<string>();
        Add(nameof(selected.GoalId), selected.GoalId != live.GoalId, selected.GoalId.Value, live.GoalId.Value);
        Add(nameof(selected.BranchRevision), !selected.BranchRevision.Equals(live.BranchRevision, StringComparison.Ordinal),
            selected.BranchRevision, live.BranchRevision);
        Add(nameof(selected.MainRevision), !selected.MainRevision.Equals(live.MainRevision, StringComparison.Ordinal),
            selected.MainRevision, live.MainRevision);
        Add(nameof(selected.LifecycleState), selected.LifecycleState != live.LifecycleState,
            selected.LifecycleState, live.LifecycleState);
        Add(nameof(selected.VerificationState), selected.VerificationState != live.VerificationState,
            selected.VerificationState, live.VerificationState);
        Add(nameof(selected.ChangeRiskTier), selected.ChangeRiskTier != live.ChangeRiskTier,
            selected.ChangeRiskTier, live.ChangeRiskTier);
        Add(nameof(selected.AutoPromotionDisposition), selected.AutoPromotionDisposition != live.AutoPromotionDisposition,
            selected.AutoPromotionDisposition, live.AutoPromotionDisposition);
        Add(nameof(selected.LandingPaths), !selected.LandingPaths.SequenceEqual(live.LandingPaths, StringComparer.Ordinal),
            selected.LandingPaths, live.LandingPaths);
        Add(nameof(selected.ResourceKeys), !selected.ResourceKeys.SequenceEqual(live.ResourceKeys, StringComparer.Ordinal),
            selected.ResourceKeys, live.ResourceKeys);
        Add(nameof(selected.MergeEvidence), selected.MergeEvidence != live.MergeEvidence,
            selected.MergeEvidence, live.MergeEvidence);
        return string.Join("; ", differences);

        void Add<T>(string field, bool differs, T selectedValue, T liveValue)
        {
            if (differs)
                differences.Add($"{field} selected={JsonSerializer.Serialize(selectedValue, ValueFormat)} live={JsonSerializer.Serialize(liveValue, ValueFormat)}");
        }
    }
}
