using static InProcessGitFunnelCensusShapeParityTests;

public sealed class InProcessGitFunnelGeneralFormsLaunchScopeTests
{
    [Theory]
    [MemberData(nameof(InProcessGitFunnelGeneralFormsParityTests.Forms), MemberType = typeof(InProcessGitFunnelGeneralFormsParityTests))]
    public void GeneralForm_LaunchesGitInBothMeasuringScopes(string variant, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, arguments) = FixtureGeneralGitScenario.SeedForm(root, variant);
            using (var observation = InProcessGitFunnel.Observe())
            using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
            {
                var result = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
                Assert.True(result.Succeeded, result.ToString());
                Assert.NotNull(result.ChildProcessId);
                Assert.Equal(1, counter.Count);
                Assert.Equal(new[] { arguments[0] }, observation.Launched);
                Assert.Empty(observation.Served);
            }

            SharedTestSupport.RemoveTempDirectory(root);
            Directory.CreateDirectory(root);
            (checkout, arguments) = FixtureGeneralGitScenario.SeedForm(root, variant);
            using var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches();
            using var preserved = InProcessGitFunnel.Observe();
            var measured = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            Assert.True(measured.Succeeded, $"Expected a real launch for {shape}. {measured}");
            Assert.NotNull(measured.ChildProcessId);
            Assert.Equal(new[] { arguments[0] }, launches.Commands);
            Assert.Equal(new[] { arguments[0] }, preserved.Launched);
            Assert.Empty(preserved.Served);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void DirtyStatus_LaunchesOnlyWhenMeasured()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, arguments) = FixtureGeneralGitScenario.SeedForm(root, "status-v2");
            using var observation = InProcessGitFunnel.Observe();
            using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
            {
                var measured = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
                Assert.NotNull(measured.ChildProcessId);
                Assert.Equal(1, counter.Count);
            }

            var unmeasured = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            Assert.True(unmeasured.Succeeded, unmeasured.ToString());
            Assert.Null(unmeasured.ChildProcessId);
            Assert.Equal(new InProcessGitFunnel.LaunchRecord("status", "launch-counter", "status-porcelain"),
                Assert.Single(observation.LaunchRecords));
            Assert.Equal(new[] { "status-porcelain-general" }, observation.Served);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("add")]
    [InlineData("diff")]
    public void MagicPathspec_FallsThroughAndRecordsRealLaunch(string command)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            Seed(root);
            File.WriteAllText(Path.Combine(root, "seed.txt"), "changed\n");
            string[] arguments = command == "add"
                ? ["add", ":(top)seed.txt"]
                : ["diff", "HEAD", "--", ":(exclude)seed.txt"];
            using var observation = InProcessGitFunnel.Observe();
            var result = InfrastructureTestSupport.RunGitProbe(root, arguments, IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(new[] { command }, observation.Launched);
            Assert.Empty(observation.Served);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void AddContainingNestedWorktree_DeclinesWithoutWritesThenLaunchesGit()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (checkout, _) = FixtureGeneralGitScenario.SeedForm(root, "add-beside-nested-worktree");
            var index = Path.Combine(checkout, ".git", "index");
            var before = File.ReadAllBytes(index);
            string[] arguments = ["add", ".orchestrator-worktrees/"];

            using var observation = InProcessGitFunnel.Observe();
            Assert.False(InProcessGitFunnel.TryServe(checkout, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Equal(before, File.ReadAllBytes(index));

            var result = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(new[] { "add" }, observation.Launched);
            Assert.Empty(observation.Served);
            Assert.Contains("160000 ", RunReal(checkout, "ls-files", "--stage"));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void TrailingSlashOnTrackedFile_DeclinesWithoutWritesThenLaunchesGit()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            Seed(root);
            File.WriteAllText(Path.Combine(root, "seed.txt"), "changed\n");
            var index = Path.Combine(root, ".git", "index");
            var before = File.ReadAllBytes(index);
            var staged = RunReal(root, "ls-files", "--stage");
            string[] arguments = ["add", "seed.txt/"];

            using var observation = InProcessGitFunnel.Observe();
            Assert.False(InProcessGitFunnel.TryServe(root, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Equal(before, File.ReadAllBytes(index));

            var result = InfrastructureTestSupport.RunGitProbe(root, arguments, IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(new[] { "add" }, observation.Launched);
            Assert.Empty(observation.Served);
            Assert.Equal(staged, RunReal(root, "ls-files", "--stage"));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }
}
