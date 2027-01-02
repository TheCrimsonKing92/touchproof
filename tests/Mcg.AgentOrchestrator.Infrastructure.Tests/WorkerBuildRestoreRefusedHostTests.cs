using System.Diagnostics;
using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: fixture-owned repositories, stores, slots and contained children.
public sealed class WorkerBuildRestoreRefusedHostTests
{
    private const string Refusal = "error : Access to the path 'C:\\Users\\fixture\\.nuget\\packages\\libgit2sharp\\0.32.0' is denied.";

    [Fact]
    public async Task Execute_RefusedCacheWrite_NamesPackageAndPreservesExit()
    {
        var invocation = await Execute(Refusal, 3);
        Assert.Equal(WorkerBuildOutcome.PackageRestoreRefused, invocation.Outcome);
        Assert.Equal(3, invocation.CompilerExitCode);
        Assert.Contains("package=libgit2sharp", invocation.Diagnostic);
        Assert.Contains("version=0.32.0", invocation.Diagnostic);
        Assert.Contains("code=ACCESS_DENIED", invocation.Diagnostic);
        Assert.Throws<InvalidOperationException>(() => (invocation with { CompilerExitCode = 0 }).RequireValid());
        Assert.Throws<InvalidOperationException>(() => (invocation with { CompilerExitCode = null }).RequireValid());
        Assert.Throws<InvalidOperationException>(() => (invocation with
        {
            Observations = invocation.Observations.Where(o => o.Phase != WorkerBuildPhase.CompilerStarted).ToArray()
        }).RequireValid());
    }

    [Fact]
    public async Task Execute_OrdinaryCompileError_PreservesFailureDiagnostic()
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake);
        const string error = "Feature.cs(2,1): error CS1002: ; expected";
        var invocation = await Execute(fixture, error, 1);
        Assert.Equal(WorkerBuildOutcome.CompilerFailure, invocation.Outcome);
        Assert.Equal(1, invocation.CompilerExitCode);
        Assert.Equal("Host observed compiler/build exit failure." + Environment.NewLine +
            "worker build errors:" + Environment.NewLine + error + Environment.NewLine +
            LogLine(fixture.InvocationLogDirectory(invocation.Id), 0), invocation.Diagnostic);
    }

    [Fact]
    public async Task Execute_ZeroExitWithRestoreLookingOutput_PreservesSuccess()
    {
        var invocation = await Execute(Refusal, 0);
        Assert.Equal(WorkerBuildOutcome.Success, invocation.Outcome);
        Assert.Equal(0, invocation.CompilerExitCode);
        Assert.Equal("Host observed all scoped compiler/build exits successfully.", invocation.Diagnostic);
    }

    private static async Task<WorkerBuildInvocation> Execute(string line, int exit)
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake);
        return await Execute(fixture, line, exit);
    }

    private const string MissingName = "Cli/TaskTextViewCharacterizationTests.cs(525,13): error CS0103: The name 'InfrastructureTestSupport' does not exist";

    [Fact]
    public async Task Execute_SeveralRootsOneFails_ReturnsExactCompilerErrorLine()
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake, extraProject: true);
        Assert.False(fixture.Reference.SelectTargets);
        var invocation = await ExecuteFailure(fixture, MissingName, 1, severalRoots: true);
        Assert.Equal(WorkerBuildOutcome.CompilerFailure, invocation.Outcome);
        Assert.Equal(1, invocation.CompilerExitCode);
        Assert.Contains(MissingName, invocation.Diagnostic.Split(Environment.NewLine));
    }

    [Fact]
    public async Task Execute_FailingRoot_NamesRetainedCompleteLogPaths()
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake, extraProject: true);
        var invocation = await ExecuteFailure(fixture, MissingName, 1, severalRoots: true);
        var directory = fixture.InvocationLogDirectory(invocation.Id);
        Assert.Contains(LogLine(directory, 1), invocation.Diagnostic.Split(Environment.NewLine));
        Assert.DoesNotContain(Path.Combine(directory, "0.out.log"), invocation.Diagnostic);
        var stdout = Path.Combine(directory, "1.out.log");
        var stderr = Path.Combine(directory, "1.err.log");
        Assert.True(File.Exists(stdout));
        Assert.True(File.Exists(stderr));
        Assert.Contains(MissingName, File.ReadAllLines(stdout));
    }

    [Fact]
    public async Task Execute_NonzeroExitWithoutErrorLine_ReturnsLogPaths()
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake);
        var invocation = await ExecuteFailure(fixture, "fake compiler failed without diagnostics", 7);
        Assert.Equal(WorkerBuildOutcome.CompilerFailure, invocation.Outcome);
        Assert.Equal(7, invocation.CompilerExitCode);
        var directory = fixture.InvocationLogDirectory(invocation.Id);
        Assert.Equal("Host observed compiler/build exit failure." + Environment.NewLine + LogLine(directory, 0), invocation.Diagnostic);
        Assert.True(File.Exists(Path.Combine(directory, "0.out.log")));
        Assert.True(File.Exists(Path.Combine(directory, "0.err.log")));
    }

    private static string LogLine(string directory, int index) =>
        $"worker build logs: stdout={Path.Combine(directory, $"{index}.out.log")}; stderr={Path.Combine(directory, $"{index}.err.log")}";

    private static async Task<WorkerBuildInvocation> Execute(WorkerBuildRequestFixture fixture, string line, int exit)
    {
        var launches = 0;
        var host = new WorkerBuildRequestHost(fixture.Reference, storageRoot: fixture.Storage,
            launchOverride: (project, compiler) =>
            {
                Assert.Equal(WorkerBuildRequestFixture.Project, project);
                launches++;
                return FakeCompiler(compiler, $"[Console]::Error.WriteLine('{line.Replace("'", "''")}'); exit {exit}");
            });
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, "restore-test",
            [WorkerBuildRequestFixture.Project], "Debug"), WorkerBuildRequestChannel.ReadIdentity(current), CancellationToken.None);
        fixture.ApplyJournals();
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.Equal(invocation.Outcome, response.Outcome);
        Assert.Equal(invocation.CompilerExitCode, response.CompilerExitCode);
        Assert.True(invocation.CustodyReleased);
        Assert.Single(invocation.Children!);
        Assert.Equal(1, launches);
        fixture.AssertCompilerImages(invocation, Path.GetFileNameWithoutExtension(WorkerShell.Executable));
        return invocation;
    }

    private static async Task<WorkerBuildInvocation> ExecuteFailure(WorkerBuildRequestFixture fixture, string line, int exit, bool severalRoots = false)
    {
        string[] projects = severalRoots
            ? [WorkerBuildRequestFixture.Project, WorkerBuildRequestFixture.OtherProject]
            : [WorkerBuildRequestFixture.Project];
        var launches = new List<string>();
        var host = new WorkerBuildRequestHost(fixture.Reference, storageRoot: fixture.Storage,
            launchOverride: (project, compiler) =>
            {
                launches.Add(project);
                var command = severalRoots && project == WorkerBuildRequestFixture.Project
                    ? "[Console]::WriteLine('Feature -> bin/Debug/net10.0/Feature.dll'); exit 0"
                    : $"[Console]::{(severalRoots ? "Out" : "Error")}.WriteLine('{line.Replace("'", "''")}'); exit {exit}";
                return FakeCompiler(compiler, command);
            });
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, "restore-test",
            projects, "Debug"), WorkerBuildRequestChannel.ReadIdentity(current), CancellationToken.None);
        fixture.ApplyJournals();
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.Equal(invocation.Outcome, response.Outcome);
        Assert.Equal(invocation.CompilerExitCode, response.CompilerExitCode);
        Assert.True(invocation.CustodyReleased);
        Assert.Equal(projects, launches);
        Assert.Equal(projects.Length, invocation.Children!.Count);
        Assert.Equal(invocation.Diagnostic, response.Diagnostic);
        if (severalRoots)
            Assert.Contains(line, response.Diagnostic.Split(Environment.NewLine));
        fixture.AssertCompilerImages(invocation, Path.GetFileNameWithoutExtension(WorkerShell.Executable));
        return invocation;
    }

    private static ProcessStartInfo FakeCompiler(ProcessStartInfo compiler, string command)
    {
        var info = new ProcessStartInfo(WorkerShell.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = compiler.WorkingDirectory
        };
        info.Environment.Clear();
        foreach (var variable in compiler.Environment) info.Environment[variable.Key] = variable.Value;
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }) info.ArgumentList.Add(arg);
        return info;
    }
}
