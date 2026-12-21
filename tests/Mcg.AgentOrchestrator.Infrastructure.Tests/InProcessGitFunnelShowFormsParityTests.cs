using System.Security.Cryptography;
using System.Text;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using static WorkerDispatchTestsSeededRepositoryFactory;
using SeedVariant = InProcessGitFunnelShowFormsSeedTemplate.Variant;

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

    [Fact]
    public void CopiedSeedVariants_MatchDirectRealGitSeed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var heads = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variant in Enum.GetValues<SeedVariant>())
            {
                var direct = Path.Combine(root, variant.ToString(), "direct");
                var copy = Path.Combine(root, variant.ToString(), "copy");
                BuildSeedDirectlyWithRealGit(direct, variant);
                InProcessGitFunnelShowFormsSeedTemplate.CopyTo(copy, variant);

                var head = CompareGitOutput("rev-parse", "--verify", "HEAD");
                Assert.True(heads.Add(head), $"Seed variant {variant} repeated an existing HEAD.");
                CompareGitOutput("fsck", "--strict");
                CompareGitOutput("ls-files", "--stage");
                CompareGitOutput("status", "--porcelain=v2", "--branch");
                CompareGitOutput("log", "-g", "--format=%H %gD %gn <%ge> %gs");
                // The ISO-like placeholders consistently print numeric offsets, including +0000 for UTC.
                var identity = CompareGitOutput("log", "-1", "--format=%an <%ae> %ai%n%cn <%ce> %ci");
                const string nameAndEmail = "Show Tests <show@example.com> ";
                var authorDate = variant == SeedVariant.ZeroDate
                    ? "2026-01-02 03:04:05 +0000" : "2026-01-01 03:04:05 +0100";
                var committerDate = variant == SeedVariant.ZeroDate
                    ? "2026-01-02 03:04:05 +0000" : "2026-01-02 03:04:05 +0230";
                Assert.Equal($"{nameAndEmail}{authorDate}\n{nameAndEmail}{committerDate}\n", identity);

                foreach (var path in new[] { ".git/config", ".git/logs/HEAD", ".git/logs/refs/heads/main" })
                {
                    Assert.Equal(File.ReadAllBytes(Path.Combine(direct, path)),
                        File.ReadAllBytes(Path.Combine(copy, path)));
                }

                var directHooks = Path.Combine(direct, ".git", "hooks");
                var copyHooks = Path.Combine(copy, ".git", "hooks");
                var hookEntries = Directory.GetFileSystemEntries(directHooks, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(directHooks, path)).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(hookEntries, Directory.GetFileSystemEntries(copyHooks, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(copyHooks, path)).Order(StringComparer.Ordinal));
                foreach (var entry in hookEntries)
                {
                    var directEntry = Path.Combine(directHooks, entry);
                    var copyEntry = Path.Combine(copyHooks, entry);
                    if (Directory.Exists(directEntry))
                        Assert.True(Directory.Exists(copyEntry));
                    else
                        Assert.Equal(File.ReadAllBytes(directEntry), File.ReadAllBytes(copyEntry));
                }

                string CompareGitOutput(params string[] args)
                {
                    var expected = Run(direct, args, realOnly: true);
                    var actual = Run(copy, args, realOnly: true);
                    AssertRealLaunch(expected, args[0], 0);
                    AssertRealLaunch(actual, args[0], 0);
                    Assert.False(expected.Result.StandardOutputTruncated || actual.Result.StandardOutputTruncated);
                    Assert.False(expected.Result.StandardErrorTruncated || actual.Result.StandardErrorTruncated);
                    Assert.Equal(expected.Result.StandardOutputByteCount, actual.Result.StandardOutputByteCount);
                    Assert.Equal(expected.Result.StandardErrorByteCount, actual.Result.StandardErrorByteCount);
                    Assert.Equal(expected.Result.StandardOutput, actual.Result.StandardOutput);
                    Assert.Equal(expected.Result.StandardError, actual.Result.StandardError);
                    return actual.Result.StandardOutput;
                }
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void CopiedSeedVariants_StayIsolatedWhenOneCopyIsDirtied()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            foreach (var variant in Enum.GetValues<SeedVariant>())
            {
                var first = Path.Combine(root, variant.ToString(), "first");
                var second = Path.Combine(root, variant.ToString(), "second");
                var original = InProcessGitFunnelShowFormsSeedTemplate.ReadFiles(variant);
                InProcessGitFunnelShowFormsSeedTemplate.CopyTo(first, variant);

                var head = RunReal(first, "rev-parse", "--verify", "HEAD");
                var tracked = Path.Combine(first, "tracked.txt");
                File.WriteAllText(tracked, "tracked\n");
                RunReal(first, "add", "tracked.txt");
                RunReal(first, "commit", "-m", "Track isolation file");
                File.WriteAllText(tracked, "modified\n");
                RunReal(first, "add", "tracked.txt");
                RunReal(first, "config", "user.name", "Isolated Show Tests");
                File.WriteAllText(Path.Combine(first, "extra.txt"), "untracked\n");

                Assert.NotEqual(head, RunReal(first, "rev-parse", "--verify", "HEAD"));
                Assert.Equal("tracked\n", RunReal(first, "show", "HEAD:tracked.txt"));
                Assert.Equal("modified\n", RunReal(first, "show", ":tracked.txt"));
                Assert.Equal("Isolated Show Tests\n", RunReal(first, "config", "--local", "--get", "user.name"));
                Assert.Contains("? extra.txt\n", RunReal(first, "status", "--porcelain=v2"), StringComparison.Ordinal);

                InProcessGitFunnelShowFormsSeedTemplate.CopyTo(second, variant);
                var templateAfterMutation = InProcessGitFunnelShowFormsSeedTemplate.ReadFiles(variant);
                var secondPaths = Directory.EnumerateFiles(second, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(second, path)).Order(StringComparer.Ordinal);
                Assert.Equal(original.Keys, secondPaths);
                Assert.Equal(original.Keys, templateAfterMutation.Keys);
                foreach (var (path, bytes) in original)
                {
                    Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(second, path)));
                    Assert.Equal(bytes, templateAfterMutation[path]);
                }
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void SeedForm_WarmTemplate_LaunchesNoSetupGitAndComparedOperationStillLaunches()
    {
        if (!OperatingSystem.IsWindows()) return;
        var variants = Enum.GetValues<SeedVariant>();
        foreach (var variant in variants)
        {
            InProcessGitFunnelShowFormsSeedTemplate.ReadFiles(variant);
            Assert.Equal(1, InProcessGitFunnelShowFormsSeedTemplate.BuildCount(variant));
        }

        // Exercise each distinct form from the theories with its independent real-git comparison.
        (string Form, int Exit)[] cases =
        [
            ("quiet-ref", 0), ("quiet-absent-ref", 1), ("ref", 0), ("absent-ref", 128),
            ("blob", 0), ("nested-blob", 0), ("linked-blob", 0), ("missing-path", 128),
            ("untracked-path", 128), ("date", 0), ("reordered-flags", 0), ("tree", 0),
            ("large-blob", 0), ("invalid-utf8", 0), ("zero-date", 0), ("unknown-revision", 128)
        ];
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            foreach (var (form, exit) in cases)
            {
                string checkout;
                string[] args;
                using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
                using (var observation = InProcessGitFunnel.Observe(realOnly: true))
                {
                    (checkout, args) = SeedForm(Path.Combine(root, form), form);
                    string[] expectedExtras = form switch
                    {
                        "linked-blob" => ["worktree"],
                        "date" => ["rev-parse"],
                        _ => []
                    };
                    Assert.DoesNotContain(observation.Launched, verb => verb is "init" or "config" or "add" or "commit");
                    Assert.Equal(expectedExtras, observation.Launched);
                    Assert.Equal(expectedExtras.Length, counter.Count);
                }

                AssertRealLaunch(Run(checkout, args, realOnly: true), args[0], exit);
            }

            // The caller's observation cannot see setup on the dedicated build thread.
            foreach (var variant in variants)
                Assert.Equal(1, InProcessGitFunnelShowFormsSeedTemplate.BuildCount(variant));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (string Checkout, string[] Args) SeedForm(string root, string form)
    {
        var main = Path.Combine(root, "main");
        InProcessGitFunnelShowFormsSeedTemplate.CopyTo(main, VariantFor(form));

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

    private static SeedVariant VariantFor(string form) => form switch
    {
        "large-blob" => SeedVariant.LargeBlob,
        "invalid-utf8" => SeedVariant.InvalidUtf8,
        "zero-date" => SeedVariant.ZeroDate,
        _ => SeedVariant.Default
    };

    private static void BuildSeedDirectlyWithRealGit(string root, SeedVariant variant)
    {
        Directory.CreateDirectory(root);
        RunReal(root, "init", "-b", "main");
        RunReal(root, "config", "user.name", "Show Tests");
        RunReal(root, "config", "user.email", "show@example.com");
        Directory.CreateDirectory(Path.Combine(root, "nested"));
        File.WriteAllText(Path.Combine(root, "nested", "child.txt"), "child\n");
        var blob = variant switch
        {
            SeedVariant.LargeBlob => Encoding.UTF8.GetBytes(new string('x', 4097)),
            SeedVariant.InvalidUtf8 => new byte[] { 0xff },
            _ => Encoding.UTF8.GetBytes(BlobText)
        };
        File.WriteAllBytes(Path.Combine(root, "seed.txt"), blob);
        RunReal(root, "add", "seed.txt", "nested/child.txt");
        if (variant == SeedVariant.ZeroDate)
            InProcessGitFunnelCensusShapeParityTests.RunReal(root, "commit", "-m", "Seed");
        else
            RunReal(root, "commit", "-m", "Seed");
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
