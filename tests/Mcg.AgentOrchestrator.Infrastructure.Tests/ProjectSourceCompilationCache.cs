using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;

internal static class ProjectSourceCompilationCache
{
    private static readonly ConcurrentDictionary<string, Lazy<CSharpCompilation>> Compilations =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static CSharpCompilation Get(string repositoryRoot)
    {
        var root = RepositorySourceSnapshotCache.NormalizeRoot(repositoryRoot);
        return Compilations.GetOrAdd(root, static key => new Lazy<CSharpCompilation>(
            () => CreateProjectCompilation(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    internal static IEnumerable<string> GetProjectTreePaths(CSharpCompilation compilation)
    {
        var baseTrees = SharedTestSourcesCompilation.Base.SyntaxTrees;
        return compilation.SyntaxTrees.Where(tree => !baseTrees.Contains(tree)).Select(tree => tree.FilePath);
    }

    private static CSharpCompilation CreateProjectCompilation(string repository)
    {
        var snapshot = RepositorySourceSnapshotCache.Get(repository);
        var project = Path.Combine(repository, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
        var nestedProjects = Directory.EnumerateFiles(project, "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).OfType<string>().Where(path => path != project).ToArray();
        var files = snapshot.EnumerateFiles(project)
            .Where(path => !SourceGuardFileFilter.WorkspaceAndReports.Excludes(Path.GetRelativePath(repository, path)))
            .Where(path => !nestedProjects.Any(nested => Path.GetRelativePath(nested, path) is var relative &&
                relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
        var includes = XDocument.Load(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"))
            .Descendants().Where(element => element.Name.LocalName == "Compile")
            .Select(element => (string?)element.Attribute("Include")).OfType<string>()
            .Select(path => Path.GetFullPath(Path.Combine(project, path.Replace('\\', Path.DirectorySeparatorChar))));
        var trees = files.Concat(includes).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => snapshot.GetSyntaxTree(path)).ToArray();
        return SharedTestSourcesCompilation.Base.AddSyntaxTrees(ReachableSourceTreeSelector.Select(trees));
    }
}
