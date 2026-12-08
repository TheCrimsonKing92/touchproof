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
        long files = 0;
        long bytes = 0;
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                return (0, 0);
            foreach (var path in EnumerateFiles(root, ignoreInaccessible: true))
            {
                try
                {
                    bytes += new FileInfo(path).Length;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (files, bytes);
    }

    // Retention's existing deletion rule requires a complete measurement before deleting.
    internal static (long Files, long Bytes) MeasureForRemoval(string root)
    {
        long files = 0;
        long bytes = 0;
        foreach (var path in EnumerateFiles(root, ignoreInaccessible: false))
        {
            bytes += new FileInfo(path).Length;
            files++;
        }
        return (files, bytes);
    }

    private static IEnumerable<string> EnumerateFiles(string root, bool ignoreInaccessible) =>
        Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = ignoreInaccessible
        });
}
