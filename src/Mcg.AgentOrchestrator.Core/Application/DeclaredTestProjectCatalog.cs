using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Core;

internal sealed class DeclaredTestProjectCatalog
{
    internal const string CoreRoot = "tests/Mcg.AgentOrchestrator.Core.Tests/";
    internal const string InfrastructureRoot = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
    internal const string CorePath = CoreRoot + "Mcg.AgentOrchestrator.Core.Tests.csproj";
    internal const string CoreCheck = "core tests";
    internal const string InfrastructureCheck = "infrastructure tests";
    internal const string InfrastructurePath = InfrastructureRoot +
        "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    internal const string CliPath = InfrastructureRoot +
        "Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj";
    internal const string ExecutionPath = InfrastructureRoot +
        "Execution/Mcg.AgentOrchestrator.Infrastructure.Execution.Tests.csproj";
    internal const string AcceptancePath = InfrastructureRoot +
        "Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj";
    internal const string ProviderEnvironmentPath = InfrastructureRoot +
        "ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj";
    internal const string OwnerConsolePath = InfrastructureRoot +
        "OwnerConsole/Mcg.AgentOrchestrator.Infrastructure.OwnerConsole.Tests.csproj";
    internal const string ConductorPath = InfrastructureRoot +
        "Conductor/Mcg.AgentOrchestrator.Infrastructure.Conductor.Tests.csproj";
    internal const string StorageRetentionPath = InfrastructureRoot +
        "StorageRetention/Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj";
    internal const string TestSupportPath = "tests/Mcg.AgentOrchestrator.TestSupport/Mcg.AgentOrchestrator.TestSupport.csproj";

    [Flags]
    internal enum ShardDependencies { None = 0, Core = 1, Providers = 2, Execution = 4, Infrastructure = 8, App = 16, TestSupport = 32 }

    internal sealed record Project(
        string Path,
        RepositoryTestProject? ImpactIdentity = null,
        string? ImpactCheck = null,
        string? FocusedImpactCheck = null,
        string? AggregateCheck = null,
        bool SolutionAggregate = false,
        bool PolicyShardCheck = false,
        bool ExtractedInfrastructure = false,
        bool PartitionChangedSources = false,
        bool SupportsSelectedExecution = false,
        ShardDependencies ShardInputs = ShardDependencies.None,
        bool AlwaysCache = false,
        IReadOnlyList<string>? TestProjectReferences = null,
        bool SharesInfrastructureFallback = false)
    {
        internal string FileName => System.IO.Path.GetFileName(Path);
        internal string AssemblyName => System.IO.Path.GetFileNameWithoutExtension(Path);
        internal string Prefix => Path[..(Path.LastIndexOf('/') + 1)];
        internal string[] TestCommand => ["dotnet", "test", "--project", Path, "--verbosity", "minimal"];
    }

    private const ShardDependencies AppTests = ShardDependencies.Core | ShardDependencies.Infrastructure | ShardDependencies.App;
    private const ShardDependencies WorkerTests = AppTests | ShardDependencies.Execution;

    internal static DeclaredTestProjectCatalog Default { get; } = new([
        new(CorePath, RepositoryTestProject.Core, CoreCheck, "focused changed core tests", CoreCheck,
            PolicyShardCheck: true,
            SolutionAggregate: true, AlwaysCache: true, ShardInputs: ShardDependencies.Core),
        new(InfrastructurePath, RepositoryTestProject.Infrastructure, InfrastructureCheck,
            "focused changed infrastructure tests", InfrastructureCheck, PolicyShardCheck: true,
            SolutionAggregate: true, AlwaysCache: true, ShardInputs: WorkerTests | ShardDependencies.Providers |
                ShardDependencies.TestSupport, TestProjectReferences: [CorePath, ConductorPath],
            SharesInfrastructureFallback: true),
        new(AcceptancePath, RepositoryTestProject.Acceptance, "acceptance execution owner tests",
            "focused acceptance execution owner tests", PolicyShardCheck: true, ExtractedInfrastructure: true,
            ShardInputs: WorkerTests),
        new(ProviderEnvironmentPath, RepositoryTestProject.ProviderEnvironment, "provider environment tests",
            AggregateCheck: "provider environment tests", PolicyShardCheck: true, ExtractedInfrastructure: true,
            SolutionAggregate: true, AlwaysCache: true,
            ShardInputs: WorkerTests | ShardDependencies.Providers),
        new(CliPath, RepositoryTestProject.Cli, "cli tests", "focused changed cli tests", "cli tests",
            PolicyShardCheck: true, ExtractedInfrastructure: true,
            SolutionAggregate: true, AlwaysCache: true, SupportsSelectedExecution: true,
            ShardInputs: WorkerTests),
        new(OwnerConsolePath, RepositoryTestProject.OwnerConsole, "owner console tests", "focused changed owner console tests",
            "owner console tests", PolicyShardCheck: true, ExtractedInfrastructure: true, PartitionChangedSources: true,
            SupportsSelectedExecution: true, ShardInputs: AppTests | ShardDependencies.TestSupport),
        new(StorageRetentionPath, RepositoryTestProject.StorageRetention, "storage retention tests", "focused changed storage retention tests",
            "storage retention tests", PolicyShardCheck: true, ExtractedInfrastructure: true, PartitionChangedSources: true,
            ShardInputs: AppTests | ShardDependencies.TestSupport),
        new(ConductorPath, PolicyShardCheck: true, ExtractedInfrastructure: true,
            ShardInputs: WorkerTests | ShardDependencies.TestSupport),
        new(ExecutionPath, PolicyShardCheck: true, ExtractedInfrastructure: true, ShardInputs: ShardDependencies.Core | ShardDependencies.Execution),
        new("tests/Mcg.TestAnalyzers.Tests/Mcg.TestAnalyzers.Tests.csproj"),
        new("tests/Mcg.ConductorHeapOwnerReport.Tests/Mcg.ConductorHeapOwnerReport.Tests.csproj"),
        new(InfrastructureRoot + "Fixtures/RealProcessShardProbe/Mcg.AgentOrchestrator.RealProcessShardProbe.csproj")
    ]);

    private DeclaredTestProjectCatalog(IEnumerable<Project> projects)
    {
        Projects = Array.AsReadOnly(projects.Select(project => project with
        {
            TestProjectReferences = project.TestProjectReferences is { } references
                ? Array.AsReadOnly(references.ToArray())
                : null
        }).ToArray());
        _ = Projects.ToDictionary(project => project.Path, StringComparer.OrdinalIgnoreCase);
        InfrastructureFallbackProjects = Array.AsReadOnly(Projects.Where(project => project.SharesInfrastructureFallback).ToArray());
        ShardProjects = Array.AsReadOnly(Projects.Where(project => project.ShardInputs != ShardDependencies.None).ToArray());
    }

    internal IReadOnlyList<Project> Projects { get; }
    internal IReadOnlyList<Project> InfrastructureFallbackProjects { get; }
    internal IReadOnlyList<Project> ShardProjects { get; }

    internal DeclaredTestProjectCatalog WithProject(Project project) => new(Projects.Append(project));

    internal Project ForImpact(RepositoryTestProject identity) => Projects.Single(project => project.ImpactIdentity == identity);

    internal Project? FindProject(string? path)
    {
        var normalized = path?.Replace('\\', '/').Trim();
        return normalized is null ? null : Projects.FirstOrDefault(project =>
            normalized.Equals(project.Path, StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/" + project.Path, StringComparison.OrdinalIgnoreCase));
    }

    internal Project? OwningShardProject(string path) =>
        OwningProject(path, ShardProjects);

    internal static Project? OwningProject(string path, IEnumerable<Project> projects) =>
        projects.Where(project => path.StartsWith(project.Prefix, StringComparison.OrdinalIgnoreCase))
            .MaxBy(project => project.Prefix.Length);

    internal IReadOnlyList<string> FindUnregistered(string repositoryRoot)
    {
        var known = Projects.Select(project => project.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var testsRoot = System.IO.Path.Combine(repositoryRoot, "tests");
        if (!Directory.Exists(testsRoot))
            return [];

        return TestProjectFiles(testsRoot)
            .Select(path => System.IO.Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/'))
            .Where(path => !known.Contains(path)).Order(StringComparer.Ordinal).ToArray();
    }

    private static readonly HashSet<string> GeneratedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "artifacts", ".scratch", ".orchestrator-prototype", "TestResults", "playwright-report"
    };

    private static IEnumerable<string> TestProjectFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.csproj"))
        {
            var elements = ReadProject(path).Descendants();
            if (elements.Any(element =>
                (element.Name.LocalName == "IsTestProject" && element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) ||
                (element.Name.LocalName == "PackageReference" && (string?)element.Attribute("Include") is
                    "xunit.v3.mtp-v2" or "Microsoft.NET.Test.Sdk")))
                yield return path;
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (GeneratedDirectories.Contains(System.IO.Path.GetFileName(child)))
                continue;
            foreach (var path in TestProjectFiles(child))
                yield return path;
        }
    }

    private static XDocument ReadProject(string path)
    {
        try
        {
            return XDocument.Load(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            throw new InvalidDataException($"Cannot classify test project '{path}'.", exception);
        }
    }
}
