using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Mcg.AgentOrchestrator.Core.Tests;

[Collection(nameof(RepositoryTestImpactPlannerCacheTests))]
public sealed class RepositoryTestImpactPlannerCacheTests
{
    [CollectionDefinition(nameof(RepositoryTestImpactPlannerCacheTests), DisableParallelization = true)]
    public sealed class DefaultCacheCollection;

    private readonly Xunit.ITestOutputHelper _output;

    public RepositoryTestImpactPlannerCacheTests(Xunit.ITestOutputHelper output)
    {
        _output = output;
    }

    [Xunit.Fact]
    public void ReverseDependencyCacheReusesEquivalentSnapshotWithoutChangingPlan()
    {
        using var repository = ReverseDependencyRepository.Create();
        const string changedPath =
            "src/Mcg.AgentOrchestrator.Core/Application/DispatchFailureClassifier.cs";

        var first = RepositoryTestImpactPlanner.Plan([changedPath], repository.Root);
        var second = RepositoryTestImpactPlanner.Plan([changedPath], repository.Root);

        Assert.Equal(
            first.Checks.Select(check => check.CommandLine),
            second.Checks.Select(check => check.CommandLine));
        var dependentCheck = Assert.Single(second.Checks, check =>
            check.TestProject == RepositoryTestProject.Infrastructure);
        Assert.Contains("reverse-dependency-cache=hit", dependentCheck.Reason, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RealRepositoryReverseDependencyCacheRecordsColdWarmPlanAndBypassEquivalence()
    {
        Assert.True(TryFindRepositoryRoot(out var root), "Repository root was not found.");
        Assert.True(Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")));
        Assert.True(File.Exists(Path.Combine(
            root,
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj")));
        const string changedPath =
            "src/Mcg.AgentOrchestrator.Core/Application/DispatchFailureClassifier.cs";
        Assert.True(File.Exists(Path.Combine(root, changedPath.Replace('/', Path.DirectorySeparatorChar))));
        ReverseDependencyTestImpactReader.ClearCacheForTests();

        var stopwatch = Stopwatch.StartNew();
        var cold = RepositoryTestImpactPlanner.Plan([changedPath], root);
        stopwatch.Stop();
        var coldInfrastructure = Assert.Single(cold.Checks, check =>
            check.TestProject == RepositoryTestProject.Infrastructure);
        var coldMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        var warmMilliseconds = new List<double>();
        RepositoryTestImpactPlan? warm = null;
        for (var iteration = 0; iteration < 3; iteration++)
        {
            stopwatch.Restart();
            warm = RepositoryTestImpactPlanner.Plan([changedPath], root);
            stopwatch.Stop();
            warmMilliseconds.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        var bypassed = ReverseDependencyTestImpactReader.Read(root, [changedPath], bypassCache: true);
        var warmInfrastructure = Assert.Single(warm!.Checks, check =>
            check.TestProject == RepositoryTestProject.Infrastructure);
        if (bypassed.Outcome == ReverseDependencySelectionOutcome.Resolved)
        {
            Assert.Equal(bypassed.TestClassNames, warmInfrastructure.TestClassSelections);
        }
        else
        {
            Assert.True(bypassed.Outcome == ReverseDependencySelectionOutcome.Abandoned &&
                bypassed.DegradationKind is ReverseDependencyDegradationKind.IndexedSourceBound,
                $"Unexpected reverse-dependency outcome: {bypassed.Outcome}, {bypassed.DegradationKind}");
            Assert.Equal(bypassed.DegradationKind, warm.ReverseDependencyDegradation?.Kind);
            Assert.DoesNotContain("--filter", warmInfrastructure.Command);
        }
        Assert.Equal(
            cold.Checks.Select(check => check.CommandLine),
            warm.Checks.Select(check => check.CommandLine));
        if (bypassed.DegradationKind != ReverseDependencyDegradationKind.IndexedSourceBound)
        {
            Assert.Contains("reverse-dependency-cache=miss", coldInfrastructure.Reason, StringComparison.Ordinal);
            Assert.Contains("reverse-dependency-cache=hit", warmInfrastructure.Reason, StringComparison.Ordinal);
        }
        _output.WriteLine(
            "REVERSE_DEPENDENCY_CACHE_MEASUREMENT indexed_files={0} source_bytes={1} cold_plan_ms={2:F2} " +
            "warm_plan_ms={3} bypass_reparsed_files={4} fingerprint={5}",
            bypassed.CacheReceipt?.IndexedFileCount.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a",
            bypassed.CacheReceipt?.IndexedSourceBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a",
            coldMilliseconds,
            string.Join(',', warmMilliseconds.Select(value => value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))),
            bypassed.CacheReceipt?.ReparsedFileCount.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a",
            bypassed.CacheReceipt?.Fingerprint ?? "n/a");
    }

    internal static bool TryFindRepositoryRoot(
        out string root,
        [CallerFilePath] string sourceFilePath = "")
    {
        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out root))
            return true;

        var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFilePath)!);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) ||
                File.Exists(Path.Combine(directory.FullName, ".git")))
            {
                root = directory.FullName;
                return true;
            }

            directory = directory.Parent;
        }

        root = string.Empty;
        return false;
    }

    internal sealed class ReverseDependencyRepository : IDisposable
    {
        private ReverseDependencyRepository(string root)
        {
            Root = root;
        }

        internal string Root { get; }

        internal static ReverseDependencyRepository Create()
        {
            var repository = new ReverseDependencyRepository(Path.Combine(
                Path.GetTempPath(),
                $"mcg-reverse-impact-{Guid.NewGuid():N}"));
            repository.Write(
                "src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            repository.Write(
                "src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<ProjectReference Include=\"../Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj\" />" +
                "</ItemGroup></Project>");
            repository.Write(
                "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<ProjectReference Include=\"../../src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj\" />" +
                "<ProjectReference Include=\"../../src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj\" />" +
                "</ItemGroup></Project>");
            repository.Write(
                "src/Mcg.AgentOrchestrator.Core/Application/DispatchFailureClassifier.cs",
                "namespace Mcg.AgentOrchestrator.Core; public sealed class DispatchFailureClassifier { }");
            repository.Write(
                "src/Mcg.AgentOrchestrator.App/Cli/RunGoalService.cs",
                "namespace Mcg.AgentOrchestrator.App; public sealed class RunGoalService { " +
                "private readonly DispatchFailureClassifier _classifier = new(); }");
            repository.Write(
                "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RunGoalServiceTests.cs",
                "public sealed class RunGoalServiceTests { " +
                "private readonly RunGoalService _service = new(); " +
                "[Xunit.Fact] public void Runs() { } }");
            return repository;
        }

        internal void Write(string relativePath, string contents)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        internal void Delete(string relativePath)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Delete(path);
        }

        internal string GetPath(string relativePath) =>
            Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

        internal void Move(string sourceRelativePath, string destinationRelativePath)
        {
            var destination = GetPath(destinationRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(GetPath(sourceRelativePath), destination);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
