using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum BuildRootReclaimOutcome
{
    Reclaimed,
    Kept,
    Failed
}

internal sealed record BuildRootReclaimTarget(
    string Root,
    string Actor,
    string OwnershipObservation,
    string Policy,
    BuildRootReclaimOutcome Outcome,
    string Reason,
    long FileCount,
    long ByteCount)
{
    internal const string TerminalGoalRetention = "terminal-goal-retention";
    internal const string UnstoredGoalRetention = "unstored-goal-retention";
    internal const string OrphanGoalReclaimer = "orphan-goal-reclaimer";

    internal static string FormatReason<T>(T reason) where T : struct, Enum =>
        Regex.Replace(reason.ToString(), "([a-z])([A-Z])", "$1-$2").ToLowerInvariant();

    internal static (long Files, long Bytes) MeasureTree(string root)
    {
        var walk = DirectorySizeWalker.Default.MeasureDirectory(root);
        return (walk.Files, walk.Bytes);
    }

    // Retention's existing deletion rule requires a complete measurement before deleting.
    internal static (long Files, long Bytes) MeasureForRemoval(string root)
    {
        var walk = DirectorySizeWalker.Default.MeasureDirectory(root, stopOnFailure: true);
        walk.FirstFailure?.Throw();
        return (walk.Files, walk.Bytes);
    }
}
