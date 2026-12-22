using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("ProcessSpawningHostBound")]
[Xunit.Trait("Isolation", "ProcessSpawningHostBound")]
public sealed class ConductorSelfRelaunchTestsRelaunchBuildQosOptOutTests
{
    [Fact]
    public void StoreBuild_UsesOnlyTheSuppliedPolicy()
    {
        using var fixture = new BuildFixture(enabled: true);
        fixture.WriteProject();
        var calls = new ConcurrentQueue<(int Pid, uint Control, uint State, int? Parent)>();
        var buildCalls = 0;
        var store = new LandingAppBuildStore(Path.Combine(fixture.Root, "store"), build: (request, ct) =>
        {
            buildCalls++;
            return ConductorSelfRelaunch.RunAppBuildProcess("dotnet", request, ct,
                fixture.StatePath,
                (pid, control, state) =>
                {
                    calls.Enqueue((pid, control, state, ProcessParentIdResolver.TryGetParentProcessId(pid)));
                    return true;
                });
        });

        var output = store.GetOrBuild(fixture.Root, new string('a', 40), TimeSpan.FromSeconds(90),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, buildCalls);
        Assert.True(File.Exists(Path.Combine(output, LandingAppBuildStore.AppDllName)));
        Assert.True(File.Exists(Path.Combine(output, LandingAppBuildStore.CompleteMarkerName)));
        Assert.NotEmpty(calls);
        var first = calls.First();
        // The first synchronous setter must target the build root, a direct child of this host.
        Assert.Equal(Environment.ProcessId, first.Parent);
        Assert.True(first.Pid > 0);
        Assert.All(calls, call => Assert.Equal((1u, 0u), (call.Control, call.State)));
        var line = Assert.Single(File.ReadAllLines(fixture.LogPath)
            .Where(line => line.Contains("BUILD_QOS kind=relaunch-build", StringComparison.Ordinal)));
        Assert.Contains($"opted_out={calls.Count} tried={calls.Count}", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AppBuild_SkipsQosWhenPolicyIsDisabledOrStatePathIsMissing(bool enabled, bool supplyStatePath)
    {
        using var fixture = new BuildFixture(enabled);
        var calls = new ConcurrentQueue<int>();
        // A missing project makes the real child report MSB1009 before restore or compilation.
        var result = ConductorSelfRelaunch.RunAppBuildProcess("dotnet",
            new(fixture.Root, fixture.OutputDirectory, TimeSpan.FromSeconds(90)),
            TestContext.Current.CancellationToken, supplyStatePath ? fixture.StatePath : null,
            (pid, _, _) =>
            {
                calls.Enqueue(pid);
                return true;
            });

        var diagnostics = result.Stdout + result.Stderr;
        Assert.False(result.TimedOut, diagnostics);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("MSB1009", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\berror CS\d{4}\b", diagnostics);
        Assert.Empty(calls);
        Assert.False(File.Exists(fixture.LogPath));
    }

    private sealed class BuildFixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("r-").FullName;
        private string ProjectDirectory => Path.Combine(Root, "src", "Mcg.AgentOrchestrator.App");
        private string ProjectPath => Path.Combine(ProjectDirectory, "Mcg.AgentOrchestrator.App.csproj");
        internal string OutputDirectory => Path.Combine(Root, "output");
        internal string StatePath => Path.Combine(Root, "isolated-state", "state.db");
        internal string LogPath => Path.Combine(Path.GetDirectoryName(StatePath)!, "logs", ConductEventLogWriter.CurrentFileName);

        internal BuildFixture(bool enabled)
        {
            var stateDirectory = Path.GetDirectoryName(StatePath)!;
            Directory.CreateDirectory(stateDirectory);
            File.WriteAllText(Path.Combine(stateDirectory, "conductor-policy.json"),
                (ConductorAutonomyPolicy.Conservative with
                {
                    AcceptanceChildrenOptOutExecutionThrottling = enabled
                }).ToJson());
        }

        internal void WriteProject()
        {
            Directory.CreateDirectory(ProjectDirectory);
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
            File.WriteAllText(Path.Combine(ProjectDirectory, "Class.cs"), "public class Sample { }");
        }

        public void Dispose()
        {
            var cacheRoot = ConductorSelfRelaunch.CreateAppBuildCommand(ProjectPath, OutputDirectory).IsolatedArtifactsRoot;
            if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true);
            Directory.Delete(Root, recursive: true);
        }
    }
}
