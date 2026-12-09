using System.Collections.ObjectModel;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record TerminalBuildRootRetentionResult(
    int ReclaimedCount,
    long BytesReclaimed,
    IReadOnlyDictionary<TerminalBuildRootSkipReason, int> Skipped,
    IReadOnlyList<string> ReclaimedRoots,
    string SummaryLine,
    TerminalBuildRootRetainedBytes RetainedBytes)
{
    public IReadOnlyDictionary<string, long> ReclaimedBytesByReason { get; init; } = ReadOnlyDictionary<string, long>.Empty;
    public IReadOnlyList<BuildRootReclaimTarget> Targets { get; init; } = [];
}
