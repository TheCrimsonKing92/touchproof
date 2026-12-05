using Mcg.AgentOrchestrator.App.Orchestration;
using Fixture = DeveloperDeclarationResolutionCacheReuseTests.Fixture;

// Parallel-safe: each case mutates only its own worktree and cache.
public sealed class DeveloperDeclarationResolutionCacheInvalidationTests
{
    [Theory]
    [InlineData("add source", null, "AlphaTests")]
    [InlineData("add source and restore directory stamp", null, "AlphaTests")]
    [InlineData("rename source", null, "AlphaTests")]
    [InlineData("drop source", null, "AlphaTests")]
    [InlineData("edit source", null, "AlphaTests")]
    [InlineData("declaration", null, "MissingTests")]
    [InlineData("manifest", "declared-project", null)]
    [InlineData("commit", "Project.Tests", null)]
    public void Resolve_InputChanges_RecomputesThenReusesFreshSelection(
        string mutation, string? expectedProject, string? expectedNotRun)
    {
        using var fixture = new Fixture();
        var source = fixture.WriteSource("Project.Tests", "AlphaTests");
        var otherSource = fixture.WriteSource("Other.Tests", "UnrelatedTests", "Nested");
        var nested = Path.GetDirectoryName(otherSource)!;
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(source)!, Fixture.OriginalWriteTime);
        Directory.SetLastWriteTimeUtc(nested, Fixture.OriginalWriteTime);
        var manifest = fixture.WriteManifest("""{"checks":[]}""");
        var tests = Fixture.Declaration;
        var candidate = Fixture.Candidate;

        var before = fixture.Resolve(tests, candidate);
        Assert.Equal("Project.Tests", Assert.Single(before.Selections).TestProject);
        Assert.Empty(before.NotRun);
        Assert.Equal(1, fixture.UncachedResolves);

        switch (mutation)
        {
            case "add source":
            case "add source and restore directory stamp":
                File.Copy(source, Path.Combine(nested, "AlphaTests.cs"));
                if (mutation == "add source and restore directory stamp")
                {
                    Directory.SetLastWriteTimeUtc(nested, Fixture.OriginalWriteTime);
                    Assert.Equal(Fixture.OriginalWriteTime, Directory.GetLastWriteTimeUtc(nested));
                }
                break;
            case "rename source":
                File.Move(source, Path.Combine(Path.GetDirectoryName(source)!, "Renamed.cs"));
                break;
            case "drop source":
                File.Delete(source);
                break;
            case "edit source":
                File.WriteAllText(source, "public class DifferentName { }");
                File.SetLastWriteTimeUtc(source, Fixture.OriginalWriteTime.AddMinutes(1));
                break;
            case "declaration":
                tests = "deferred - MissingTests";
                break;
            case "manifest":
                File.WriteAllText(manifest, Fixture.DeclaredManifest);
                File.SetLastWriteTimeUtc(manifest, Fixture.OriginalWriteTime);
                break;
            case "commit":
                candidate = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null);
        }

        var changed = fixture.Resolve(tests, candidate);
        Assert.Equal(2, fixture.UncachedResolves);
        var uncached = DeveloperDeferredTestSelections.Resolve(fixture.Root, tests);
        Assert.Equal(uncached.Selections.ToArray(), changed.Selections.ToArray());
        Assert.Equal(uncached.NotRun.ToArray(), changed.NotRun.ToArray());

        if (expectedProject is null) Assert.Empty(changed.Selections);
        else Assert.Equal(expectedProject, Assert.Single(changed.Selections).TestProject);
        if (expectedNotRun is null) Assert.Empty(changed.NotRun);
        else Assert.Equal(expectedNotRun, Assert.Single(changed.NotRun));

        var reused = fixture.Resolve(tests, candidate);
        Assert.Equal(2, fixture.UncachedResolves);
        Assert.Equal(changed.Selections.ToArray(), reused.Selections.ToArray());
        Assert.Equal(changed.NotRun.ToArray(), reused.NotRun.ToArray());
    }
}
