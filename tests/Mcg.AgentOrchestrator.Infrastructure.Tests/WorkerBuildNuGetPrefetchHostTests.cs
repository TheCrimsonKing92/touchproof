using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the host fixture isolates its processes, and the global cache key is unique to each test.
public sealed class WorkerBuildNuGetPrefetchHostTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null)]
    [InlineData("Fixture.slnx")]
    public async Task Execute_LowCompilerBuildsWithNewlyPrefetchedPackage(string? solution)
    {
        using var feed = new WorkerBuildNuGetPrefetchFeed();
        feed.AddPackage();
        Assert.False(Directory.Exists(feed.PackageDirectory));
        using var fixture = new WorkerBuildRequestFixture(lowIntegrity: true,
            goalBranch: solution is not null, isNonHome: solution is not null,
            compilerMode: WorkerBuildRequestFixture.CompilerMode.Real,
            seedRepository: root =>
            {
                feed.WriteProject(Path.Combine(root, WorkerBuildRequestFixture.Project));
                if (solution is not null)
                    File.WriteAllText(Path.Combine(root, solution), $"""
                        <Solution>
                          <Project Path="{WorkerBuildRequestFixture.Project}" />
                        </Solution>
                        """);
            });
        var compilerWasLow = false;
        var packagePresentAtLaunch = false;
        var host = fixture.Host(observe: invocation =>
        {
            if (invocation.Phase != WorkerBuildPhase.CompilerStarted) return;
            using var compiler = Process.GetProcessById(invocation.Children![^1].Pid);
            compilerWasLow = WorkerBuildProcessIntegrity.IsLow(compiler);
            packagePresentAtLaunch = Directory.Exists(feed.PackageVersionDirectory);
        }, nuGetPrefetch: new([feed.Folder]));
        var command = solution is not null ? WorkerStackVerificationGuidance.NonHomeBuildCommand + "; exit $LASTEXITCODE" : null;
        var result = await fixture.RunHelper(command: command, service: host);

        if (result.Outcome != WorkerBuildOutcome.Success) output.WriteLine(fixture.DescribeHostBuildDiagnostics());
        if (solution is not null) Assert.Equal([solution], result.BuildTargets);
        Assert.Equal([WorkerBuildRequestFixture.Project], result.Projects);
        Assert.Equal(WorkerBuildOutcome.Success, result.Outcome);
        Assert.Equal(0, result.CompilerExitCode);
        Assert.True(compilerWasLow);
        Assert.True(packagePresentAtLaunch);
        Assert.True(Directory.Exists(feed.PackageVersionDirectory));
        var logs = fixture.InvocationLogDirectory(result.Id);
        Assert.DoesNotContain("ACCESS_DENIED", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        foreach (var name in new[] { "0.out.log", "0.err.log" })
            Assert.DoesNotContain("ACCESS_DENIED", File.ReadAllText(Path.Combine(logs, name)), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_MissingPackageFailsBeforeCompilerOnlyForLowDispatch(bool lowIntegrity)
    {
        using var feed = new WorkerBuildNuGetPrefetchFeed();
        using var fixture = new WorkerBuildRequestFixture(lowIntegrity: lowIntegrity,
            seedRepository: root => feed.WriteProject(Path.Combine(root, WorkerBuildRequestFixture.Project)));
        var result = await fixture.RunHelper(service: fixture.Host(nuGetPrefetch: new([feed.Folder])));
        var logs = fixture.InvocationLogDirectory(result.Id);
        var restoreOutput = Path.Combine(logs, WorkerBuildNuGetPrefetch.RestoreOutputLog);
        if (lowIntegrity)
        {
            Assert.Equal(WorkerBuildOutcome.ApparatusFailure, result.Outcome);
            Assert.StartsWith("worker_build_prefetch=failed; stage=restore", result.Diagnostic);
            Assert.Contains("NU1101", result.Diagnostic);
            Assert.Contains(feed.Id, result.Diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.Null(result.CompilerExitCode);
            Assert.Empty(result.Children ?? []);
            Assert.DoesNotContain(result.Observations, item => item.Phase == WorkerBuildPhase.CompilerStarted);
            Assert.True(File.Exists(restoreOutput));
        }
        else
        {
            Assert.Equal(WorkerBuildOutcome.Success, result.Outcome);
            Assert.Single(result.Children!);
            Assert.False(File.Exists(restoreOutput));
            Assert.False(File.Exists(Path.Combine(logs, WorkerBuildNuGetPrefetch.RestoreErrorLog)));
        }
    }
}
