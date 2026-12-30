using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its temporary project and listing counts.
public sealed class FocusedEvidenceCompileItemOwnerMemoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void Evaluate_ManyRemovedSources_ListsOncePerDirectoryAndPreservesOwners()
    {
        var project = Path.Combine(_root, "P.csproj");
        File.WriteAllText(project, """
            <Project>
              <ItemGroup>
                <Compile Remove="Removed/A/**/*.cs" />
                <Compile Remove="Removed/Nested/**/*.cs" />
                <Compile Remove="Removed/Other/**/*.cs" />
              </ItemGroup>
            </Project>
            """);
        var removed = Path.Combine(_root, "Removed");
        var nested = Path.Combine(removed, "Nested");
        var directories = new[]
        {
            Path.Combine(removed, "A"),
            Path.Combine(removed, "A", "B"),
            Path.Combine(removed, "Other"),
            nested,
            Path.Combine(nested, "Deep")
        };
        foreach (var directory in directories)
        {
            Directory.CreateDirectory(directory);
            for (var i = 0; i < 30; i++)
                File.WriteAllText(Path.Combine(directory, $"Source{i}.cs"), "");
        }
        File.WriteAllText(Path.Combine(nested, "Nested.csproj"), "<Project />");
        var kept = Path.Combine(_root, "Kept.cs");
        File.WriteAllText(kept, "");

        var matched = Directory.GetFiles(removed, "*.cs", SearchOption.AllDirectories);
        var expected = matched.Where(path =>
            RepositoryProjectOwnership.FindNestedProjectFile(_root, _root, path) is not null)
            .Append(kept).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(nested, "Deep", "Source0.cs"), expected);
        Assert.DoesNotContain(Path.Combine(removed, "A", "Source0.cs"), expected);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> ListProjects(string directory)
        {
            counts[directory] = counts.GetValueOrDefault(directory) + 1;
            return Directory.EnumerateFiles(directory, "*.csproj");
        }

        var actual = FocusedEvidenceProjectCompileItems.Evaluate(project, _root, ListProjects).ToArray();

        Assert.Equal(1, counts[removed]);
        Assert.Equal(1, counts[nested]);
        Assert.All(counts.Values, count => Assert.Equal(1, count));
        var directoryCount = Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Count() + 1;
        Assert.True(counts.Values.Sum() <= directoryCount);
        Assert.True(counts.Values.Sum() < matched.Length);
        Assert.True(expected.SetEquals(actual));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
