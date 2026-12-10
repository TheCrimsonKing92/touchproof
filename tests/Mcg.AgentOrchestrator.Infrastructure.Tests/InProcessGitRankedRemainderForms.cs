using System.Globalization;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;
using static InProcessGitFunnel;

internal static class InProcessGitRankedRemainderForms
{
    private const string BranchPrefix = "refs/heads/";
    private const int MaxHistory = 4096;

    internal static string? IdentifyShape(IReadOnlyList<string> args) => args switch
    {
        ["merge-base", "--is-ancestor", var ancestor, var tip] when IsOperand(ancestor) && IsOperand(tip) => "merge-base-is-ancestor",
        ["merge-base", var left, var right] when IsOperand(left) && IsOperand(right) => "merge-base",
        ["rev-list", "--count", var tip] when IsOperand(tip) => "rev-list-count",
        ["rev-list", "--parents", "-1", var tip] when IsOperand(tip) => "rev-list-parents",
        ["update-index", "--refresh"] => "update-index-refresh",
        ["symbolic-ref", "HEAD"] => "symbolic-ref-head-read",
        ["symbolic-ref", "HEAD", var target] when target.StartsWith(BranchPrefix, StringComparison.Ordinal) => "symbolic-ref-head-set",
        _ => null
    };

    private static bool IsOperand(string value) => value.Length > 0 && !value.StartsWith('-');

    internal static bool TryPlan(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> config, out Action? action, out string output, out string shape, out int exit)
    {
        action = () => { };
        output = "";
        exit = 0;
        shape = IdentifyShape(args) ?? "";
        return shape switch
        {
            "update-index-refresh" => writer.TryPlanIndexRefresh(config.GetValueOrDefault("core.trustctime") != "false", out action),
            "symbolic-ref-head-read" or "symbolic-ref-head-set" => PlanSymbolicHead(writer, args, config, ref action, out output),
            "merge-base-is-ancestor" or "merge-base" or "rev-list-count" or "rev-list-parents" =>
                PlanHistory(writer, args, shape, out output, out exit),
            _ => false
        };
    }

    private static bool PlanHistory(FixtureRepositoryWriter writer, IReadOnlyList<string> args, string shape,
        out string output, out int exit)
    {
        output = "";
        exit = 0;
        if (Path.Exists(Path.Combine(writer.CommonDirectory, "objects/info/commit-graph")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "objects/info/commit-graphs")) ||
            !TryReadFixtureRevision(writer, args[^1], out var tip)) return false;

        if (args[0] == "rev-list" && Path.Exists(Path.Combine(writer.Root, args[^1]))) return false;
        if (shape == "rev-list-parents")
        {
            var parents = ReadParents(writer, tip);
            foreach (var parent in parents) ReadParents(writer, parent);
            output = string.Join(' ', new[] { tip }.Concat(parents)) + "\n";
            return true;
        }

        if (!TryReadHistory(writer, tip, out var reachable)) return false;
        if (shape == "rev-list-count")
        {
            output = reachable.Count.ToString(CultureInfo.InvariantCulture) + "\n";
            return true;
        }

        if (!TryReadFixtureRevision(writer, args[^2], out var left)) return false;
        if (shape == "merge-base-is-ancestor")
        {
            if (!reachable.ContainsKey(left))
            {
                ReadParents(writer, left);
                exit = 1;
            }
            return true;
        }

        if (!TryReadHistory(writer, left, out var leftHistory)) return false;
        var common = leftHistory.Keys.Where(reachable.ContainsKey).ToArray();
        // A direct parent of any common commit is common and cannot be a best base.
        var older = common.SelectMany(id => reachable[id]).ToHashSet(StringComparer.Ordinal);
        var best = common.Where(id => !older.Contains(id)).Take(2).ToArray();
        if (best.Length > 1) return false;
        if (best.Length == 0) exit = 1;
        else output = best[0] + "\n";
        return true;
    }

    private static bool TryReadHistory(FixtureRepositoryWriter writer, string tip, out Dictionary<string, string[]> history)
    {
        history = new(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(tip);
        while (pending.TryPop(out var id))
        {
            if (history.ContainsKey(id)) continue;
            if (history.Count == MaxHistory) return false;
            var parents = ReadParents(writer, id);
            history.Add(id, parents);
            foreach (var parent in parents) pending.Push(parent);
        }
        return true;
    }

    private static string[] ReadParents(FixtureRepositoryWriter writer, string id)
    {
        if (!IsObjectId(id) || !SafeFileLocation(writer.CommonDirectory, $"objects/{id[..2]}/{id[2..]}"))
            throw new InvalidDataException("Unsupported fixture commit location.");
        var body = Encoding.UTF8.GetString(writer.ReadObject(id, "commit"));
        var endOfHeader = body.IndexOf("\n\n", StringComparison.Ordinal);
        if (endOfHeader < 0) throw new InvalidDataException("Fixture commit has no message separator.");
        var headers = body[..endOfHeader].Split('\n');
        if (!headers[0].StartsWith("tree ", StringComparison.Ordinal) || !IsObjectId(headers[0][5..]))
            throw new InvalidDataException("Fixture commit has no valid tree id.");
        var parents = headers.Skip(1).TakeWhile(line => line.StartsWith("parent ", StringComparison.Ordinal))
            .Select(line => line[7..]).ToArray();
        var identity = parents.Length + 1;
        if (parents.Any(parent => !IsObjectId(parent)) || parents.Distinct(StringComparer.Ordinal).Count() != parents.Length ||
            headers.Length < identity + 2 || !headers[identity].StartsWith("author ", StringComparison.Ordinal) ||
            !headers[identity + 1].StartsWith("committer ", StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported fixture commit headers.");
        return parents;
    }

    private static bool IsObjectId(string value) => value.Length == 40 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool PlanSymbolicHead(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> config, ref Action? action, out string output)
    {
        output = "";
        var headPath = Path.Combine(writer.GitDirectory, "HEAD");
        var current = writer.HeadReference();
        if (current is null || File.ReadAllText(headPath, Encoding.ASCII) != $"ref: {current}\n" ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "packed-refs.lock")) ||
            !TryReadBranch(writer, current, out _)) return false;
        if (args.Count == 2)
        {
            output = current + "\n";
            return true;
        }

        var target = args[2];
        // Git can append to an existing HEAD reflog even when automatic creation is disabled.
        if ((File.GetAttributes(headPath) & FileAttributes.ReadOnly) != 0 ||
            config.GetValueOrDefault("core.logallrefupdates") != "false" || HasCommitInProgress(writer.GitDirectory) ||
            !SafeFileLocation(writer.GitDirectory, "logs/HEAD") ||
            GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(writer.GitDirectory, "logs", "HEAD")) ||
            !TryReadBranch(writer, target, out var tip) || tip is null) return false;
        ReadParents(writer, tip);
        action = () => writer.WriteHead(target[BranchPrefix.Length..]);
        return true;
    }

    private static bool TryReadBranch(FixtureRepositoryWriter writer, string reference, out string? id)
    {
        id = null;
        if (!reference.StartsWith(BranchPrefix, StringComparison.Ordinal) ||
            !FixtureRepositoryWriter.SafeFixturePath(reference[BranchPrefix.Length..]) ||
            !SafeFileLocation(writer.CommonDirectory, reference) ||
            !GitRevisionReader.TryProbeLooseRef(writer.CommonDirectory, reference, out var exists, out var path)) return false;
        if (!exists) return true;
        id = writer.ReadRef(reference);
        return id is not null && File.ReadAllText(path, Encoding.ASCII) == id + "\n";
    }
}
