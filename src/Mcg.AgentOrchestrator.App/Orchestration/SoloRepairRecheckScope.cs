using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairRecheckScope(
    bool DiffKnown,
    IReadOnlyList<string> ChangedPaths,
    ReverseDependencyTestSelection Selection,
    IReadOnlyDictionary<string, IReadOnlyList<string>> TestSources)
{
    internal static SoloRepairRecheckScope Unknown { get; } =
        new(false, [], ReverseDependencyTestSelection.Unavailable, new Dictionary<string, IReadOnlyList<string>>());

    internal string Reason { get; init; } = "scope-unknown:not-read";

    internal IReadOnlyDictionary<string, (string Path, string Owner)> ProjectClosureHits { get; init; } =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal);

    internal bool CanSuppress => DiffKnown &&
        (ChangedPaths.Count == 0 || Selection.Outcome == ReverseDependencySelectionOutcome.Resolved);
}
