using System.Collections.Immutable;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Outcome = Mcg.AgentOrchestrator.App.Orchestration.SoloRepairIntegrationOnlyMemo.Outcome;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairOperatorResolutionCarryForward
{
    internal enum Decision { NotApplicable, Decline, Recheck, Carry }

    internal static bool IsMainMove(SoloRepairFinding finding, string? candidate, string? main) =>
        FindMove(finding, candidate, main) == Decision.Recheck;

    internal static Decision Decide(SoloRepairFinding finding, string candidate, string main,
        IReadOnlyDictionary<string, IReadOnlyList<string>> testSources, IReadOnlyList<string>? changedPaths)
    {
        var move = FindMove(finding, candidate, main);
        return move == Decision.Recheck ? DecideMainMove(finding, testSources, changedPaths) : move;
    }

    // Both callers establish candidate eligibility before consulting the main diff.
    internal static Decision DecideMainMove(SoloRepairFinding finding,
        IReadOnlyDictionary<string, IReadOnlyList<string>> testSources, IReadOnlyList<string>? changedPaths)
    {
        if (changedPaths is null) return Decision.Recheck;

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity);
        var separator = selector.LastIndexOf('.');
        if (separator <= 0 || !testSources.TryGetValue(selector[..separator], out var files) ||
            files.Count == 0 || files.Any(string.IsNullOrWhiteSpace))
            return Decision.Recheck;

        var changed = changedPaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Any(path => changed.Contains(NormalizePath(path))) ? Decision.Recheck : Decision.Carry;
    }

    private static Decision FindMove(SoloRepairFinding finding, string? candidate, string? main)
    {
        if (finding is not { OperatorAttributionPair: { } source, Reason: null } || candidate is null || main is null)
            return Decision.NotApplicable;
        if (source.Candidate != candidate) return Decision.Decline;
        return source.Main == main ? Decision.NotApplicable : Decision.Recheck;
    }

    internal static bool IsIntegrationOnly(string directory, string source, string candidate, string main) =>
        IsIntegrationOnly(directory, source, candidate, main, GitCli.RunDirect);

    internal static bool IsIntegrationOnly(string directory, string source, string candidate, string main,
        Func<string, string[], GitCli.GitResult> runner)
    {
        if (source == candidate) return true;
        if (!GitRevisionReader.IsBranchObjectId(source) || !GitRevisionReader.IsBranchObjectId(candidate) ||
            !GitRevisionReader.IsBranchObjectId(main)) return false;

        try
        {
            var key = SoloRepairIntegrationOnlyMemo.Key.Create(directory, source, candidate, main);
            var memo = SoloRepairIntegrationOnlyMemo.Shared;
            if (memo.TryGet(key, out var definitive)) return definitive;

            var outcome = Evaluate(directory, source, candidate, main, runner);
            memo.Publish(key, outcome);
            return outcome == Outcome.IntegrationOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static Outcome Evaluate(string directory, string source, string candidate, string main,
        Func<string, string[], GitCli.GitResult> runner)
    {
        var common = EligibleCommonDirectory(directory, candidate.Length);
        var reader = common is not null && source.Length == 40 && candidate.Length == 40 && main.Length == 40
            ? new GitObjectStoreReader(common)
            : null;
        var ancestry = common is not null && main.Length == candidate.Length ? new MainAncestry(common, main, reader) : null;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var head = candidate;
        while (!head.Equals(source, StringComparison.OrdinalIgnoreCase))
        {
            if (!visited.Add(head)) return Outcome.NotIntegrationOnly;
            var (parents, listedTree) = ReadParents(directory, common, reader, head, runner);
            if (parents.IsDefault) return Outcome.Unknown;
            if (parents is not [var first, var second]) return Outcome.NotIntegrationOnly;

            if (ancestry?.ProvesAncestor(second) != true)
            {
                var answer = CommitPairReadMemo.Shared.IsAncestor(directory, second, main, runner);
                if (answer.UncacheableCommand is not null) return Outcome.Unknown;
                if (!answer.Value) return Outcome.NotIntegrationOnly;
            }

            var recordedTree = listedTree;
            if (recordedTree is null && !TryReadRecordedTree(directory, head, runner, out recordedTree))
                return Outcome.Unknown;

            var merge = runner(directory, ["merge-tree", "--write-tree", first, second]);
            if (!Completed(merge)) return Outcome.Unknown;
            var tree = merge.Output.Split(['\r', '\n'], 2)[0];
            if (!GitRevisionReader.IsBranchObjectId(tree)) return Outcome.Unknown;
            if (!tree.Equals(recordedTree, StringComparison.OrdinalIgnoreCase)) return Outcome.NotIntegrationOnly;
            head = first;
        }
        return Outcome.IntegrationOnly;
    }

    private static (ImmutableArray<string> Parents, string? Tree) ReadParents(string directory, string? common,
        GitObjectStoreReader? reader, string head, Func<string, string[], GitCli.GitResult> runner)
    {
        if (common is not null && LinearCommitPairReader.TryReadParents(common, head, out var parents))
        {
            if (parents.Length is 0 or 2) return (parents, null);
        }
        else if (reader is not null && TryReadCommit(reader, head, verifyTree: true, out parents, out var tree))
        {
            return (parents, tree);
        }

        // Git checks the parent objects before a non-merge is treated as a definitive negative.
        // Check the recorded root tree in the same launch. A %T field alone can name a missing tree.
        var listed = runner(directory, ["rev-list", "--parents", "-n", "1", "--format=%T",
            "--objects", "--filter=tree:1", "--no-object-names", head]);
        if (!Completed(listed)) return default;
        var fields = listed.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 4 || fields[0] != "commit" ||
            !fields[1].Equals(head, StringComparison.OrdinalIgnoreCase) ||
            fields[^2] != fields[^1] ||
            fields.Skip(1).Any(field => field.Length != head.Length || !GitRevisionReader.IsBranchObjectId(field)))
            return default;
        return (ImmutableArray.Create(fields, 2, fields.Length - 4), fields[^1]);
    }

    private static bool TryReadCommit(GitObjectStoreReader reader, string head, bool verifyTree,
        out ImmutableArray<string> parents, out string tree)
    {
        parents = default;
        tree = string.Empty;
        try
        {
            // Match LinearCommitPairReader's header rules for SHA-1 commits.
            ReadOnlySpan<byte> headers = reader.ReadCommit(head);
            if (!TryReadIdLine(ref headers, "tree "u8, out tree)) return false;
            var parsed = ImmutableArray.CreateBuilder<string>();
            while (headers.StartsWith("parent "u8))
            {
                if (!TryReadIdLine(ref headers, "parent "u8, out var parent)) return false;
                parsed.Add(parent);
            }

            var authorEnd = headers.IndexOf((byte)'\n');
            if (authorEnd < 0 || !headers.StartsWith("author "u8)) return false;
            headers = headers[(authorEnd + 1)..];
            if (!headers.StartsWith("committer "u8) || headers.IndexOf("\n\n"u8) < 0) return false;

            // Only integration steps need the recorded tree. Main history can have any parent count.
            if (verifyTree)
            {
                if (parsed.Count is not (0 or 2)) return false;
                reader.Read(tree, "tree");
            }
            parents = parsed.ToImmutable();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryReadIdLine(ref ReadOnlySpan<byte> headers, ReadOnlySpan<byte> prefix, out string id)
    {
        id = string.Empty;
        var end = prefix.Length + 40;
        if (headers.Length <= end || headers[end] != (byte)'\n' || !headers.StartsWith(prefix)) return false;
        var bytes = headers[prefix.Length..end];
        if (bytes.ContainsAnyExcept("0123456789abcdef"u8)) return false;
        id = Encoding.ASCII.GetString(bytes);
        headers = headers[(end + 1)..];
        return true;
    }

    private static bool TryReadRecordedTree(string directory, string head,
        Func<string, string[], GitCli.GitResult> runner, out string tree)
    {
        var revision = $"{head}^{{tree}}";
        if (GitRefFileResolver.TryResolve(directory, revision, out tree)) return true;
        var parsed = runner(directory, ["rev-parse", "--verify", revision]);
        if (!Completed(parsed)) return false;
        tree = parsed.Output.Trim();
        return tree.Length == head.Length && GitRevisionReader.IsBranchObjectId(tree);
    }

    private static bool Completed(GitCli.GitResult result) =>
        result is { ProcessStarted: true, Succeeded: true, DrainTimedOut: false } && !result.Output.Contains('\uFFFD');

    private static string? EligibleCommonDirectory(string directory, int objectIdLength)
    {
        // Match CommitPairReadMemo's treatment of inherited editor, pager and lock controls.
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            var canonical = OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;
            if (canonical.StartsWith("GIT_", StringComparison.Ordinal) &&
                canonical is not ("GIT_EDITOR" or "GIT_ASKPASS" or "GIT_PAGER" or "GIT_OPTIONAL_LOCKS"))
                environment[name] = (string)entry.Value!;
        }
        var common = GitRevisionReader.ResolveCommonDirectoryFromEnvironment(directory, environment);
        if (common is null) return null;
        try
        {
            if (GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "shallow")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "info", "grafts")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "refs", "replace")) ||
                GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "reftable")) ||
                GitRefStoreReader.IsPackedRefsLocked(common) ||
                !GitRefStoreReader.TryReadPackedRefs(common, out var packed) ||
                packed.Any(entry => entry.Name.StartsWith("refs/replace/", StringComparison.Ordinal)) ||
                !GitRevisionReader.HasConclusiveWorkTreeConfig(Path.Combine(common, "config"), out var length) ||
                length != objectIdLength)
                return null;

            return common;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class MainAncestry(string common, string main, GitObjectStoreReader? reader)
    {
        private readonly HashSet<string> _proven = new(StringComparer.OrdinalIgnoreCase);
        private readonly Stack<string> _pending = new([main]);
        private int _remaining = 4096;

        internal bool ProvesAncestor(string ancestor)
        {
            if (_proven.Contains(ancestor)) return true;
            while (_remaining > 0 && _pending.TryPop(out var head))
            {
                if (_proven.Contains(head)) continue;
                _remaining--;
                var read = reader is null
                    ? LinearCommitPairReader.TryReadParents(common, head, out var parents)
                    : TryReadCommit(reader, head, verifyTree: false, out parents, out _);
                if (!read)
                {
                    _pending.Clear();
                    return false;
                }
                _proven.Add(head);
                // Visit first-parent history first and keep the frontier for the next chain step.
                for (var index = parents.Length - 1; index >= 0; index--) _pending.Push(parents[index]);
                if (head.Equals(ancestor, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
