// Parallel-safe: each test owns its temp repository.
public sealed class FixtureRepositoryTemplateNoSampleHooksTests
{
    [Fact]
    public void BatchLoopTemplateCopy_LeavesNoSampleHooks()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            BatchLoopGitRepositoryTemplate.CopyTo(root);
            AssertNoSampleHooks(root);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void SeededTemplateCopy_LeavesNoSampleHooks()
    {
        var root = SeededGitRepositoryTemplate.CreateCopy();
        try
        {
            AssertNoSampleHooks(root);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void MainBranchPlainTemplateCopy_LeavesNoSampleHooks()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            MainBranchGitRepositoryTemplate.CopyTo(root, includeSkillCatalog: false);
            AssertNoSampleHooks(root);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void MainBranchSkillCatalogTemplateCopy_LeavesNoSampleHooks()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            MainBranchGitRepositoryTemplate.CopyTo(root, includeSkillCatalog: true);
            AssertNoSampleHooks(root);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void CliAcceptanceTemplateCopy_LeavesNoSampleHooks()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            CliAcceptanceGitRepositoryTemplate.CopyTo(root);
            AssertNoSampleHooks(root);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void DeferredNoChangeContextFixture_LeavesNoSampleHooks()
    {
        using var fixture = new DeferredNoChangeContextFixture();
        AssertNoSampleHooks(fixture.Root);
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

    private static void AssertNoSampleHooks(string root)
    {
        var gitDirectory = Path.Combine(root, ".git");
        Assert.True(Directory.Exists(gitDirectory));
        Assert.Empty(SampleHooks(gitDirectory));
    }

    private static IEnumerable<string> SampleHooks(string gitDirectory)
    {
        var hooksDirectory = Path.Combine(gitDirectory, "hooks");
        return Directory.Exists(hooksDirectory)
            ? Directory.EnumerateFiles(hooksDirectory, "*.sample", SearchOption.AllDirectories)
            : [];
    }
}
