using Mcg.AgentOrchestrator.Infrastructure;
using static InProcessGitFunnelCensusShapeParityTests;
using static InProcessGitFunnelNextRankedFormsParityTests;

public sealed class InProcessGitFunnelNextRankedFormsFallbackTests
{
    public static TheoryData<string, string> Forms => RankedCases();

    [Theory]
    [MemberData(nameof(Forms))]
    public void NewShape_DeclinesBeforeWritingAndRealGitHandlesCall(string variant, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (repo, arguments) = Arrange(root, variant);
            switch (variant)
            {
                case "double-force":
                    RunReal(repo, "worktree", "lock", arguments[^1]);
                    break;
                case "config":
                    RunReal(repo, "config", "--unset", "user.name");
                    break;
                case "remote":
                    RunReal(repo, arguments);
                    break;
                case "tree":
                    RunReal(repo, "update-index", "--chmod=+x", "seed.txt");
                    RunReal(repo, "commit", "-m", "Executable tree entry");
                    break;
                case "stash":
                    File.WriteAllText(Path.Combine(repo, "seed.txt"), "stashed\n");
                    RunReal(repo, "stash", "push", "-m", "Fallback stash");
                    break;
                default:
                    RunReal(repo, "pack-refs", "--all");
                    break;
            }

            using var observation = InProcessGitFunnel.Observe();
            var before = SnapshotFiles(root);
            Assert.False(InProcessGitFunnel.TryServe(repo, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _, out var decline));
            Assert.Equal(InProcessGitFunnel.DeclineReason.RepositoryState, decline);
            Assert.Equal(before, SnapshotFiles(root));
            Assert.Empty(observation.Launched);
            Assert.Empty(observation.Served);

            var result = InfrastructureTestSupport.RunGitProbe(repo, arguments, IdentityDates);
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(variant switch { "config" => 1, "remote" => 3, _ => 0 }, result.ExitCode);
            var launch = Assert.Single(observation.LaunchRecords);
            Assert.Equal(arguments[0], launch.Command);
            Assert.Equal("repository-state", launch.Reason);
            Assert.Equal(shape, launch.Shape);
            Assert.Empty(observation.Served);
            if (variant == "double-force") Assert.False(Directory.Exists(arguments[^1]));
            if (variant == "remote") Assert.Contains("already exists", result.StandardError);
            if (variant == "tree") Assert.Contains("100755 blob", result.StandardOutput);
            if (variant == "stash") Assert.Contains("Fallback stash", result.StandardOutput);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("remotes", "URL: https://example.invalid/original.git\nPull: refs/heads/main:refs/remotes/mirror/main\n")]
    [InlineData("branches", "https://example.invalid/original.git#main\n")]
    public void RemoteAdd_DeclinesExistingLegacyRemoteBeforeWriting(string directory, string content)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (repo, arguments) = Arrange(root, "remote");
            var legacyDirectory = Path.Combine(repo, ".git", directory);
            Directory.CreateDirectory(legacyDirectory);
            File.WriteAllText(Path.Combine(legacyDirectory, arguments[2]), content);

            using var observation = InProcessGitFunnel.Observe();
            var before = SnapshotFiles(root);
            Assert.False(InProcessGitFunnel.TryServe(repo, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _, out var decline));
            Assert.Equal(InProcessGitFunnel.DeclineReason.RepositoryState, decline);
            Assert.Equal(before, SnapshotFiles(root));
            Assert.Empty(observation.LaunchRecords);

            var result = InfrastructureTestSupport.RunGitProbe(repo, arguments, IdentityDates);
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(3, result.ExitCode);
            Assert.Contains("already exists", result.StandardError);
            var launch = Assert.Single(observation.LaunchRecords);
            Assert.Equal("remote", launch.Command);
            Assert.Equal("remote-add", launch.Shape);
            Assert.Equal("repository-state", launch.Reason);
            Assert.Empty(observation.Served);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void ConfigForms_DeclineUnprovenAmbientConfiguration()
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var path = Path.Combine(root, "gate-gitconfig");
            File.WriteAllText(path, AcceptanceHermeticGitConfiguration.GateConfig);
            var environment = new Dictionary<string, string>
            {
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_GLOBAL"] = path
            };
            Assert.False(InProcessGitConfigReadForms.HasAmbientConfigOverrides(environment));

            environment["GIT_CONFIG_COUNT"] = "1";
            Assert.True(InProcessGitConfigReadForms.HasAmbientConfigOverrides(environment));
            environment.Remove("GIT_CONFIG_COUNT");

            File.AppendAllText(path, "[remote \"mirror\"]\n\turl = local\n");
            Assert.True(InProcessGitConfigReadForms.HasAmbientConfigOverrides(environment));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static string[] SnapshotFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(root, file) + "\t" + Convert.ToBase64String(File.ReadAllBytes(file)))
            .ToArray();
}
