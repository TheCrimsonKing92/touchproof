using System.Security.Cryptography;
using System.Text;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

public sealed class InProcessGitFunnelMergeRevertFormsParityTests
{
    private static readonly IReadOnlyDictionary<string, string> CommandIdentity = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = "Fixture Author",
        ["GIT_AUTHOR_EMAIL"] = "author@example.com",
        ["GIT_AUTHOR_DATE"] = "2026-01-03T03:04:05-05:00",
        ["GIT_COMMITTER_NAME"] = "Fixture Committer",
        ["GIT_COMMITTER_EMAIL"] = "committer@example.com",
        ["GIT_COMMITTER_DATE"] = "2026-01-04T05:06:07+02:30"
    };

    [Theory]
    [InlineData("ff-only", "merge-fast-forward")]
    [InlineData("diffstat-fits", "merge-fast-forward")]
    [InlineData("no-edit-fast-forward", "merge-fast-forward")]
    [InlineData("no-ff-message", "merge-commit")]
    [InlineData("no-ff-no-edit", "merge-commit")]
    [InlineData("no-edit-merge", "merge-commit")]
    [InlineData("revert-head", "revert")]
    [InlineData("revert-commit-id", "revert")]
    [InlineData("revert-mainline", "revert")]
    public void ServedForm_MatchesRealGitWithoutLaunching(string form, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var actualRoot = Path.Combine(root, "served");
            var expectedRoot = Path.Combine(root, "real");
            var actualArgs = SeedForm(actualRoot, form);
            var expectedArgs = SeedForm(expectedRoot, form);
            Assert.Equal(expectedArgs, actualArgs);
            AssertSameState(expectedRoot, actualRoot);

            var actual = AssertServed(actualRoot, actualArgs, shape);
            var expected = RunRealForm(expectedRoot, expectedArgs);
            Assert.True(expected.Succeeded, expected.ToString());
            AssertSameResult(expected, actual);
            AssertSameState(expectedRoot, actualRoot);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("diffstat-overflow", "diffstat-fits", "merge-fast-forward")]
    [InlineData("overlapping-paths", "no-edit-merge", "merge-commit")]
    [InlineData("content-merge", "no-edit-merge", "merge-commit")]
    [InlineData("revert-content-changed", "revert-commit-id", "revert")]
    [InlineData("merge-in-progress", "ff-only", "merge-fast-forward")]
    [InlineData("unsupported-merge-option", "ff-only", "merge-fast-forward")]
    [InlineData("unsupported-revert-option", "revert-head", "revert")]
    public void RefusedForm_LaunchesRealGitWithoutPriorWrite(string form, string control, string controlShape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var controlRoot = Path.Combine(root, "eligible");
            AssertServed(controlRoot, SeedForm(controlRoot, control), controlShape);
            var actualRoot = Path.Combine(root, "fallthrough");
            var expectedRoot = Path.Combine(root, "real");
            var actualArgs = SeedForm(actualRoot, form);
            var expectedArgs = SeedForm(expectedRoot, form);
            Assert.Equal(expectedArgs, actualArgs);
            var before = SnapshotFiles(actualRoot);

            GitProbeResult actual;
            using (var observation = InProcessGitFunnel.Observe())
            {
                string[]? atLaunch = null;
                observation.Launching += () => atLaunch = SnapshotFiles(actualRoot);
                actual = RunGit(actualRoot, actualArgs);
                Assert.Equal(before, atLaunch);
                AssertLaunched(actual, observation, actualArgs[0]);
            }
            var expected = RunRealForm(expectedRoot, expectedArgs);
            AssertSameResult(expected, actual);
            AssertSameState(expectedRoot, actualRoot);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("ff-only", "merge-fast-forward")]
    [InlineData("revert-head", "revert")]
    public void ServedForm_LaunchesInBothMeasurementScopes(string form, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var controlRoot = Path.Combine(root, "outside");
            var countedRoot = Path.Combine(root, "counter");
            var measuredRoot = Path.Combine(root, "measurement");
            AssertServed(controlRoot, SeedForm(controlRoot, form), shape);
            var countedArgs = SeedForm(countedRoot, form);
            var measuredArgs = SeedForm(measuredRoot, form);

            using (var observation = InProcessGitFunnel.Observe())
            using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
            {
                var result = RunGit(countedRoot, countedArgs);
                Assert.True(result.Succeeded, result.ToString());
                AssertLaunched(result, observation, countedArgs[0]);
                Assert.Equal(1, counter.Count);
            }
            using (var observation = InProcessGitFunnel.Observe())
            using (var launches = new GitLaunches())
            {
                var result = RunGit(measuredRoot, measuredArgs);
                Assert.True(result.Succeeded, result.ToString());
                AssertLaunched(result, observation, measuredArgs[0]);
                Assert.Equal(new[] { measuredArgs[0] }, launches.Commands);
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static string[] SeedForm(string root, string form)
    {
        Seed(root);
        const string original = "start\n1\n2\n3\n4\n5\n6\n7\n8\n9\n10\nend\n";
        Write("seed.txt", original);
        Write("obsolete/sub/file.txt", "obsolete\n");
        Commit("Base files");

        RunReal(root, "switch", "-q", "-c", "feature");
        if (form is "overlapping-paths" or "content-merge")
            Write("seed.txt", original.Replace("start", "feature start", StringComparison.Ordinal));
        else if (form == "ff-only")
        {
            File.Delete(Path.Combine(root, "obsolete/sub/file.txt"));
            Write("seed.txt", original.Replace("end", "finish", StringComparison.Ordinal));
        }
        else if (form is "diffstat-fits" or "diffstat-overflow")
        {
            // 38 path columns + 2 count digits + 6 reserved columns leave 34 graph columns.
            var lines = form == "diffstat-fits" ? 34 : 35;
            Write(new string('a', 34) + ".txt", string.Concat(Enumerable.Repeat("line\n", lines)));
        }
        else
        {
            Write("a.txt", "first\n");
            Write("nested/longer.txt", "second\nthird\n");
        }
        Commit("Feature files");
        var tip = RunReal(root, "rev-parse", "HEAD").Trim();
        RunReal(root, "switch", "-q", "main");

        if (form is "no-edit-merge" or "overlapping-paths" or "content-merge")
        {
            RunReal(root, "switch", "-q", "-c", "integration");
            if (form == "no-edit-merge") Write("local.txt", "ours\n");
            else if (form == "overlapping-paths")
                Write("seed.txt", original.Replace("start", "local start", StringComparison.Ordinal));
            else Write("seed.txt", original.Replace("end", "local end", StringComparison.Ordinal));
            Commit("Local changes");
        }
        if (form is "revert-head" or "revert-commit-id" or "revert-content-changed" or "unsupported-revert-option")
            RunReal(root, "merge", "--ff-only", "feature");
        if (form == "revert-commit-id")
        {
            Write("local.txt", "kept\n");
            Commit("Keep local change");
        }
        if (form == "revert-content-changed")
        {
            Write("a.txt", "changed since feature\n");
            Commit("Edit feature content");
        }
        if (form == "revert-mainline")
            RunReal(root, "merge", "--no-ff", "-m", "Merge feature", tip);
        if (form == "merge-in-progress")
        {
            var pending = RunReal(root, "commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "Pending").Trim();
            RunReal(root, "merge", "--no-ff", "--no-commit", pending);
        }

        return form switch
        {
            "ff-only" or "diffstat-fits" or "diffstat-overflow" or "merge-in-progress" => ["merge", "--ff-only", "feature"],
            "no-edit-fast-forward" => ["merge", "--no-edit", "refs/heads/feature"],
            "no-ff-message" => ["merge", "--no-ff", "-m", "Merge feature files", tip],
            "no-ff-no-edit" => ["merge", "--no-ff", "--no-edit", "feature"],
            "no-edit-merge" or "overlapping-paths" or "content-merge" => ["merge", "--no-edit", tip],
            "revert-head" => ["revert", "--no-edit", "HEAD"],
            "revert-commit-id" or "revert-content-changed" => ["revert", "--no-edit", tip],
            "revert-mainline" => ["revert", "--no-edit", "-m", "1", "HEAD"],
            "unsupported-merge-option" => ["merge", "--squash", "feature"],
            "unsupported-revert-option" => ["revert", "--no-edit", "--no-commit", "HEAD"],
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        void Write(string path, string content)
        {
            var absolute = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, content);
        }

        void Commit(string subject)
        {
            RunReal(root, "add", "-A");
            RunReal(root, "commit", "-q", "-m", subject);
        }
    }

    private static GitProbeResult RunGit(string root, string[] args) =>
        InfrastructureTestSupport.RunGitProbe(root, args, CommandIdentity);

    private static GitProbeResult AssertServed(string root, string[] args, string shape)
    {
        using var observation = InProcessGitFunnel.Observe();
        var result = RunGit(root, args);
        Assert.True(result.Succeeded, result.ToString());
        Assert.Equal(new[] { shape }, observation.Served);
        Assert.Empty(observation.Launched);
        Assert.Null(result.ChildProcessId);
        return result;
    }

    private static GitProbeResult RunRealForm(string root, string[] args)
    {
        using var observation = InProcessGitFunnel.Observe(realOnly: true);
        var result = RunGit(root, args);
        AssertLaunched(result, observation, args[0]);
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
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        Assert.Equal(expected.Classification, actual.Classification);
        Assert.False(expected.StandardOutputTruncated || actual.StandardOutputTruncated);
        Assert.False(expected.StandardErrorTruncated || actual.StandardErrorTruncated);
        Assert.Equal(expected.StandardOutputByteCount, actual.StandardOutputByteCount);
        Assert.Equal(expected.StandardErrorByteCount, actual.StandardErrorByteCount);
        Assert.Equal(Encoding.UTF8.GetBytes(expected.StandardOutput), Encoding.UTF8.GetBytes(actual.StandardOutput));
        Assert.Equal(Encoding.UTF8.GetBytes(expected.StandardError), Encoding.UTF8.GetBytes(actual.StandardError));
    }

    private static void AssertSameState(string expected, string actual)
    {
        Assert.Equal(WorktreeFiles(expected), WorktreeFiles(actual));
        foreach (var name in new[] { "HEAD", "ORIG_HEAD", "AUTO_MERGE", "MERGE_HEAD", "MERGE_MSG",
                     "MERGE_MODE", "REVERT_HEAD", "SQUASH_MSG", "COMMIT_EDITMSG" })
            Assert.Equal(ReadMetadata(expected, name), ReadMetadata(actual, name));
        Assert.Equal(SnapshotFiles(Path.Combine(expected, ".git", "logs")),
            SnapshotFiles(Path.Combine(actual, ".git", "logs")));
        Assert.Equal(RunReal(expected, "for-each-ref"), RunReal(actual, "for-each-ref"));
        Assert.Equal(ReachableObjects(expected), ReachableObjects(actual));
        // Compare staged paths, modes and object IDs independently of the index stat cache and cache-tree extension.
        Assert.Equal(RunReal(expected, "ls-files", "--stage"), RunReal(actual, "ls-files", "--stage"));
        Assert.Equal(RunReal(expected, "status", "--porcelain"), RunReal(actual, "status", "--porcelain"));
    }

    private static byte[]? ReadMetadata(string root, string name)
    {
        var file = Path.Combine(root, ".git", name);
        return File.Exists(file) ? File.ReadAllBytes(file) : null;
    }

    private static string[] ReachableObjects(string root) =>
        RunReal(root, "rev-list", "--objects", "--no-object-names", "--all", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();

    private static string[] WorktreeFiles(string root) => SnapshotFiles(root,
        relative => !relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    private static string[] SnapshotFiles(string root, Func<string, bool>? include = null) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Where(relative => include is null || include(relative))
            .Order(StringComparer.Ordinal)
            .Select(relative => relative + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, relative)))))
            .ToArray();
}
