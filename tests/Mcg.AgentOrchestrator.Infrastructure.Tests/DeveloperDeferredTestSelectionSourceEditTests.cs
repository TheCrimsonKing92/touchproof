using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each case owns its fixture and source facts.
public sealed class DeveloperDeferredTestSelectionSourceEditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_FileStampChanges_ObservesDeclarationAdditionAndRemoval(bool changeSize)
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        var facts = new DeferredTestSourceFacts();
        const string original = "class OtherHelper { [Xunit.Fact] void Runs() {} }";
        const string declaration = "class GammaHelper { [Xunit.Fact] void Runs() {} }";
        var path = fixture.Write(DeveloperDeferredTestSelectionFixture.MainProject, "GammaHelper.cs", original);
        var initialWriteTime = DeveloperDeferredTestSelectionFixture.InitialWriteTime;

        AssertMissing(Resolve());

        File.WriteAllText(path, changeSize ? original + Environment.NewLine + declaration : declaration);
        File.SetLastWriteTimeUtc(path, changeSize ? initialWriteTime : initialWriteTime.AddMinutes(1));
        var added = Resolve();
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "GammaHelper"), Assert.Single(added.Selections));
        Assert.Empty(added.NotRun);

        File.WriteAllText(path, original);
        File.SetLastWriteTimeUtc(path, changeSize ? initialWriteTime : initialWriteTime.AddMinutes(2));
        AssertMissing(Resolve());

        DeveloperDeferredTestSelection Resolve() =>
            DeveloperDeferredTestSelections.Resolve(fixture.Root, "deferred - GammaHelper", null, facts);
    }

    [Fact]
    public void Resolve_NestedFileSetChanges_ObservesAdditionRenameAndRemoval()
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        var facts = new DeferredTestSourceFacts();
        var nested = Path.Combine(fixture.Root, "tests", DeveloperDeferredTestSelectionFixture.MainProject, "Nested");
        var writeTime = DeveloperDeferredTestSelectionFixture.InitialWriteTime;
        Directory.SetLastWriteTimeUtc(nested, writeTime);
        AssertMissing(Resolve());

        var path = fixture.Write(DeveloperDeferredTestSelectionFixture.MainProject, "Nested/GammaHelper.cs",
            "class GammaHelper { [Xunit.Fact] void Runs() {} }");
        Directory.SetLastWriteTimeUtc(nested, writeTime.AddMinutes(1));
        var added = Resolve();
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "GammaHelper"), Assert.Single(added.Selections));
        Assert.Empty(added.NotRun);

        var renamed = Path.Combine(nested, "RenamedHelper.cs");
        File.Move(path, renamed);
        Directory.SetLastWriteTimeUtc(nested, writeTime.AddMinutes(2));
        AssertMissing(Resolve());

        File.Move(renamed, path);
        Directory.SetLastWriteTimeUtc(nested, writeTime.AddMinutes(3));
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "GammaHelper"), Assert.Single(Resolve().Selections));
        File.Delete(path);
        Directory.SetLastWriteTimeUtc(nested, writeTime.AddMinutes(4));
        AssertMissing(Resolve());

        DeveloperDeferredTestSelection Resolve() =>
            DeveloperDeferredTestSelections.Resolve(fixture.Root, "deferred - GammaHelper", null, facts);
    }

    [Fact]
    public void Resolve_ReusableResolver_SeesDuplicateAfterDirectoryTimestampIsRestored()
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        var resolver = new DeveloperDeclarationResolutionCache(DeveloperDeferredTestSelections.CreateReusableResolver());
        var otherProjectDirectory = Path.Combine(fixture.Root, "tests", DeveloperDeferredTestSelectionFixture.CliProject, "More");
        var writeTime = DeveloperDeferredTestSelectionFixture.InitialWriteTime;
        Directory.SetLastWriteTimeUtc(otherProjectDirectory, writeTime);

        var unique = Resolve();
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "UniqueTests"), Assert.Single(unique.Selections));
        Assert.Empty(unique.NotRun);

        var duplicate = fixture.Write(DeveloperDeferredTestSelectionFixture.CliProject, "More/UniqueTests.cs", "class UniqueTests {}");
        Directory.SetLastWriteTimeUtc(otherProjectDirectory, writeTime);
        Assert.Equal(writeTime, Directory.GetLastWriteTimeUtc(otherProjectDirectory));
        var ambiguous = Resolve();
        Assert.Empty(ambiguous.Selections);
        Assert.Equal("UniqueTests", Assert.Single(ambiguous.NotRun));

        File.Delete(duplicate);
        Directory.SetLastWriteTimeUtc(otherProjectDirectory, writeTime);
        Assert.Equal(writeTime, Directory.GetLastWriteTimeUtc(otherProjectDirectory));
        var restored = Resolve();
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "UniqueTests"), Assert.Single(restored.Selections));
        Assert.Empty(restored.NotRun);

        DeveloperDeferredTestSelection Resolve() =>
            resolver.Resolve(fixture.Root, "deferred - UniqueTests", null, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    }

    private static void AssertMissing(DeveloperDeferredTestSelection result)
    {
        Assert.Empty(result.Selections);
        Assert.Equal("GammaHelper", Assert.Single(result.NotRun));
    }
}
