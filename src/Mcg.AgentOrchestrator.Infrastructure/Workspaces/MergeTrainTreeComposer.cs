using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record MergeTrainTreeComposition(string TreeRevision,
    IReadOnlyList<MergeTrainMemberBinding> Members, IReadOnlyList<MergeTrainEjection> Ejections);

internal static class MergeTrainTreeComposer
{
    // Null requests a full workspace replay. An empty surviving prefix still has a known tree.
    internal static MergeTrainTreeComposition? TryCompose(string executionDirectory, string observedMainRevision,
        IReadOnlyList<MergeTrainMemberBinding> members, string integrationBranch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionDirectory);
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count is < 2 or > 3 || members.Select(member => member.GoalId).Distinct().Count() != members.Count)
            throw new ArgumentException("A disposable merge train requires two or three distinct members.", nameof(members));

        var root = Path.GetFullPath(executionDirectory);
        var main = MergeTrainMemberBinding.NormalizeRevision(observedMainRevision, nameof(observedMainRevision));
        if (GoalWorktrees.ResolveRequiredRef(root, $"refs/heads/{integrationBranch}") != main)
            throw new InvalidOperationException("Merge train main revision is stale before materialization.");
        foreach (var member in members)
        {
            var live = GoalWorktrees.ResolveRequiredRef(root, $"refs/heads/{GoalWorktrees.BranchName(member.GoalId)}");
            if (live != member.BranchRevision || live != member.CandidateRevision)
                throw new InvalidOperationException($"Merge train member {member.GoalId.Value[..8]} is stale before materialization.");
        }

        var survivors = new List<MergeTrainMemberBinding>();
        var ejections = new List<MergeTrainEjection>();
        var head = main;
        var tree = GoalWorktrees.ResolveRequiredRef(root, $"{main}^{{tree}}");
        string? original = null;
        foreach (var member in members)
        {
            var candidate = member.CandidateRevision;
            var basis = CommitPairReadMemo.Shared.MergeBase(root, main, candidate);
            if (basis.UncacheableCommand is { Succeeded: false } || basis.Value.Length == 0)
            {
                ejections.Add(new(member.GoalId, MergeTrainEjectionReason.MaterializationFailure, [],
                    $"merge base unavailable: {basis.UncacheableCommand?.Error}"));
                continue;
            }

            var squash = MainIntegrationSquash.TryCreate(root, main, basis.Value, candidate, member.GoalId,
                args => GitCli.Run(root, args));
            // A single linear replay has exactly one parent, the merge base.
            if (squash is null && Required(GitCli.Run(root, "rev-list", "--parents", "-1", candidate)) != $"{candidate} {basis.Value}")
                return null;

            var replay = squash ?? candidate;
            var merge = GitCli.RunWithRawUtf8Output(root, "merge-tree", "--write-tree", "--name-only",
                "--no-messages", $"--merge-base={basis.Value}", head, replay);
            // Use Git's line-oriented quoting, as diff --name-only does in the workspace.
            var fields = merge.Output.ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!merge.ProcessStarted || merge.DrainTimedOut || !merge.Output.EndsWith('\n') ||
                fields.Length == 0 || !GoalWorktrees.IsFullObjectId(fields[0]))
                throw new InvalidOperationException($"Invalid train merge result: {merge.Error}");
            if (merge.ExitCode == 1 && fields.Length > 1)
            {
                ejections.Add(new(member.GoalId, MergeTrainEjectionReason.RebaseConflict,
                    fields.Skip(1).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    $"rebase conflict: {merge.Error}"));
                // The abort restores the replay before reset records it in ORIG_HEAD.
                original = replay;
                continue;
            }
            if (!merge.Succeeded || fields.Length != 1)
                throw new InvalidOperationException($"Train merge failed: {merge.Error}");

            original = replay;
            if (head == basis.Value)
            {
                // Rebase can fast-forward, including a deliberately empty first commit.
                tree = fields[0];
                head = replay;
            }
            else if (fields[0] != tree)
            {
                tree = fields[0];
                // Retain the first-parent chain and subjects for class growth evidence, without a ref.
                var message = GitCli.RunWithRawUtf8Output(root, "log", "-1", "--format=format:%B", replay);
                if (!message.Succeeded || message.DrainTimedOut)
                    throw new InvalidOperationException($"Cannot read train replay message: {message.Error}");
                head = WriteObject(root, message.Output,
                    [.. ConductorGitIdentity.ConductorArguments, "commit-tree", tree, "-p", head, "-F"]);
            }
            survivors.Add(member.WithRebasedHead(head));
        }

        return new(Retighten(root, main, head, original, tree), survivors.AsReadOnly(), ejections.AsReadOnly());
    }

    private static string Retighten(string root, string main, string head, string? original, string tree)
    {
        const string path = SourceSizeRatchet.SourcePath;
        var baseline = GitCli.Run(root, "show", $"{main}:{path}");
        if (!baseline.Succeeded || baseline.DrainTimedOut) return tree;
        using var objects = new GitObjectBatchSession(root);
        GitObjectBatchSession.TreeEntry? Lookup(string relative)
        {
            var parent = tree;
            GitObjectBatchSession.TreeEntry? entry = null;
            foreach (var component in relative.Split('/'))
            {
                var key = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(component));
                if (!objects.ReadTree(parent).TryGetValue(key, out entry)) return null;
                parent = entry.Id;
            }
            return entry is { IsTree: false } ? entry : null;
        }

        int? CountLines(string relative)
        {
            if (Lookup(relative) is not { } file) return null;
            using var reader = new StreamReader(new MemoryStream(objects.ReadBlob(file.Id)));
            var count = 0;
            while (reader.ReadLine() is not null) count++;
            return count;
        }

        if (Lookup(path) is not { } authority) return tree;
        string rewritten;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(objects.ReadBlob(authority.Id));
            rewritten = SourceSizeRatchetRetightener.RewriteContents(root, main, baseline.Output, text,
                CountLines, out var rows, new(head, original, objects));
            if (rows.Count == 0) return tree;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return tree;
        }

        var blobId = WriteObject(root, rewritten, ["hash-object", "-w", $"--path={path}"]);
        // Git owns the tree encoding and modes. Only these commands see the disposable index.
        var index = TemporaryPath();
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            Required(GitCli.RunWithEnvironment(root, environment, "read-tree", tree));
            Required(GitCli.RunWithEnvironment(root, environment, "update-index", "--cacheinfo",
                authority.Mode, blobId, path));
            return ObjectId(GitCli.RunWithEnvironment(root, environment, "write-tree"));
        }
        finally
        {
            File.Delete(index);
            File.Delete(index + ".lock");
        }
    }

    private static string TemporaryPath() =>
        Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("merge-train-tree"), Guid.NewGuid().ToString("N"));

    // Git process stdin can use the Windows console code page. Preserve the exact UTF-8 payload.
    private static string WriteObject(string root, string text, string[] arguments)
    {
        var file = TemporaryPath();
        try
        {
            File.WriteAllText(file, text, new UTF8Encoding(false, true));
            return ObjectId(GitCli.Run(root, [.. arguments, file]));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string ObjectId(GitCli.GitResult result)
    {
        var id = Required(result);
        return GoalWorktrees.IsFullObjectId(id) ? id : throw new InvalidOperationException("Invalid train object id.");
    }

    private static string Required(GitCli.GitResult result) =>
        result.Succeeded && !result.DrainTimedOut ? result.Output.Trim() :
            throw new InvalidOperationException($"Train object operation failed: {result.Error}");
}
