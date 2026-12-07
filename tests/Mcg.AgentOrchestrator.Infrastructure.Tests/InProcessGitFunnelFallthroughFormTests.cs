using Mcg.AgentOrchestrator.Infrastructure;
using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

public sealed class InProcessGitFunnelFallthroughFormTests
{
    private static readonly string[] MetadataFlags = ["--is-inside-work-tree", "--show-toplevel", "--git-dir"];

    public static TheoryData<string, string, string> Forms
    {
        get
        {
            var rows = new TheoryData<string, string, string>();
            foreach (var state in new[] { "clean", "dirty", "untracked" })
            {
                foreach (var version in new[] { "v1", "v2" })
                    foreach (var mode in new[] { "no", "normal", "all" })
                        rows.Add($"status --porcelain={version} --untracked-files={mode}", state, "status-porcelain-general");

                foreach (var first in MetadataFlags)
                {
                    rows.Add($"rev-parse {first}", state, "rev-parse-metadata");
                    foreach (var second in MetadataFlags.Where(flag => flag != first))
                    {
                        rows.Add($"rev-parse {first} {second}", state, "rev-parse-metadata");
                        var third = MetadataFlags.Single(flag => flag != first && flag != second);
                        rows.Add($"rev-parse {first} {second} {third}", state, "rev-parse-metadata");
                    }
                }

                var cleanTracked = state != "dirty";
                rows.Add("update-index --refresh", state, cleanTracked ? "update-index-refresh" : "repository-state");
                rows.Add("checkout topic", state, cleanTracked ? "checkout-existing" : "repository-state");
                rows.Add("checkout -b new topic", state, cleanTracked ? "checkout-new" : "repository-state");
                rows.Add("add -- seed.txt", state, "add-ignore-aware");
                rows.Add("add -f -- seed.txt", state, "add-ignore-aware");
                rows.Add("branch -M renamed", state, "branch-rename");
            }

            rows.Add("update-index --refresh", "timestamp-changed", "repository-state");
            rows.Add("checkout -b new HEAD", "clean", "checkout-new");
            rows.Add("branch -M topic", "clean", "branch-rename");
            rows.Add("branch -M main", "unborn", "branch-rename");
            rows.Add("add -- ignored.txt", "ignored", "repository-state");
            rows.Add("add -f -- ignored.txt", "ignored", "add-ignore-aware");
            rows.Add("checkout topic", "collision", "repository-state");
            rows.Add("config commit.gpgSign false", "clean", "config-set");
            rows.Add("config core.autocrlf false", "clean", "config-set");
            rows.Add("config core.hooksPath <hooks>", "clean", "config-set");
            rows.Add("rev-parse HEAD", "custom-hooks", "rev-parse");
            rows.Add("rev-parse main", "custom-hooks", "rev-parse");
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void FallthroughForm_MatchesRealGitOutputAndRepositoryState(string command, string state, string disposition)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var actual = Run(root, command, state, realOnly: false, checkRefusal: disposition == "repository-state");
            SharedTestSupport.RemoveTempDirectory(root);
            Directory.CreateDirectory(root);
            var expected = Run(root, command, state, realOnly: true);

            if (disposition == "repository-state")
            {
                Assert.Empty(actual.Served);
                var launch = Assert.Single(actual.Launched);
                Assert.Equal(disposition, launch.Reason);
                if (command == "update-index --refresh") Assert.Equal("update-index-refresh", launch.Shape);
                Assert.NotNull(actual.Result.ChildProcessId);
            }
            else
            {
                Assert.Equal(disposition, Assert.Single(actual.Served));
                Assert.Empty(actual.Launched);
                Assert.Null(actual.Result.ChildProcessId);
            }

            Assert.Empty(expected.Served);
            Assert.Equal("real-only", Assert.Single(expected.Launched).Reason);
            Assert.NotNull(expected.Result.ChildProcessId);
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.StandardOutput, actual.Result.StandardOutput);
            Assert.Equal(expected.Result.StandardError, actual.Result.StandardError);
            Assert.Equal(expected.Result.StandardOutputByteCount, actual.Result.StandardOutputByteCount);
            Assert.Equal(expected.Result.StandardErrorByteCount, actual.Result.StandardErrorByteCount);
            Assert.Equal(expected.State, actual.State);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("real-only", "config-set")]
    [InlineData("seam-or-hook", "config-set")]
    [InlineData("environment", "config-set")]
    [InlineData("unsupported-shape", null)]
    [InlineData("parse-refused", "checkout-new")]
    [InlineData("repository-state", "commit-message")]
    public void LaunchRecord_IdentifiesDeclineAndRecognizedShape(string reason, string? shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            SeedRepository(root);
            using var observation = InProcessGitFunnel.Observe(realOnly: reason == "real-only");
            string[] arguments = reason switch
            {
                "unsupported-shape" => ["log", "-1", "--format=%H"],
                "parse-refused" => ["checkout", "-b", "--invalid"],
                "repository-state" => ["commit", "-m", "Nothing staged"],
                _ => ["config", "user.name", "Changed Name"]
            };
            var result = InfrastructureTestSupport.RunGitProbe(root, arguments,
                reason == "environment" ? new Dictionary<string, string> { ["GIT_TRACE"] = "0" } : null,
                beforeOwnedCaptureRead: reason == "seam-or-hook" ? (_, _) => { } : null);

            Assert.Empty(observation.Served);
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(new InProcessGitFunnel.LaunchRecord(arguments[0], reason, shape),
                Assert.Single(observation.LaunchRecords));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void FixtureCensus_RoutesDirectGitOutsideFunnelFallbacks()
    {
        string[] arguments = ["rev-list", "--count", "HEAD"];
        var directResult = new GitCli.GitResult(0, "2\n", "");
        using var observation = InProcessGitFunnel.Observe();

        using (InProcessGitFunnel.PreserveCensusLaunches())
        {
            Assert.Equal(directResult,
                InfrastructureTestSupport.RunFixtureGit(AppContext.BaseDirectory, arguments, () => directResult));
            Assert.Empty(observation.LaunchRecords);
        }

        Assert.Equal(directResult,
            InfrastructureTestSupport.RunFixtureGit(AppContext.BaseDirectory, arguments, () => directResult));
        Assert.Equal(new InProcessGitFunnel.LaunchRecord("rev-list", "unsupported-shape", null),
            Assert.Single(observation.LaunchRecords));
        Assert.Empty(observation.Served);
    }

    [Fact]
    public void CommonFixtureSetup_ConfigCommitAndRefResolutionStayInProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var hooks = Directory.CreateDirectory(Path.Combine(root, "empty hooks")).FullName;
            using var observation = InProcessGitFunnel.Observe();
            RunFixture("init", "-q", "-b", "main", "--template=");
            RunFixture("config", "user.name", "Fixture User");
            RunFixture("config", "user.email", "fixture@example.com");
            RunFixture("config", "commit.gpgSign", "false");
            RunFixture("config", "core.autocrlf", "false");
            RunFixture("config", "core.hooksPath", hooks);
            File.WriteAllText(Path.Combine(root, "seed.txt"), "seed\n");
            RunFixture("add", "-A");
            RunFixture("commit", "-m", "Seed");
            var head = RunFixture("rev-parse", "HEAD");
            Assert.Matches("^[0-9a-f]{40}\n$", head);
            Assert.Equal(head, RunFixture("rev-parse", "main"));

            Assert.Empty(observation.LaunchRecords);
            Assert.Equal(new[] { "init", "config-set", "config-set", "config-set", "config-set", "config-set",
                "add-all", "commit-message", "rev-parse", "rev-parse" }, observation.Served);

            string RunFixture(params string[] arguments)
            {
                var result = InfrastructureTestSupport.RunFixtureGit(root, arguments);
                Assert.Equal(0, result.ExitCode);
                return result.Output;
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (GitProbeResult Result, string[] Served, InProcessGitFunnel.LaunchRecord[] Launched, string[] State)
        Run(string root, string command, string state, bool realOnly, bool checkRefusal = false)
    {
        var writer = state == "unborn" ? new FixtureRepositoryWriter(root) : SeedRepository(root);
        if (state == "unborn") writer.Initialize("master");
        if (state == "dirty") File.WriteAllText(Path.Combine(root, "seed.txt"), "dirty\n");
        if (state == "timestamp-changed")
        {
            var seed = Path.Combine(root, "seed.txt");
            File.SetLastWriteTimeUtc(seed, File.GetLastWriteTimeUtc(seed).AddMinutes(-1));
        }
        if (state == "untracked")
        {
            var untracked = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
            File.WriteAllText(Path.Combine(untracked, "one.txt"), "one\n");
            File.WriteAllText(Path.Combine(untracked, "two.txt"), "two\n");
        }
        if (state == "ignored")
        {
            File.WriteAllText(Path.Combine(root, ".gitignore"), "ignored.txt\n");
            File.WriteAllText(Path.Combine(root, "ignored.txt"), "ignored\n");
        }
        if (state == "collision")
            File.WriteAllText(Path.Combine(root, "topic.txt"), "untracked collision\n");

        var arguments = command.Split(' ');
        if (arguments.Contains("<hooks>"))
            arguments[^1] = Path.Combine(writer.GitDirectory, "hooks");
        if (state == "custom-hooks")
        {
            var hooks = Directory.CreateDirectory(Path.Combine(writer.GitDirectory, "empty hooks")).FullName;
            File.AppendAllText(Path.Combine(writer.GitDirectory, "config"),
                $"\n[core]\n\thooksPath = {hooks.Replace("\\", "\\\\")}\n");
        }

        using var observation = InProcessGitFunnel.Observe(realOnly);
        if (checkRefusal)
        {
            var before = ReadState(writer, raw: true);
            observation.Launching += () => Assert.Equal(before, ReadState(writer, raw: true));
        }
        // Suppress the standalone metadata fast path so singleton rows also exercise the funnel.
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments, IdentityDates);
        return (result, observation.Served, observation.LaunchRecords, ReadState(writer));
    }

    private static FixtureRepositoryWriter SeedRepository(string root)
    {
        var writer = new FixtureRepositoryWriter(root);
        writer.Initialize();
        File.AppendAllText(Path.Combine(writer.GitDirectory, "config"), "[user]\n\tname = Fixture User\n\temail = fixture@example.com\n");
        var identity = new FixtureRepositoryWriter.Identity("Fixture User", "fixture@example.com",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var head = writer.WriteSnapshot(new Dictionary<string, byte[]>
        {
            ["seed.txt"] = "seed\n"u8.ToArray(),
            ["retired/note.txt"] = "old\n"u8.ToArray()
        }, [], "Seed", identity);
        var topic = writer.WriteSnapshot(new Dictionary<string, byte[]>
        {
            ["seed.txt"] = "topic\n"u8.ToArray(),
            ["topic.txt"] = "new\n"u8.ToArray()
        }, [head], "Topic", identity);
        writer.SelectTip("main", head);
        writer.WriteRef("refs/heads/topic", topic);
        writer.AppendReflog("refs/heads/topic", null, topic, identity, "branch: Created from topic");
        writer.AppendReflog("HEAD", null, head, identity, "commit (initial): Seed");
        writer.AppendReflog("refs/heads/main", null, head, identity, "commit (initial): Seed");
        return writer;
    }

    private static string[] ReadState(FixtureRepositoryWriter writer, bool raw = false)
    {
        Assert.True(writer.TryReadIndex(out var index));
        var staged = index.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"index:{pair.Key}={pair.Value}");
        var files = Directory.EnumerateFiles(writer.Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(writer.Root, path).Replace('\\', '/'))
            .Where(path => raw || path != ".git/index")
            .Order(StringComparer.Ordinal)
            // The index comparison uses staged entries, and the loose object comparison uses IDs.
            .Select(path => !raw && path.StartsWith(".git/objects/", StringComparison.Ordinal)
                ? path : path + "=" + Convert.ToBase64String(File.ReadAllBytes(Path.Combine(writer.Root, path))));
        return staged.Concat(files).ToArray();
    }
}
