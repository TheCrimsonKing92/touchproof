using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: these facts inspect arguments and source without starting a build.
public sealed class WorkerBuildAnalyzerPropertiesTests
{
    [Xunit.Fact]
    public void ExecutorLanePrebuild_InheritsCandidateDiagnosticDefault()
    {
        var lines = File.ReadAllLines(Path.Combine(VerifiedRepositoryRoot.Find(),
            "scripts", "executor", "tools", "Invoke-ExecutorLane.ps1"));
        var line = Assert.Single(lines, line => line.Contains("McgIsolatedArtifactsPath=", StringComparison.Ordinal));

        Assert.Contains(lines, line => line.Contains("Invoke-WorkerBuildDiagnostic.ps1", StringComparison.Ordinal));
        Assert.DoesNotContain("-AnalyzersOn", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RunAnalyzers", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EnforceCodeStyleInBuild", line, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void BuildStartInfo_AppendsAnalyzerPropertiesBeforeIsolatedArguments()
    {
        const string root = @"C:\repo\project";
        const string project = @"src\Fixture.csproj";
        var info = WorkerBuildRequestHost.BuildStartInfo(root, project, "Debug",
            ["--artifacts-path", @"C:\repo\artifacts"], Path.GetTempPath());
        var arguments = info.ArgumentList.ToArray();
        string[] original = ["build", Path.Combine(root, project), "--nologo", "--configuration", "Debug",
            "--verbosity", "minimal", "-maxcpucount:1", "-p:BuildInParallel=false",
            "-p:UseSharedCompilation=false", "-tl:off"];

        Assert.Equal(original, arguments.Take(original.Length));
        var isolatedIndex = Array.IndexOf(arguments, "--artifacts-path");
        Assert.True(isolatedIndex >= original.Length);
        foreach (var property in AcceptanceCheckCommandBuilder.AnalyzersOffBuildProperties)
        {
            Assert.Single(arguments, argument => argument == property);
            Assert.InRange(Array.IndexOf(arguments, property), original.Length, isolatedIndex - 1);
        }
    }

    [Xunit.Fact]
    public void DirectScript_IsolatedArgumentsUseSharedAnalyzerProperties()
    {
        var script = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(),
            "scripts", "Invoke-WorkerBuildCheck.ps1"));
        const string opener = "$isolatedArguments = @(";
        var start = script.IndexOf(opener, StringComparison.Ordinal);
        Assert.True(start >= 0, "The direct build isolated-arguments block is missing.");
        var lines = script[(start + opener.Length)..].Split('\n');
        var end = Array.FindIndex(lines, line => line.TrimStart().StartsWith(')'));
        Assert.True(end >= 0, "The isolated-arguments block is not closed.");
        Assert.Contains("Get-BuildAnalyzerArguments", lines[end], StringComparison.Ordinal);
    }

    internal static void CopyAnalyzerArgumentSource(string sourceRoot, string targetRoot)
    {
        foreach (var relativePath in new[]
        {
            "scripts/BuildAnalyzerArguments.psm1",
            "src/Mcg.AgentOrchestrator.Execution/Processes/BuildAnalyzerArguments.cs"
        })
        {
            var destination = Path.Combine(targetRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(sourceRoot, relativePath), destination);
        }
    }
}
