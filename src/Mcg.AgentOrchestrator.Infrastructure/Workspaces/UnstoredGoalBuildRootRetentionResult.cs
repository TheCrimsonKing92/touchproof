using System.Collections.ObjectModel;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record UnstoredGoalBuildRootRetentionResult(
    int InspectedCount,
    int ReclaimedCount,
    long BytesReclaimed,
    IReadOnlyDictionary<UnstoredGoalBuildRootKeepReason, int> Kept,
    IReadOnlyList<string> ReclaimedRoots,
    string? NextCursor,
    string SummaryLine)
{
    public IReadOnlyDictionary<string, long> ReclaimedBytesByReason { get; init; } = ReadOnlyDictionary<string, long>.Empty;
    public IReadOnlyList<BuildRootReclaimTarget> Targets { get; init; } = [];
}
