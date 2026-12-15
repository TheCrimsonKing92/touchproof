using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorConflictRoundBlockerClassifier
{
    private const string PreExisting = @"pre[- ]?existing";
    private const string MergeState = @"(?:unmerged\s+(?:files?|paths?|entries?)|(?:conflict|merge)\s+markers?)";
    private static readonly Regex PreExistingMergeState = new(
        $@"\b(?:{PreExisting}\s+{MergeState}|{MergeState}(?:\s+(?:that|are|were|is|was|apparently|already))*[\s:(]+{PreExisting})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool BlamesOwnRound(TaskSpec task, string roundDeveloperTaskId, bool admitted, string mainSha,
        IReadOnlyList<string> conflictPaths, string worktree, Func<string, string?> readMergeHead, out string blocker)
    {
        blocker = string.Empty;
        if (!admitted || task.RequiredRole != AgentRole.Developer || task.Status != WorkTaskStatus.Failed ||
            task.Id.Value != roundDeveloperTaskId || !WorkerResultBlockers.TryFindHardFailureBlocker(task.LastVerification, out blocker) ||
            (!PreExistingMergeState.IsMatch(blocker) && !NamesConflictPath(blocker, conflictPaths, worktree)))
            return false;

        try { return readMergeHead(worktree) == mainSha; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool NamesConflictPath(string blocker, IReadOnlyList<string> conflictPaths, string worktree)
    {
        var text = blocker.Replace('\\', '/');
        var root = worktree.Replace('\\', '/').TrimEnd('/') + "/";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in conflictPaths)
        {
            var relative = path.Replace('\\', '/');
            if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
            if (relative.Length > 0 && (ContainsPath(text, relative, comparison) ||
                ContainsPath(text, "./" + relative, comparison) || ContainsPath(text, root + relative, comparison)))
                return true;
        }
        return false;
    }

    private static bool ContainsPath(string text, string path, StringComparison comparison)
    {
        var start = 0;
        while ((start = text.IndexOf(path, start, comparison)) >= 0)
        {
            var end = start + path.Length;
            var startsHere = start == 0 || !IsPathCharacter(text[start - 1]);
            var endsHere = end == text.Length || !IsPathCharacter(text[end]) ||
                (text[end] == '.' && (end + 1 == text.Length || !IsPathCharacter(text[end + 1])));
            if (startsHere && endsHere) return true;
            start++;
        }
        return false;
    }

    private static bool IsPathCharacter(char value) => char.IsLetterOrDigit(value) || value is '_' or '-' or '.' or '/';
}
