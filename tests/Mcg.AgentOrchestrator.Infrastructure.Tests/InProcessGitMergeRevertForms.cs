using System.Globalization;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;
using static FixtureRepositoryWriter;
using static InProcessGitFunnel;

internal static class InProcessGitMergeRevertForms
{
    private const int MaxHistory = 256;
    private const string MergeSummary = "Merge made by the 'ort' strategy.";

    private enum Form { Unsupported, FastForwardOnly, MergeCommit, Merge, Revert, RevertMainline }

    private sealed record Change(Dictionary<string, string> Files, string[] Parents, string Message, string Reflog);
    private sealed record FileChange(string Path, string? Before, string? After, byte[] Bytes, int Insertions, int Deletions);

    internal static bool TryPlan(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment, Dictionary<string, string> config,
        Dictionary<string, string> staged, out Action? action, out string shape, out Func<string>? readOutput)
    {
        action = null;
        readOutput = null;
        shape = "";
        var form = args switch
        {
            ["merge", "--ff-only", _] => Form.FastForwardOnly,
            ["merge", "--no-ff", "-m", _, _] or ["merge", "--no-ff", "--no-edit", _] => Form.MergeCommit,
            ["merge", "--no-edit", _] => Form.Merge,
            ["revert", "--no-edit", _] => Form.Revert,
            ["revert", "--no-edit", "-m", "1", _] => Form.RevertMainline,
            _ => Form.Unsupported
        };
        var git = writer.GitDirectory;
        if (form == Form.Unsupported || HasCommitInProgress(git) ||
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(git, "packed-refs")) ||
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(git, "packed-refs.lock")) ||
            writer.HeadReference() is not { } reference || writer.ReadRef(reference) is not { } head ||
            !SafeFileLocation(git, "logs/" + reference) || !SafeFileLocation(git, "logs/HEAD"))
            return false;

        var operand = args[^1];
        if (!TryResolveOperand(writer, operand, out var target)) return false;
        var previous = writer.ReadCommitFiles(head);
        if (!EqualFiles(previous, staged) || !writer.TryReadTracked(staged.Keys, out var working) ||
            !staged.All(pair => working.TryGetValue(pair.Key, out var bytes) && HashBlob(bytes) == pair.Value))
            return false;

        var branch = reference["refs/heads/".Length..];
        var reverting = form is Form.Revert or Form.RevertMainline;
        var metadata = reverting ? "AUTO_MERGE" : "ORIG_HEAD";
        if (!SafeFileLocation(git, metadata)) return false;
        var change = reverting
            ? PlanRevert(writer, form, head, target, previous)
            : PlanMerge(writer, form, head, target, previous, operand, branch, args.Count == 5 ? args[3] : null);
        if (change is null || !TryDescribeChanges(writer, previous, change.Files, working, out var changes) ||
            !TryIdentity("COMMITTER", environment, config, out var committer))
            return false;

        var fastForward = change.Parents.Length == 0;
        var author = committer;
        if (!fastForward && !TryIdentity("AUTHOR", environment, config, out author)) return false;
        var diffstat = "";
        if (!reverting && !TryFormatDiffstat(changes, out diffstat)) return false;
        var summary = FormatSummary(changes);
        var output = "";
        action = () =>
        {
            var tip = target;
            if (!fastForward)
            {
                var tree = writer.WriteTree(change.Files);
                tip = writer.WriteCommit(tree, change.Parents, change.Message, author, committer);
                if (reverting) AtomicWrite(Path.Combine(git, metadata), Encoding.ASCII.GetBytes(tree + "\n"));
            }
            WriteWorkingFiles(writer.Root, changes);
            writer.WriteIndex(change.Files);
            writer.WriteRef(reference, tip);
            writer.AppendReflog(reference, head, tip, committer, change.Reflog);
            writer.AppendReflog("HEAD", head, tip, committer, change.Reflog);
            if (!reverting) AtomicWrite(Path.Combine(git, metadata), Encoding.ASCII.GetBytes(head + "\n"));
            if (reverting)
                output = FormatRevertSummary(writer, branch, tip, change.Message, author, committer) + summary;
            else
                output = (fastForward ? $"Updating {Abbreviate(writer, head)}..{Abbreviate(writer, tip)}\nFast-forward\n"
                    : MergeSummary + "\n") + diffstat + summary;
        };
        readOutput = () => output;
        shape = reverting ? "revert" : fastForward ? "merge-fast-forward" : "merge-commit";
        return true;
    }

    private static bool TryResolveOperand(FixtureRepositoryWriter writer, string operand, out string id)
    {
        id = "";
        if (operand.Length == 0 || operand.StartsWith('-') || !SafeFixturePath(operand)) return false;
        if (operand == "HEAD" || operand.StartsWith("refs/heads/", StringComparison.Ordinal))
            return GitRefFileResolver.TryResolveFullReference(writer.Root, operand, out id, _ => null);
        return GitRefFileResolver.TryResolve(writer.Root, operand, out id, _ => null);
    }

    private static Change? PlanMerge(FixtureRepositoryWriter writer, Form form, string head, string target,
        Dictionary<string, string> previous, string operand, string branch, string? message)
    {
        var basis = FindMergeBase(writer, head, target);
        if (basis is null || basis == target || form == Form.FastForwardOnly && basis != head) return null;
        var original = basis == head ? previous : writer.ReadCommitFiles(basis);
        var incoming = writer.ReadCommitFiles(target);
        var ours = ChangedPaths(original, previous);
        var theirs = ChangedPaths(original, incoming);
        // A rename or directory/file conflict can produce a different tree even when
        // the literal path sets are disjoint.
        if (ours.Overlaps(theirs) || MayRename(ours, original, previous) || MayRename(theirs, original, incoming) ||
            !CompatiblePaths(original.Keys.Concat(previous.Keys).Concat(incoming.Keys))) return null;

        var files = Apply(previous, incoming, theirs);
        if (basis == head && form != Form.MergeCommit)
            return new(files, [], "", $"merge {operand}: Fast-forward");

        if (message is null)
        {
            var kind = operand == target ? "commit" : "branch";
            message = $"Merge {kind} '{operand}'" + (branch is "main" or "master" ? "" : $" into {branch}");
        }
        message = message.TrimEnd(' ');
        if (message.Length == 0 || !Printable(message)) return null;
        return new(files, [head, target], message, $"merge {operand}: {MergeSummary}");
    }

    private static Change? PlanRevert(FixtureRepositoryWriter writer, Form form, string head, string target,
        Dictionary<string, string> previous)
    {
        var commit = ReadCommit(writer, target);
        var mainline = form == Form.RevertMainline;
        if ((mainline ? commit.Parents.Length < 2 : commit.Parents.Length != 1) ||
            commit.Subject.Length == 0 || !Printable(commit.Subject) ||
            commit.Subject.StartsWith("Revert \"", StringComparison.Ordinal)) return null;

        var parent = commit.Parents[0];
        var original = writer.ReadCommitFiles(parent);
        var reverted = writer.ReadCommitFiles(target);
        var paths = ChangedPaths(original, reverted);
        if (paths.Count == 0 || paths.Any(path => reverted.GetValueOrDefault(path) != previous.GetValueOrDefault(path)) ||
            MayRename(paths, reverted, original) || MayRename(ChangedPaths(reverted, previous), reverted, previous) ||
            !CompatiblePaths(original.Keys.Concat(reverted.Keys).Concat(previous.Keys))) return null;

        var subject = $"Revert \"{commit.Subject}\"";
        var explanation = mainline ? $", reversing\nchanges made to {parent}." : ".";
        return new(Apply(previous, original, paths), [head],
            $"{subject}\n\nThis reverts commit {target}{explanation}", $"revert: {subject}");
    }

    private static (string[] Parents, string Subject) ReadCommit(FixtureRepositoryWriter writer, string id)
    {
        var body = Encoding.UTF8.GetString(writer.ReadObject(id, "commit"));
        var separator = body.IndexOf("\n\n", StringComparison.Ordinal);
        if (separator < 0) throw new InvalidDataException("Fixture commit has no message separator.");
        var parents = body[..separator].Split('\n').Skip(1).TakeWhile(line => line.StartsWith("parent ", StringComparison.Ordinal))
            .Select(line => line[7..]).ToArray();
        var message = body[(separator + 2)..].TrimStart('\n');
        var subject = message.Split("\n\n", 2, StringSplitOptions.None)[0].TrimEnd('\n');
        return (parents, subject);
    }

    private static string? FindMergeBase(FixtureRepositoryWriter writer, string head, string target)
    {
        var parents = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TryAncestors(head, out var ours) || !TryAncestors(target, out var theirs)) return null;
        ours.IntersectWith(theirs);
        // Every parent of a common ancestor is itself common and cannot be a best base.
        var older = ours.SelectMany(id => parents[id]).ToHashSet(StringComparer.Ordinal);
        var best = ours.Except(older).Take(2).ToArray();
        return best.Length == 1 ? best[0] : null;

        bool TryAncestors(string tip, out HashSet<string> seen)
        {
            seen = new(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(tip);
            while (pending.TryPop(out var id))
            {
                if (!seen.Add(id)) continue;
                if (!parents.TryGetValue(id, out var links))
                {
                    if (parents.Count == MaxHistory) return false;
                    links = ReadCommit(writer, id).Parents;
                    parents.Add(id, links);
                }
                foreach (var link in links) pending.Push(link);
            }
            return true;
        }
    }

    private static HashSet<string> ChangedPaths(Dictionary<string, string> before, Dictionary<string, string> after) =>
        before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path)).ToHashSet(StringComparer.Ordinal);

    private static bool MayRename(HashSet<string> changed, Dictionary<string, string> before, Dictionary<string, string> after) =>
        changed.Any(path => !before.ContainsKey(path)) && changed.Any(path => !after.ContainsKey(path));

    private static Dictionary<string, string> Apply(Dictionary<string, string> current, Dictionary<string, string> source,
        HashSet<string> paths)
    {
        var files = new Dictionary<string, string>(current, StringComparer.Ordinal);
        foreach (var path in paths)
            if (source.TryGetValue(path, out var id)) files[path] = id;
            else files.Remove(path);
        return files;
    }

    private static bool CompatiblePaths(IEnumerable<string> paths)
    {
        var entries = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            if (!SafeFixturePath(path) || IsAttributesFile(path) || !Add(path, false)) return false;
            for (var slash = path.LastIndexOf('/'); slash >= 0; slash = path.LastIndexOf('/', slash - 1))
                if (!Add(path[..slash], true)) return false;
        }
        return true;

        bool Add(string path, bool directory) =>
            entries.TryAdd(path, (path, directory)) || entries[path] == (path, directory);
    }

    private static bool TryDescribeChanges(FixtureRepositoryWriter writer, Dictionary<string, string> previous,
        Dictionary<string, string> result, Dictionary<string, byte[]> working, out List<FileChange> changes)
    {
        changes = [];
        if (!writer.TryScanWorktree(result, ignoreCase: true, out var scan)) return false;
        foreach (var path in ChangedPaths(previous, result).Order(StringComparer.Ordinal))
        {
            var before = previous.GetValueOrDefault(path);
            var after = result.GetValueOrDefault(path);
            if (!SafeFileLocation(writer.Root, path) || writer.HasWorkingAttributes(path) ||
                before is null && Path.Exists(Path.Combine(writer.Root, path)) ||
                scan.NestedWorktrees.Any(root => path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
                return false;
            var oldBytes = before is null ? [] : working[path];
            var bytes = after is null ? [] : writer.ReadObject(after, "blob");
            if (!TryLineChange(oldBytes, bytes, out var insertions, out var deletions) ||
                before is not null && after is not null && Math.Max(oldBytes.Length, bytes.Length) >= 400 && deletions > 0)
                return false;
            changes.Add(new(path, before, after, bytes, insertions, deletions));
        }
        return true;
    }

    private static void WriteWorkingFiles(string root, List<FileChange> changes)
    {
        foreach (var change in changes.Where(change => change.After is not null))
            AtomicWrite(Path.Combine(root, change.Path), change.Bytes);
        foreach (var change in changes.Where(change => change.After is null))
        {
            var path = Path.Combine(root, change.Path);
            File.Delete(path);
            for (var directory = Path.GetDirectoryName(path)!;
                 directory != root && !Directory.EnumerateFileSystemEntries(directory).Any();
                 directory = Path.GetDirectoryName(directory)!)
                Directory.Delete(directory);
        }
    }

    private static bool TryFormatDiffstat(List<FileChange> changes, out string output)
    {
        output = "";
        if (changes.Count == 0) return true;
        var pathWidth = changes.Max(change => change.Path.Length);
        var maxLines = changes.Max(change => change.Insertions + change.Deletions);
        var digitWidth = maxLines.ToString(CultureInfo.InvariantCulture).Length;
        // RunGitProbe captures stdout and strips inherited COLUMNS, so Git uses 80 columns.
        // Git reserves five separator columns and one trailing blank column before scaling.
        if (pathWidth > 40 || pathWidth + digitWidth + maxLines + 6 > 80) return false;
        var builder = new StringBuilder();
        foreach (var change in changes)
        {
            var lines = change.Insertions + change.Deletions;
            builder.Append(' ').Append(change.Path.PadRight(pathWidth)).Append(" | ")
                .Append(lines.ToString(CultureInfo.InvariantCulture).PadLeft(digitWidth));
            if (lines > 0) builder.Append(' ').Append('+', change.Insertions).Append('-', change.Deletions);
            builder.Append('\n');
        }
        output = builder.ToString();
        return true;
    }

    private static string FormatSummary(List<FileChange> changes)
    {
        if (changes.Count == 0) return "";
        var insertions = changes.Sum(change => change.Insertions);
        var deletions = changes.Sum(change => change.Deletions);
        var text = new StringBuilder($" {changes.Count} file{(changes.Count == 1 ? "" : "s")} changed");
        if (insertions > 0) text.Append($", {insertions} insertion{(insertions == 1 ? "" : "s")}(+)");
        if (deletions > 0) text.Append($", {deletions} deletion{(deletions == 1 ? "" : "s")}(-)");
        if (insertions == 0 && deletions == 0) text.Append(", 0 insertions(+), 0 deletions(-)");
        text.Append('\n');
        foreach (var change in changes)
        {
            if (change.Before is null) text.Append($" create mode 100644 {change.Path}\n");
            if (change.After is null) text.Append($" delete mode 100644 {change.Path}\n");
        }
        return text.ToString();
    }

    private static string FormatRevertSummary(FixtureRepositoryWriter writer, string branch, string tip,
        string message, Identity author, Identity committer)
    {
        var subject = message[..message.IndexOf('\n')];
        var output = $"[{branch} {Abbreviate(writer, tip)}] {subject}\n";
        if (author.Name != committer.Name || author.Email != committer.Email)
            output += $" Author: {author.Name} <{author.Email}>\n";
        var date = author.Date.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture);
        var offset = author.Date.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "");
        return output + $" Date: {date} {offset}\n";
    }

    private static bool Printable(string value) => value.All(c => c is >= ' ' and <= '~');
}
