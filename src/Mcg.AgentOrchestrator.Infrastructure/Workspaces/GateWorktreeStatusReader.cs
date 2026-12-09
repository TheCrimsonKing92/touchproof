namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GateWorktreeStatusReader
{
    internal static HashSet<string>? ReadUntrackedPaths(string root, StringComparer pathComparer)
    {
        if (WorktreeChangeSetScanner.TryReadStatus(root, "GoalAcceptanceVerifier.ReadGateUntrackedPaths", out var scanned, out var deadline))
            return new(scanned.Untracked, pathComparer);
        if (deadline is not null)
            return null;

        var status = GitCli.Run(root, "status", "--porcelain=v1", "-z", "--untracked-files=all");
        if (!InspectionSucceeded(status))
            return null;
        var paths = new HashSet<string>(pathComparer);
        var entries = status.Output.Split('\0');
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry.Length < 4 || entry[2] != ' ')
                continue;
            if (entry[0] == '?' && entry[1] == '?')
                paths.Add(entry[3..]);
            // Porcelain -z puts the original path in a second NUL field for renames and copies.
            else if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C')
                index++;
        }
        return paths;
    }

    internal static bool InspectionSucceeded(GitCli.GitResult result) =>
        result.Succeeded && !result.DrainTimedOut;
}
