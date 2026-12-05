using System.Security.Cryptography;
using System.Text;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

// Each case owns its repositories and sets dates only on its Git commands.
public sealed class InProcessGitFunnelShowFormsParityTests
{
    private const string BlobText = "seed é\r\nsecond line with no ending";
    private static readonly IReadOnlyDictionary<string, string> CommitDates = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_DATE"] = "2026-01-01T03:04:05+01:00",
        ["GIT_COMMITTER_DATE"] = "2026-01-02T03:04:05+02:30"
    };

    [Theory]
    [InlineData("quiet-ref", "show-ref-verify", 0)]
    [InlineData("quiet-absent-ref", "show-ref-verify", 1)]
    [InlineData("ref", "show-ref-verify", 0)]
    [InlineData("absent-ref", "show-ref-verify", 128)]
    [InlineData("blob", "show-blob", 0)]
    [InlineData("nested-blob", "show-blob", 0)]
    [InlineData("linked-blob", "show-blob", 0)]
    [InlineData("missing-path", "show-blob", 128)]
    [InlineData("untracked-path", "show-blob", 128)]
    [InlineData("date", "show-commit-date", 0)]
    public void ShowForm_MatchesRealGitWithoutLaunchingOrChangingState(string form, string shape, int exit)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (servedRoot, servedArgs) = SeedForm(Path.Combine(root, "served"), form);
            var (realRoot, realArgs) = SeedForm(Path.Combine(root, "real"), form);
            var servedBefore = ReadState(servedRoot);
            var realBefore = ReadState(realRoot);
            Assert.Equal(realBefore, servedBefore);

            var actual = Run(servedRoot, servedArgs, realOnly: false);
            Assert.Equal(new[] { shape }, actual.Served);
            Assert.Empty(actual.Launched);
            Assert.Null(actual.Result.ChildProcessId);

            var expected = Run(realRoot, realArgs, realOnly: true);
            AssertRealLaunch(expected, realArgs[0], exit);
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.Classification, actual.Result.Classification);
            Assert.Equal(expected.Result.StandardOutputByteCount, actual.Result.StandardOutputByteCount);
            Assert.Equal(expected.Result.StandardErrorByteCount, actual.Result.StandardErrorByteCount);
            Assert.False(expected.Result.StandardOutputTruncated || actual.Result.StandardOutputTruncated);
            Assert.False(expected.Result.StandardErrorTruncated || actual.Result.StandardErrorTruncated);
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Result.StandardOutput), Encoding.UTF8.GetBytes(actual.Result.StandardOutput));
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Result.StandardError), Encoding.UTF8.GetBytes(actual.Result.StandardError));

            var servedAfter = ReadState(servedRoot);
            var realAfter = ReadState(realRoot);
            Assert.Equal(servedBefore, servedAfter);
            Assert.Equal(realBefore, realAfter);
            Assert.Equal(realAfter, servedAfter);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("quiet-ref")]
    [InlineData("ref")]
    [InlineData("blob")]
    [InlineData("date")]
    public void ShowForm_LaunchesInBothMeasurementScopes(string form)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, args) = SeedForm(root, form);
            var before = ReadState(checkout);
            using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
            {
                AssertRealLaunch(Run(checkout, args, realOnly: false), args[0], 0);
                Assert.Equal(1, counter.Count);
            }
            using (var launches = new GitLaunches())
            {
                AssertRealLaunch(Run(checkout, args, realOnly: false), args[0], 0);
                Assert.Equal(new[] { args[0] }, launches.Commands);
            }
            Assert.Equal(before, ReadState(checkout));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("quiet-ref")]
    [InlineData("ref")]
    [InlineData("blob")]
    [InlineData("date")]
    public void ShowForm_LaunchesWhenPackedRefsExist(string form)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, args) = SeedForm(root, form);
            // Leave the requested branch loose so the mere presence of packed-refs is decisive.
            File.WriteAllText(Path.Combine(checkout, ".git", "packed-refs"), "# pack-refs with: sorted\n");
            AssertFallback(checkout, args, 0);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("quiet-ref", false)]
    [InlineData("ref", false)]
    [InlineData("blob", false)]
    [InlineData("date", false)]
    [InlineData("quiet-ref", true)]
    [InlineData("ref", true)]
    [InlineData("blob", true)]
    [InlineData("date", true)]
    public void ShowForm_LaunchesForAnnotatedTags(string form, bool addressObject)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, args) = SeedForm(root, form);
            RunReal(checkout, "tag", "-a", "tagged", "-m", "Annotated");
            var tagId = RunReal(checkout, "rev-parse", "refs/tags/tagged").TrimEnd('\n');
            if (args[0] == "show-ref")
            {
                if (addressObject)
                    new FixtureRepositoryWriter(checkout).WriteRef("refs/heads/tag-object", tagId);
                args[^1] = addressObject ? "refs/heads/tag-object" : "refs/tags/tagged";
            }
            else
            {
                var revision = addressObject ? tagId : "tagged";
                if (form == "blob") args[1] = revision + ":seed.txt";
                else args[3] = revision;
            }
            AssertFallback(checkout, args, 0);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("bare-ref", 0)]
    [InlineData("reordered-flags", 0)]
    [InlineData("tree", 0)]
    [InlineData("large-blob", 0)]
    [InlineData("invalid-utf8", 0)]
    [InlineData("zero-date", 0)]
    [InlineData("unknown-revision", 128)]
    public void UnsupportedShowForm_LaunchesRealGit(string form, int exit)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, args) = SeedForm(root, form);
            AssertFallback(checkout, args, exit);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (string Checkout, string[] Args) SeedForm(string root, string form)
    {
        var main = Path.Combine(root, "main");
        Directory.CreateDirectory(main);
        RunReal(main, "init", "-b", "main");
        RunReal(main, "config", "user.name", "Show Tests");
        RunReal(main, "config", "user.email", "show@example.com");
        Directory.CreateDirectory(Path.Combine(main, "nested"));
        File.WriteAllText(Path.Combine(main, "nested", "child.txt"), "child\n");
        var blob = form switch
        {
            "large-blob" => Encoding.UTF8.GetBytes(new string('x', 4097)),
            "invalid-utf8" => new byte[] { 0xff },
            _ => Encoding.UTF8.GetBytes(BlobText)
        };
        File.WriteAllBytes(Path.Combine(main, "seed.txt"), blob);
        RunReal(main, "add", "seed.txt", "nested/child.txt");
        if (form == "zero-date")
            InProcessGitFunnelCensusShapeParityTests.RunReal(main, "commit", "-m", "Seed");
        else
            RunReal(main, "commit", "-m", "Seed");

        if (form == "untracked-path")
            File.WriteAllText(Path.Combine(main, "untracked.txt"), "worktree only\n");
        if (form == "linked-blob")
        {
            var linked = Path.Combine(root, "linked");
            RunReal(main, "worktree", "add", "--detach", linked, "HEAD");
            return (linked, ["show", "HEAD:seed.txt"]);
        }

        string[] args = form switch
        {
            "quiet-ref" => ["show-ref", "--verify", "--quiet", "refs/heads/main"],
            "quiet-absent-ref" => ["show-ref", "--verify", "--quiet", "refs/heads/absent"],
            "ref" => ["show-ref", "--verify", "refs/heads/main"],
            "absent-ref" => ["show-ref", "--verify", "refs/heads/absent"],
            "nested-blob" => ["show", "main:nested/child.txt"],
            "missing-path" => ["show", "HEAD:missing.txt"],
            "untracked-path" => ["show", "HEAD:untracked.txt"],
            "date" => ["show", "-s", "--format=%cI", RunReal(main, "rev-parse", "HEAD").TrimEnd('\n'), "--"],
            "zero-date" => ["show", "-s", "--format=%cI", "HEAD", "--"],
            "bare-ref" => ["show-ref"],
            "reordered-flags" => ["show-ref", "--quiet", "--verify", "refs/heads/main"],
            "tree" => ["show", "HEAD:nested"],
            "unknown-revision" => ["show", "unknown:seed.txt"],
            "blob" or "large-blob" or "invalid-utf8" => ["show", "HEAD:seed.txt"],
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, "Unknown show form.")
        };
        return (main, args);
    }

    private static void AssertFallback(string checkout, string[] args, int exit)
    {
        var before = ReadState(checkout);
        Assert.False(InProcessGitFunnel.TryServe(checkout, args, CommitDates,
            () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
        Assert.Equal(before, ReadState(checkout));
        AssertRealLaunch(Run(checkout, args, realOnly: false), args[0], exit);
        Assert.Equal(before, ReadState(checkout));
    }

    private static void AssertRealLaunch((GitProbeResult Result, string[] Served, string[] Launched) run,
        string command, int exit)
    {
        Assert.Equal(exit, run.Result.ExitCode);
        Assert.NotNull(run.Result.ChildProcessId);
        Assert.Equal(new[] { command }, run.Launched);
        Assert.Empty(run.Served);
    }

    private static (GitProbeResult Result, string[] Served, string[] Launched)
        Run(string checkout, string[] args, bool realOnly)
    {
        using var observation = InProcessGitFunnel.Observe(realOnly);
        var result = InfrastructureTestSupport.RunGitProbe(checkout, args, CommitDates);
        return (result, observation.Served, observation.Launched);
    }

    private static string RunReal(string checkout, params string[] args)
    {
        var run = Run(checkout, args, realOnly: true);
        Assert.True(run.Result.Succeeded, run.Result.ToString());
        Assert.NotNull(run.Result.ChildProcessId);
        return run.Result.StandardOutput;
    }

    private static string[] ReadState(string checkout)
    {
        var writer = new FixtureRepositoryWriter(checkout);
        var common = writer.CommonDirectory;
        var files = Directory.EnumerateFiles(Path.Combine(common, "refs"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(common, "objects"), "*", SearchOption.AllDirectories));
        var packedRefs = Path.Combine(common, "packed-refs");
        if (File.Exists(packedRefs)) files = files.Append(packedRefs);
        return files.Append(Path.Combine(common, "HEAD"))
            .Concat(writer.IsLinkedWorktree ? [Path.Combine(writer.GitDirectory, "HEAD")] : Array.Empty<string>())
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(common, path) + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();
    }
}
