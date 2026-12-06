using static InfrastructureTestSupport;

// Parallel-safe: each test owns its repositories and observes Git in an async-flow scope.
public sealed class InProcessGitFixtureEmptyTemplateTests
{
    [Theory]
    [InlineData("loose")]
    [InlineData("packed")]
    [InlineData("linked")]
    public void Fixture_LeavesNoSampleHooks(string layout)
    {
        using var fixture = new InProcessGitFixture(layout);
        var gitDirectory = Path.Combine(fixture.Repository, ".git");
        Assert.True(Directory.Exists(gitDirectory));
        Assert.Empty(SampleHooks(gitDirectory));
    }

    [Fact]
    public void DefaultTemplateInit_ProvidesSampleHooksForNegativeControl()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            InProcessGitFixture.Run(root, "init", "-b", "trunk");
            Assert.NotEmpty(SampleHooks(Path.Combine(root, ".git")));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("init", "--template=")]
    [InlineData("init", "-b", "main", "--template=")]
    public void EmptyTemplateInit_IsServedAndMatchesRealGitFiles(params string[] arguments)
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var servedRepository = Directory.CreateDirectory(Path.Combine(root, "served")).FullName;
            var realRepository = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            using (var observation = InProcessGitFunnel.Observe())
            {
                var served = RunGitProbe(servedRepository, arguments);
                Assert.True(served.Succeeded, served.ToString());
                Assert.Null(served.ChildProcessId);
                Assert.Equal(new[] { "init" }, observation.Served);
            }

            using (InProcessGitFunnel.Observe(realOnly: true))
            {
                var real = RunGitProbe(realRepository, arguments);
                Assert.True(real.Succeeded, real.ToString());
                Assert.NotNull(real.ChildProcessId);
            }

            var servedGitDirectory = Path.Combine(servedRepository, ".git");
            var realGitDirectory = Path.Combine(realRepository, ".git");
            Assert.Empty(SampleHooks(servedGitDirectory));
            var realFiles = GitFiles(realGitDirectory);
            Assert.Equal(realFiles, GitFiles(servedGitDirectory));
            foreach (var path in realFiles)
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(realGitDirectory, path)),
                    File.ReadAllBytes(Path.Combine(servedGitDirectory, path)));
            }
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("init", "--template=custom")]
    [InlineData("init", "--template", "")]
    public void OtherTemplateSpellings_AreDeclinedBeforeWriting(params string[] arguments)
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            Assert.False(InProcessGitFunnel.TryServe(root, arguments, null,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    private static IEnumerable<string> SampleHooks(string gitDirectory)
    {
        var hooksDirectory = Path.Combine(gitDirectory, "hooks");
        return Directory.Exists(hooksDirectory)
            ? Directory.EnumerateFiles(hooksDirectory, "*.sample", SearchOption.AllDirectories)
            : [];
    }

    private static string[] GitFiles(string gitDirectory) =>
        Directory.EnumerateFiles(gitDirectory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(gitDirectory, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
