using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// A path is only a reference. Follow the reported train-tree line through history,
// and require all changes to that line since main to belong to one train member.
internal static class MergeTrainStackFrameAttribution
{
    internal static MergeTrainMemberBinding? TryAttribute(
        IReadOnlyList<string> resultPaths, string workspacePath,
        IReadOnlyList<MergeTrainMemberBinding> members, string? observedMainRevision,
        out IReadOnlyList<string> subjects, IReadOnlySet<string>? confirmedIdentities = null)
    {
        subjects = [];
        if (string.IsNullOrWhiteSpace(observedMainRevision) || members.Count == 0 ||
            members.Any(member => string.IsNullOrWhiteSpace(member.RebasedTrainHeadRevision))) return null;
        var failures = MergeTrainReachAttribution.ReadFailures(resultPaths, confirmedIdentities);
        if (failures is null) return null;
        var history = LineHistory.TryCreate(workspacePath, observedMainRevision, members);
        if (history is null) return null;
        var evidence = new SortedSet<string>(StringComparer.Ordinal);
        MergeTrainMemberBinding? attributed = null;
        foreach (var failure in failures)
        {
            var owner = history.ResolveFrame(failure.StackTrace, out var key);
            if (owner is null || (attributed is not null && attributed.GoalId != owner.GoalId)) return null;
            attributed = owner;
            evidence.Add((failure.TestName ?? "") + "@" + key);
        }
        subjects = evidence.ToArray();
        return attributed;
    }

    internal sealed class LineHistory(string workspacePath, string observedMainRevision,
        Dictionary<string, MergeTrainMemberBinding> commits)
    {
        private readonly Dictionary<string, MergeTrainMemberBinding?> _frames = new(StringComparer.Ordinal);

        internal static LineHistory? TryCreate(string workspacePath, string? observedMainRevision,
            IReadOnlyList<MergeTrainMemberBinding> members)
        {
            if (string.IsNullOrWhiteSpace(observedMainRevision) || members.Count == 0 ||
                members.Any(member => string.IsNullOrWhiteSpace(member.RebasedTrainHeadRevision))) return null;
            try
            {
                var commits = new Dictionary<string, MergeTrainMemberBinding>(StringComparer.Ordinal);
                var previous = observedMainRevision;
                foreach (var member in members)
                {
                    var range = GitCli.Run(workspacePath, "rev-list", previous + ".." + member.RebasedTrainHeadRevision);
                    if (!range.Succeeded || range.DrainTimedOut || !range.ProcessStarted) return null;
                    foreach (var commit in Lines(range.Output))
                        if (!commits.TryAdd(commit, member)) return null;
                    previous = member.RebasedTrainHeadRevision!;
                }
                return new(workspacePath, observedMainRevision, commits);
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return null;
            }
        }

        internal MergeTrainMemberBinding? ResolveFrame(string? stackTrace, out string? key, bool topFrameOnly = false)
        {
            key = null;
            try
            {
                var frame = TopFrame(workspacePath, stackTrace, topFrameOnly);
                if (frame is null) return null;
                key = frame.Value.Path + ":" + frame.Value.Line.ToString(CultureInfo.InvariantCulture);
                if (!_frames.TryGetValue(key, out var owner))
                    _frames.Add(key, owner = ReadOwner(frame.Value.Path, frame.Value.Line));
                return owner;
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return null;
            }
        }

        private MergeTrainMemberBinding? ReadOwner(string path, int lineNumber)
        {
            var lineNumberText = lineNumber.ToString(CultureInfo.InvariantCulture);
            var history = GitCli.Run(workspacePath, "log", "--format=train-commit:%H",
                $"-L{lineNumberText},{lineNumberText}:{path}", observedMainRevision + "..HEAD");
            if (!history.Succeeded || history.DrainTimedOut || !history.ProcessStarted) return null;
            MergeTrainMemberBinding? owner = null;
            foreach (var line in Lines(history.Output).Where(line => line.StartsWith("train-commit:", StringComparison.Ordinal)))
            {
                if (!commits.TryGetValue(line[13..], out var touchedBy) ||
                    (owner is not null && owner.GoalId != touchedBy.GoalId)) return null;
                owner = touchedBy;
            }
            return owner;
        }
    }

    private static bool IsLookupFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or
        NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException;

    private static IEnumerable<string> Lines(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (string Path, int Line)? TopFrame(string workspacePath, string? stack, bool topFrameOnly)
    {
        foreach (var line in Lines(stack ?? ""))
        {
            var match = Regex.Match(line, @" in (?<path>.+):line (?<n>\d+)\s*$",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!match.Success)
            {
                if (topFrameOnly && line.StartsWith("at ", StringComparison.Ordinal)) return null;
                continue;
            }
            var raw = match.Groups["path"].Value.Replace('\\', '/');
            var relative = Path.IsPathRooted(raw) ? Path.GetRelativePath(workspacePath, raw).Replace('\\', '/') : raw;
            var path = ExistingSource(workspacePath, relative);
            // Build artifacts can have another worktree root, or a deterministic /_/ root.
            if (path is null)
            {
                for (var index = 0; index < raw.Length; index++)
                {
                    if (index > 0 && raw[index - 1] != '/') continue;
                    path = ExistingSource(workspacePath, raw[index..]);
                    if (path is not null) break;
                }
            }
            if (path is null)
            {
                if (topFrameOnly) return null;
                continue;
            }
            return int.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? (path, number) : null;
        }
        return null;
    }

    private static string? ExistingSource(string workspacePath, string path)
    {
        if (!(path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ||
              path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase))) return null;
        var root = Path.GetFullPath(workspacePath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(workspacePath, path));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full)
            ? Path.GetRelativePath(workspacePath, full).Replace('\\', '/') : null;
    }
}
