using System.Security.Cryptography;
using static WorkerDispatchTestsSeededRepositoryFactory;

// Parallel-safe: each case owns its repositories and uses an async-flow observation scope.
public sealed class InProcessGitFunnelRankedRemainderParityTests
{
    private static readonly DateTime TrackedTime = new(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<string, string> CommandIdentity = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = "Fixture Author",
        ["GIT_AUTHOR_EMAIL"] = "author@example.com",
        ["GIT_AUTHOR_DATE"] = "2026-01-03T03:04:05+00:00",
        ["GIT_COMMITTER_NAME"] = "Fixture Committer",
        ["GIT_COMMITTER_EMAIL"] = "committer@example.com",
        ["GIT_COMMITTER_DATE"] = "2026-01-03T03:04:05+00:00"
    };

    [Theory]
    [InlineData("ancestor", "merge-base-is-ancestor", 0)]
    [InlineData("same-commit", "merge-base-is-ancestor", 0)]
    [InlineData("not-ancestor", "merge-base-is-ancestor", 1)]
    [InlineData("best-base", "merge-base", 0)]
    [InlineData("split-base", "merge-base", 0)]
    [InlineData("no-base", "merge-base", 1)]
    [InlineData("count-diamond", "rev-list-count", 0)]
    [InlineData("count-branch", "rev-list-count", 0)]
    [InlineData("merge-parents", "rev-list-parents", 0)]
    [InlineData("root-parents", "rev-list-parents", 0)]
    [InlineData("refresh-current", "update-index-refresh", 0)]
    [InlineData("refresh-empty-stat", "update-index-refresh", 0)]
    [InlineData("refresh-cache-tree", "update-index-refresh", 0)]
    [InlineData("head-read", "symbolic-ref-head-read", 0)]
    [InlineData("head-set", "symbolic-ref-head-set", 0)]
    public void ServedForm_MatchesRealGitWithoutLaunching(string form, string shape, int exit)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithRepositories((servedRoot, realRoot) =>
        {
            var args = Seed(servedRoot, form);
            Assert.Equal(args, Seed(realRoot, form));
            var before = Snapshot(servedRoot);
            Assert.Equal(before, Snapshot(realRoot));
            var originalIndex = ReadIndex(servedRoot);
            var originalIndexTime = File.GetLastWriteTimeUtc(IndexPath(servedRoot));

            var served = AssertServed(servedRoot, args, shape);
            var real = RunReal(realRoot, args);
            Assert.Equal(exit, real.ExitCode);
            AssertSameResult(real, served);

            Assert.Equal(ReadIndex(realRoot), ReadIndex(servedRoot));
            if (form is "refresh-empty-stat" or "refresh-cache-tree")
                Assert.NotEqual(originalIndex, ReadIndex(realRoot));
            if (form == "refresh-current")
            {
                Assert.Equal(originalIndex, ReadIndex(realRoot));
                Assert.Equal(originalIndexTime, File.GetLastWriteTimeUtc(IndexPath(servedRoot)));
            }
            if (form == "head-set")
            {
                Assert.Equal("ref: refs/heads/left\n", File.ReadAllText(Path.Combine(servedRoot, ".git", "HEAD")));
                Assert.Equal(before.Where(entry => !entry.StartsWith(".git/HEAD=", StringComparison.Ordinal)),
                    Snapshot(servedRoot).Where(entry => !entry.StartsWith(".git/HEAD=", StringComparison.Ordinal)));
            }
            Assert.Equal(Snapshot(realRoot), Snapshot(servedRoot));
            Assert.Equal(ReadWithGit(realRoot), ReadWithGit(servedRoot));
        });
    }

    [Theory]
    [InlineData("merge-all", "split-base", "merge-base")]
    [InlineData("rev-list-max", "count-diamond", "rev-list-count")]
    [InlineData("really-refresh", "refresh-empty-stat", "update-index-refresh")]
    [InlineData("head-short", "head-read", "symbolic-ref-head-read")]
    [InlineData("ambiguous-base", "best-base", "merge-base")]
    [InlineData("broken-loose-branch", "count-branch", "rev-list-count")]
    [InlineData("broken-head-target", "count-diamond", "rev-list-count")]
    [InlineData("refresh-dirty", "refresh-empty-stat", "update-index-refresh")]
    [InlineData("head-set-with-reflog", "head-set", "symbolic-ref-head-set")]
    public void RefusedForm_LaunchesRealGitWithoutPriorWrite(string form, string control, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithRepositories((servedRoot, realRoot) =>
        {
            var controlRoot = Path.Combine(Path.GetDirectoryName(servedRoot)!, "control");
            Assert.True(AssertServed(controlRoot, Seed(controlRoot, control), shape).Succeeded);
            var args = Seed(servedRoot, form);
            Assert.Equal(args, Seed(realRoot, form));
            var before = Snapshot(servedRoot);
            Assert.Equal(before, Snapshot(realRoot));

            GitProbeResult launched;
            using (var observation = InProcessGitFunnel.Observe())
            {
                string[]? atLaunch = null;
                observation.Launching += () => atLaunch = Snapshot(servedRoot);
                launched = RunGit(servedRoot, args);
                Assert.NotNull(atLaunch);
                Assert.Equal(before, atLaunch);
                AssertLaunched(launched, observation, args[0]);
            }
            AssertSameResult(RunReal(realRoot, args), launched);
            Assert.Equal(Snapshot(realRoot), Snapshot(servedRoot));
        });
    }

    [Theory]
    [InlineData("count-branch", "rev-list-count", "malformed-head", 128)]
    [InlineData("refresh-empty-stat", "update-index-refresh", "malformed-head", 128)]
    [InlineData("count-branch", "rev-list-count", "missing-refs", 128)]
    [InlineData("refresh-empty-stat", "update-index-refresh", "missing-objects", 128)]
    [InlineData("refresh-empty-stat", "update-index-refresh", "read-only-index", 0)]
    [InlineData("head-set", "symbolic-ref-head-set", "read-only-head", 0)]
    public void UnsafeRepositoryState_LaunchesGitBeforeWriting(string form, string shape, string condition, int exit)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithRepositories((servedRoot, realRoot) =>
        {
            var controlRoot = Path.Combine(Path.GetDirectoryName(servedRoot)!, "control");
            var args = Prepare(controlRoot, applyCondition: false);
            Assert.True(AssertServed(controlRoot, args, shape).Succeeded);
            Assert.Equal(args, Prepare(servedRoot, applyCondition: true));
            Assert.Equal(args, Prepare(realRoot, applyCondition: true));
            var before = Capture(servedRoot);
            Assert.Equal(before, Capture(realRoot));

            GitProbeResult launched;
            using (var observation = InProcessGitFunnel.Observe())
            {
                string[]? atLaunch = null;
                observation.Launching += () => atLaunch = Capture(servedRoot);
                launched = RunGit(servedRoot, args);
                AssertLaunched(launched, observation, args[0]);
                Assert.Equal(before, atLaunch);
            }

            var real = RunReal(realRoot, args);
            Assert.Equal(exit, real.ExitCode);
            AssertSameResult(real, launched);
            var after = Capture(realRoot);
            Assert.Equal(after, Capture(servedRoot));
            if (exit == 0) Assert.False(before.SequenceEqual(after));
            else Assert.Equal(before, after);
        });

        string[] Prepare(string root, bool applyCondition)
        {
            var args = Seed(root, form);
            var git = Path.Combine(root, ".git");
            var head = Path.Combine(git, "HEAD");
            if (args[0] == "rev-list")
            {
                var tip = File.ReadAllText(Path.Combine(git, "refs", "heads", "left")).TrimEnd('\n');
                File.WriteAllText(head, tip + "\n");
                args = ["rev-list", "--count", tip];
            }

            if (!applyCondition) return args;
            switch (condition)
            {
                case "malformed-head": File.WriteAllText(head, "not-a-head\n"); break;
                case "missing-refs": Directory.Move(Path.Combine(git, "refs"), Path.Combine(git, "refs-backup")); break;
                case "missing-objects": Directory.Move(Path.Combine(git, "objects"), Path.Combine(git, "objects-backup")); break;
                case "read-only-index": MarkReadOnly(IndexPath(root)); break;
                case "read-only-head": MarkReadOnly(head); break;
                default: throw new ArgumentOutOfRangeException(nameof(condition));
            }
            return args;
        }

        static void MarkReadOnly(string path) => File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);

        static string[] Capture(string root) =>
        [
            .. Snapshot(root),
            $"HEAD attributes={File.GetAttributes(Path.Combine(root, ".git", "HEAD"))}",
            $"index attributes={File.GetAttributes(IndexPath(root))}",
            $"refs exists={Directory.Exists(Path.Combine(root, ".git", "refs"))}",
            $"objects exists={Directory.Exists(Path.Combine(root, ".git", "objects"))}"
        ];
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RevList_UppercaseObjectId_MatchesGit(bool showParents, bool collidingBranch)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithRepositories((servedRoot, realRoot) =>
        {
            var id = SeedRevision(servedRoot);
            Assert.Equal(id, SeedRevision(realRoot));
            var revision = id.ToUpperInvariant();
            Assert.NotEqual(id, revision);
            string[] args = showParents ? ["rev-list", "--parents", "-1", revision] : ["rev-list", "--count", revision];
            var before = Snapshot(servedRoot);
            Assert.Equal(before, Snapshot(realRoot));

            var real = RunReal(realRoot, args);
            Assert.Equal(0, real.ExitCode);
            Assert.Equal(showParents ? id + "\n" : "1\n", real.StandardOutput);
            Assert.Equal(collidingBranch, real.StandardError.Length > 0);
            GitProbeResult actual;
            if (collidingBranch)
            {
                using var observation = InProcessGitFunnel.Observe();
                string[]? atLaunch = null;
                observation.Launching += () => atLaunch = Snapshot(servedRoot);
                actual = RunGit(servedRoot, args);
                AssertLaunched(actual, observation, args[0]);
                Assert.Equal(before, atLaunch);
            }
            else
            {
                actual = AssertServed(servedRoot, args, showParents ? "rev-list-parents" : "rev-list-count");
            }

            AssertSameResult(real, actual);
            Assert.Equal(before, Snapshot(servedRoot));
            Assert.Equal(Snapshot(realRoot), Snapshot(servedRoot));
            Assert.Equal(ReadWithGit(realRoot), ReadWithGit(servedRoot));
        });

        string SeedRevision(string root)
        {
            var id = Seed(root, "root-parents")[^1];
            if (collidingBranch)
            {
                var writer = new FixtureRepositoryWriter(root);
                var branchId = writer.ReadRef("refs/heads/left");
                Assert.NotNull(branchId);
                writer.WriteRef("refs/heads/" + id.ToUpperInvariant(), branchId);
            }
            return id;
        }
    }

    private static string[] Seed(string root, string form)
    {
        var writer = new FixtureRepositoryWriter(root);
        writer.Initialize();
        var identity = new FixtureRepositoryWriter.Identity("Fixture Author", "author@example.com", new DateTimeOffset(TrackedTime));
        var files = new Dictionary<string, string>
        {
            ["a.txt"] = writer.WriteBlob("a\n"u8.ToArray()),
            ["z.txt"] = writer.WriteBlob("z\n"u8.ToArray())
        };
        var tree = writer.WriteTree(files);
        string Commit(string subject, params string[] parents) => writer.WriteCommit(tree, parents, subject, identity, identity);
        var first = Commit("root");
        var left = Commit("left", first);
        var right = Commit("right", first);
        var merge = Commit("merge", left, right);
        var crossed = Commit("crossed", right, left);
        var unrelated = Commit("unrelated");
        writer.SelectTip("main", merge);
        writer.WriteRef("refs/heads/left", left);
        writer.WriteRef("refs/heads/right", right);
        foreach (var name in files.Keys)
        {
            var path = Path.Combine(root, name);
            File.SetCreationTimeUtc(path, TrackedTime.AddTicks(1234567));
            File.SetLastWriteTimeUtc(path, TrackedTime.AddTicks(2345678));
        }

        var staleStat = form is "refresh-empty-stat" or "really-refresh" or "refresh-dirty";
        writer.WriteIndex(files, staleStat ? new Dictionary<string, byte[]> { ["z.txt"] = "z\n"u8.ToArray() } : null);
        if (form == "refresh-cache-tree")
        {
            Assert.Equal(tree + "\n", ReadGit(root, "write-tree"));
            File.SetLastWriteTimeUtc(Path.Combine(root, "a.txt"), TrackedTime.AddSeconds(10).AddTicks(3456789));
        }
        File.SetLastWriteTimeUtc(IndexPath(root), TrackedTime.AddDays(1));
        if (form == "refresh-dirty")
        {
            var dirty = Path.Combine(root, "z.txt");
            File.WriteAllText(dirty, "changed\n");
            File.SetLastWriteTimeUtc(dirty, TrackedTime.AddMinutes(1));
        }
        if (form is "head-set" or "head-set-with-reflog")
        {
            var config = Path.Combine(writer.GitDirectory, "config");
            File.WriteAllText(config, File.ReadAllText(config).Replace("logallrefupdates = true", "logallrefupdates = false"));
        }
        if (form == "head-set-with-reflog") writer.AppendReflog("HEAD", first, merge, identity, "seed log");
        if (form == "broken-loose-branch")
            File.WriteAllText(Path.Combine(writer.CommonDirectory, "refs/heads/left"), " " + left + "\n");
        if (form == "broken-head-target")
            File.WriteAllText(Path.Combine(writer.CommonDirectory, "refs/heads/main"), " " + merge + "\n");

        return form switch
        {
            "ancestor" => ["merge-base", "--is-ancestor", left, "HEAD"],
            "same-commit" => ["merge-base", "--is-ancestor", "HEAD", "HEAD"],
            "not-ancestor" => ["merge-base", "--is-ancestor", right, left],
            "best-base" => ["merge-base", "left", "HEAD"],
            "split-base" => ["merge-base", "left", "refs/heads/right"],
            "no-base" => ["merge-base", left, unrelated],
            "count-diamond" => ["rev-list", "--count", "HEAD"],
            "count-branch" or "broken-loose-branch" => ["rev-list", "--count", "left"],
            "broken-head-target" => ["rev-list", "--count", "HEAD"],
            "merge-parents" => ["rev-list", "--parents", "-1", "HEAD"],
            "root-parents" => ["rev-list", "--parents", "-1", first],
            "refresh-current" or "refresh-empty-stat" or "refresh-cache-tree" or "refresh-dirty" => ["update-index", "--refresh"],
            "head-read" => ["symbolic-ref", "HEAD"],
            "head-set" or "head-set-with-reflog" => ["symbolic-ref", "HEAD", "refs/heads/left"],
            "merge-all" => ["merge-base", "--all", left, right],
            "rev-list-max" => ["rev-list", "--max-count=2", "HEAD"],
            "really-refresh" => ["update-index", "--really-refresh"],
            "head-short" => ["symbolic-ref", "--short", "HEAD"],
            "ambiguous-base" => ["merge-base", "HEAD", crossed],
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, "Unknown parity case.")
        };
    }

    private static void WithRepositories(Action<string, string> run)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try { run(Path.Combine(root, "served"), Path.Combine(root, "real")); }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static string IndexPath(string root) => Path.Combine(root, ".git", "index");

    private static byte[] ReadIndex(string root) => File.ReadAllBytes(IndexPath(root));

    private static string[] Snapshot(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/') + "=" +
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))
        .Order(StringComparer.Ordinal).ToArray();

    private static string[] ReadWithGit(string root) =>
    [
        ReadGit(root, "symbolic-ref", "HEAD"),
        ReadGit(root, "rev-parse", "--verify", "HEAD"),
        ReadGit(root, "for-each-ref"),
        ReadGit(root, "cat-file", "--batch-all-objects", "--batch-check"),
        ReadGit(root, "ls-files", "--stage")
    ];

    private static string ReadGit(string root, params string[] args)
    {
        var result = RunReal(root, args);
        Assert.True(result.Succeeded, result.ToString());
        return result.StandardOutput;
    }

    private static GitProbeResult RunGit(string root, string[] args) =>
        InfrastructureTestSupport.RunGitProbe(root, args, CommandIdentity);

    private static GitProbeResult RunReal(string root, string[] args)
    {
        using var observation = InProcessGitFunnel.Observe(realOnly: true);
        var result = RunGit(root, args);
        AssertLaunched(result, observation, args[0]);
        return result;
    }

    private static GitProbeResult AssertServed(string root, string[] args, string shape)
    {
        using var observation = InProcessGitFunnel.Observe();
        var result = RunGit(root, args);
        Assert.Equal(new[] { shape }, observation.Served);
        Assert.Empty(observation.Launched);
        Assert.Null(result.ChildProcessId);
        return result;
    }

    private static void AssertLaunched(GitProbeResult result, InProcessGitFunnel.Scope observation, string command)
    {
        Assert.NotNull(result.ChildProcessId);
        Assert.Empty(observation.Served);
        Assert.Equal(new[] { command }, observation.Launched);
    }

    private static void AssertSameResult(GitProbeResult expected, GitProbeResult actual)
    {
        Assert.False(expected.StandardOutputTruncated || actual.StandardOutputTruncated);
        Assert.False(expected.StandardErrorTruncated || actual.StandardErrorTruncated);
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        Assert.Equal(expected.StandardOutput, actual.StandardOutput);
        Assert.Equal(expected.StandardError, actual.StandardError);
    }
}
