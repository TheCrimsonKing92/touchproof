using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe. Each fixture uses its own temporary repository and runner log.
public sealed class SoloRepairIntegrationOnlyParityTests
{
    [Fact]
    public void LooseChain_MatchesReferenceAndLaunchesOnlyMergeTreeUntilCached()
    {
        using var repo = new Repository();
        List<string> launches = [];
        GitCli.GitResult Run(string directory, string[] args)
        {
            launches.Add(args[0]);
            return RunGit(directory, args);
        }

        var expected = ReferenceWalk(repo, Run);
        Assert.True(expected);
        Assert.Equal(Enumerable.Repeat(new[] { "rev-list", "merge-base", "merge-tree" }, Repository.Steps)
            .SelectMany(step => step), launches);

        launches.Clear();
        Assert.Equal(expected, Walk(repo, Run));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps), launches);

        launches.Clear();
        Assert.True(Walk(repo, Run));
        Assert.Empty(launches);
    }

    [Fact]
    public void AlteredMerge_MatchesReferenceAndCachesDefinitiveFalse()
    {
        using var repo = new Repository();
        repo.AlterRecordedTree();
        var successfulReferenceMerge = false;
        var expected = ReferenceWalk(repo, (directory, args) =>
        {
            var result = RunGit(directory, args);
            if (args[0] == "merge-tree") successfulReferenceMerge = result.Succeeded;
            return result;
        });
        Assert.True(successfulReferenceMerge);
        Assert.False(expected);

        List<string> launches = [];
        GitCli.GitResult Run(string directory, string[] args)
        {
            launches.Add(args[0]);
            return RunGit(directory, args);
        }

        Assert.Equal(expected, Walk(repo, Run));
        Assert.Equal(new[] { "merge-tree" }, launches);
        launches.Clear();
        Assert.False(Walk(repo, Run));
        Assert.Empty(launches);
    }

    [Fact]
    public void MissingParent_MatchesReferenceAndCanRetry()
    {
        using var repo = new Repository();
        var parent = repo.Git("rev-parse", "HEAD^1");
        var path = repo.LooseObjectPath(parent);
        var contents = File.ReadAllBytes(path);
        File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        File.Delete(path);
        Assert.False(File.Exists(path));

        var expected = ReferenceWalk(repo, RunGit);
        Assert.False(expected);

        List<string> launches = [];
        GitCli.GitResult Run(string directory, string[] args)
        {
            launches.Add(args[0]);
            return RunGit(directory, args);
        }

        Assert.Equal(expected, Walk(repo, Run));
        Assert.NotEmpty(launches);
        File.WriteAllBytes(path, contents);
        launches.Clear();
        Assert.True(Walk(repo, Run));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps), launches);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("drain")]
    [InlineData("io")]
    [InlineData("not started")]
    [InlineData("access")]
    public void IncompleteMerge_RetriesBeforeCaching(string failure)
    {
        using var repo = new Repository();
        var tree = repo.Git("rev-parse", "HEAD^{tree}");
        List<string> launches = [];
        GitCli.GitResult Run(string directory, string[] args)
        {
            launches.Add(args[0]);
            if (args[0] != "merge-tree" || launches.Count > 1) return RunGit(directory, args);
            return failure switch
            {
                "exit" => new(128, tree, "injected git failure"),
                "drain" => new(0, tree, "", DrainTimedOut: true),
                "io" => throw new IOException("injected read failure"),
                "not started" => new(0, tree, "", ProcessStarted: false),
                "access" => throw new UnauthorizedAccessException("injected access failure"),
                _ => throw new ArgumentOutOfRangeException(nameof(failure)),
            };
        }

        Assert.False(Walk(repo, Run));
        Assert.Equal(new[] { "merge-tree" }, launches);
        Assert.True(Walk(repo, Run));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps + 1), launches);
        Assert.True(Walk(repo, Run));
        Assert.Equal(Repository.Steps + 1, launches.Count);
    }

    [Fact]
    public void MissingRecordedTree_DeclinesBeforeMergeTreeAndCanRetry()
    {
        using var repo = new Repository();
        var path = repo.LooseObjectPath(repo.Git("rev-parse", "HEAD^{tree}"));
        var contents = File.ReadAllBytes(path);
        File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        File.Delete(path);
        Assert.False(File.Exists(path));
        Assert.False(ReferenceWalk(repo, RunGit));

        List<string> launches = [];
        GitCli.GitResult Run(string directory, string[] args)
        {
            launches.Add(args[0]);
            return RunGit(directory, args);
        }

        Assert.False(Walk(repo, Run));
        Assert.Equal(new[] { "rev-parse" }, launches);
        Assert.False(File.Exists(path));

        File.WriteAllBytes(path, contents);
        launches.Clear();
        Assert.True(Walk(repo, Run));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps), launches);
    }

    [Fact]
    public void PackedChain_MatchesReferenceAndLaunchesOnlyMergeTree()
    {
        using var repo = new Repository();
        repo.Pack();
        var expected = ReferenceWalk(repo, RunGit);
        Assert.True(expected);

        Assert.Equal(expected, Walk(repo, repo.CountLaunch));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps), repo.Launches);
        repo.Launches.Clear();
        Assert.True(Walk(repo, repo.CountLaunch));
        Assert.Empty(repo.Launches);
    }

    [Fact]
    public void PackedAlteredMerge_MatchesReferenceAndCachesDefinitiveFalse()
    {
        using var repo = new Repository();
        repo.AlterRecordedTree();
        repo.Pack();
        var successfulReferenceMerge = false;
        var expected = ReferenceWalk(repo, (directory, args) =>
        {
            var result = RunGit(directory, args);
            if (args[0] == "merge-tree") successfulReferenceMerge = result.Succeeded;
            return result;
        });
        Assert.True(successfulReferenceMerge);
        Assert.False(expected);

        Assert.Equal(expected, Walk(repo, repo.CountLaunch));
        Assert.Equal(new[] { "merge-tree" }, repo.Launches);
        repo.Launches.Clear();
        Assert.False(Walk(repo, repo.CountLaunch));
        Assert.Empty(repo.Launches);
    }

    [Fact]
    public void PackedMissingPack_FallsBackToGitAndCanRetry()
    {
        using var repo = new Repository();
        repo.Pack();
        var backup = Directory.CreateDirectory(Path.Combine(repo.Root, "saved-pack"));
        var files = Directory.GetFiles(repo.PackDirectory);
        Assert.Contains(files, path => path.EndsWith(".idx", StringComparison.Ordinal));
        try
        {
            foreach (var path in files)
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Move(path, Path.Combine(backup.FullName, Path.GetFileName(path)));
            }
            Assert.Empty(Directory.GetFiles(repo.PackDirectory));
            Assert.False(File.Exists(repo.LooseObjectPath(repo.Candidate)));
            var expected = ReferenceWalk(repo, RunGit);
            Assert.False(expected);
            Assert.Equal(expected, Walk(repo, repo.CountLaunch));
            Assert.Contains("rev-list", repo.Launches);
        }
        finally
        {
            foreach (var file in backup.GetFiles())
                File.Move(file.FullName, Path.Combine(repo.PackDirectory, file.Name));
        }

        repo.Launches.Clear();
        Assert.True(Walk(repo, repo.CountLaunch));
        Assert.Equal(Enumerable.Repeat("merge-tree", Repository.Steps), repo.Launches);
    }

    [Fact]
    public void PackedShallow_DeclinesInProcessReadAndRunsRevListPerStep()
    {
        using var repo = new Repository();
        repo.Pack();
        var root = repo.Git("rev-parse", $"{repo.Source}^");
        File.WriteAllText(Path.Combine(repo.Root, ".git", "shallow"), root + "\n");
        var expected = ReferenceWalk(repo, RunGit);
        Assert.True(expected);
        Assert.Equal(expected, Walk(repo, repo.CountLaunch));
        Assert.Equal(Repository.Steps, repo.Launches.Count(verb => verb == "rev-list"));
    }

    private static bool Walk(Repository repo, Func<string, string[], GitCli.GitResult> run) =>
        SoloRepairOperatorResolutionCarryForward.IsIntegrationOnly(repo.Root, repo.Source, repo.Candidate, repo.Main, run);

    private static bool ReferenceWalk(Repository repo, Func<string, string[], GitCli.GitResult> run)
    {
        var head = repo.Candidate;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (!head.Equals(repo.Source, StringComparison.OrdinalIgnoreCase))
        {
            if (!visited.Add(head)) return false;
            var listed = run(repo.Root, ["rev-list", "--parents", "-n", "1", head]);
            if (!listed.Succeeded || listed.DrainTimedOut) return false;
            var parents = listed.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parents.Length != 3 || !head.Equals(parents[0], StringComparison.OrdinalIgnoreCase) ||
                parents.Any(parent => !GitRevisionReader.IsBranchObjectId(parent))) return false;

            var ancestor = run(repo.Root, ["merge-base", "--is-ancestor", parents[2], repo.Main]);
            if (!ancestor.Succeeded || ancestor.DrainTimedOut ||
                !GitRevisionReader.Shared.TryResolve(repo.Root, $"{head}^{{tree}}", out var recordedTree))
                return false;

            var merge = run(repo.Root, ["merge-tree", "--write-tree", parents[1], parents[2]]);
            var tree = merge.Output.Split(['\r', '\n'], 2)[0];
            if (!merge.Succeeded || merge.DrainTimedOut || merge.Output.Contains('\uFFFD') ||
                !GitRevisionReader.IsBranchObjectId(tree) ||
                !recordedTree.Equals(tree, StringComparison.OrdinalIgnoreCase)) return false;
            head = parents[1];
        }
        return true;
    }

    private static GitCli.GitResult RunGit(string directory, string[] args)
    {
        // Every counted runner call must execute real Git, including commands the fixture funnel can answer.
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(directory, args);
        Assert.True(result is { ProcessStarted: true, ExitCode: not null, TimedOut: false, DrainTimedOut: false,
            DrainFailed: false, StandardOutputTruncated: false }, result.ToString());
        return new(result.ExitCode.GetValueOrDefault(-1), result.StandardOutput, result.StandardError);
    }

    private sealed class Repository : IDisposable
    {
        internal const int Steps = 3;
        internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();
        internal string Source { get; }
        internal string Candidate { get; private set; }
        internal string Main { get; }

        internal Repository()
        {
            try
            {
                Git("init", "--initial-branch=main", "--template=", "--object-format=sha1");
                Git("commit", "--allow-empty", "-m", "base");
                Git("switch", "-c", "candidate");
                Commit("candidate.txt");
                Source = Git("rev-parse", "HEAD");
                for (var step = 1; step <= Steps; step++)
                {
                    Git("switch", "main");
                    Commit($"main-{step}.txt");
                    Git("switch", "candidate");
                    Git("merge", "--no-ff", "--no-edit", "main");
                }
                Main = Git("rev-parse", "main");
                Candidate = Git("rev-parse", "HEAD");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string PackDirectory => Path.Combine(Root, ".git", "objects", "pack");
        internal List<string> Launches { get; } = [];

        internal GitCli.GitResult CountLaunch(string directory, string[] args)
        {
            Launches.Add(args[0]);
            return RunGit(directory, args);
        }

        internal void Pack()
        {
            Git("repack", "-ad");
            Git("prune-packed");
            Assert.False(File.Exists(LooseObjectPath(Candidate)));
            Assert.NotEmpty(Directory.GetFiles(PackDirectory, "*.pack"));
        }

        internal void AlterRecordedTree()
        {
            WriteAndAdd("extra.txt");
            Git("commit", "--amend", "--no-edit");
            Candidate = Git("rev-parse", "HEAD");
        }

        internal string LooseObjectPath(string id) => Path.Combine(Root, ".git", "objects", id[..2], id[2..]);

        internal string Git(params string[] args)
        {
            var result = RunGit(Root, ["-c", "user.name=Carry fixture", "-c", "user.email=carry@example.test",
                "-c", "commit.gpgSign=false", "-c", $"core.hooksPath={Path.Combine(Root, "no-hooks")}", .. args]);
            Assert.True(result is { Succeeded: true, ProcessStarted: true, DrainTimedOut: false }, result.Error);
            return result.Output.Trim();
        }

        private void Commit(string name)
        {
            WriteAndAdd(name);
            Git("commit", "-m", $"add {name}");
        }

        private void WriteAndAdd(string name)
        {
            File.WriteAllText(Path.Combine(Root, name), name + "\n");
            Git("add", "--", name);
        }

        public void Dispose() => TempRootJanitor.DeleteTree(Root);
    }
}
