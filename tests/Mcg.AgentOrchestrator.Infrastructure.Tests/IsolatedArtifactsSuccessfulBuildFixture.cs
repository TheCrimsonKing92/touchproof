using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class IsolatedArtifactsSuccessfulBuildFixture
{
    private static readonly Lazy<BuildSnapshot> SharedBaseline = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly SemaphoreSlim LeaseGate = new(1, 1);
    private static int buildCount;

    internal static BuildSnapshot Baseline => SharedBaseline.Value;
    internal static int BuildCount => Volatile.Read(ref buildCount);

    internal static BuildFixture Lease()
    {
        var baseline = Baseline;
        LeaseGate.Wait(TestContext.Current.CancellationToken);
        var fixture = new BuildFixture(baseline.WorkRoot, ownsLease: true);
        try
        {
            // MSBuild records absolute paths and the cache key depends on the project path.
            CopyTree(baseline.SourceDirectory, fixture.Root, readOnly: false);
            CopyTree(baseline.CacheDirectory, fixture.CacheDirectory, readOnly: false);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    private static BuildSnapshot Build()
    {
        using var fixture = BuildFixture.Create();
        Interlocked.Increment(ref buildCount);
        var result = ConductorSelfRelaunch.RunAppBuildProcess("dotnet",
            new(fixture.Root, fixture.OutputDirectory, TimeSpan.FromMinutes(2)), CancellationToken.None);
        Assert.False(result.TimedOut, "Store dotnet build did not exit: " + result.Stdout + result.Stderr);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.True(File.Exists(Path.Combine(fixture.OutputDirectory, BuildFixture.ProjectName + ".dll")));

        var snapshot = new BuildSnapshot(Directory.CreateTempSubdirectory("relaunch-baseline-").FullName, fixture.Root);
        try
        {
            CopyTree(fixture.Root, snapshot.SourceDirectory, readOnly: true);
            CopyTree(fixture.CacheDirectory, snapshot.CacheDirectory, readOnly: true);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDeleteSnapshot(snapshot.Root);
            return snapshot;
        }
        catch
        {
            TryDeleteSnapshot(snapshot.Root);
            throw;
        }
    }

    private static void CopyTree(string source, string destination, bool readOnly)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target);
            File.SetAttributes(target, FileAttributes.Normal);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            if (readOnly) File.SetAttributes(target, FileAttributes.ReadOnly);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), readOnly);
        }

        Directory.SetLastWriteTimeUtc(destination, Directory.GetLastWriteTimeUtc(source));
    }

    private static void TryDeleteSnapshot(string root)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal sealed record BuildSnapshot(string Root, string WorkRoot)
    {
        internal string SourceDirectory => Path.Combine(Root, "source");
        internal string OutputDirectory => Path.Combine(SourceDirectory, "builds", "output");
        internal string CacheDirectory => Path.Combine(Root, "cache");
    }

    internal sealed class BuildFixture(string root, bool ownsLease = false) : IDisposable
    {
        internal const string ProjectName = "Mcg.AgentOrchestrator.App";
        internal string Root { get; } = root;
        internal string ProjectDirectory => Path.Combine(Root, "src", ProjectName);
        internal string ProjectPath => Path.Combine(ProjectDirectory, ProjectName + ".csproj");
        internal string BuildParent => Path.Combine(Root, "builds");
        internal string OutputDirectory => Path.Combine(BuildParent, "output");
        internal string CacheDirectory =>
            ConductorSelfRelaunch.CreateAppBuildCommand(ProjectPath, OutputDirectory).IsolatedArtifactsRoot;

        internal static BuildFixture Create(bool compileError = false)
        {
            var fixture = new BuildFixture(Directory.CreateTempSubdirectory("r-").FullName);
            try
            {
                fixture.WriteProject(compileError);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        private void WriteProject(bool compileError)
        {
            Directory.CreateDirectory(ProjectDirectory);
            Directory.CreateDirectory(OutputDirectory);
            var repository = InfrastructureTestSupport.FindRepositoryRoot();
            File.Copy(Path.Combine(repository, "Directory.Build.props"), Path.Combine(Root, "Directory.Build.props"));
            File.Copy(Path.Combine(repository, "Directory.Build.rsp"), Path.Combine(Root, "Directory.Build.rsp"));
            File.WriteAllText(ProjectPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(ProjectDirectory, "Class.cs"), compileError
                ? "public class Sample : MissingType { }"
                : "public class Sample { }");
        }

        public void Dispose()
        {
            try
            {
                var cacheDirectory = CacheDirectory;
                if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, recursive: true);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                }
                finally
                {
                    if (ownsLease) LeaseGate.Release();
                }
            }
        }
    }
}
