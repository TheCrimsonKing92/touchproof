using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;
using static WorkerBuildNoBuildTestSupport;

[Xunit.Collection("IsolatedProcessSpawningShardF")]
public sealed class MtpTestRunnerScriptTestsWorkerBuildNoBuildRejection
{
    [Xunit.Theory]
    [Xunit.InlineData("missing", "worker-build-receipt.json")]
    [Xunit.InlineData("scope-metadata", "scope metadata changed")]
    [Xunit.InlineData("malformed", "sanctioned worker output")]
    [Xunit.InlineData("legacy", "sanctioned worker output")]
    [Xunit.InlineData("source", "tree digest is stale")]
    [Xunit.InlineData("project-file", "tree digest is stale")]
    [Xunit.InlineData("referenced-source", "tree digest is stale")]
    [Xunit.InlineData("foreign", "worktree/configuration mismatch")]
    [Xunit.InlineData("configuration", "worktree/configuration mismatch")]
    [Xunit.InlineData("project", "does not cover requested project")]
    [Xunit.InlineData("escape", "outside the sanctioned goal boundary")]
    [Xunit.InlineData("properties", "unsupported output properties")]
    [Xunit.InlineData("tfm", "targetFramework")]
    [Xunit.InlineData("rid", "runtimeIdentifier")]
    [Xunit.InlineData("closure", "checksum mismatch")]
    [Xunit.InlineData("detail-missing", "build receipt is missing")]
    [Xunit.InlineData("ambiguous", "Ambiguous verified no-build outputs")]
    public void RejectsUnboundWorkerOutputBeforeLaunch(string mutation, string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var sandbox = MtpTestRunnerScriptTests.ScriptSandbox.Create("success");
        var receiptPath = PrepareWorkerOutput(sandbox, keepDeclared: mutation == "ambiguous");
        var receipt = JsonNode.Parse(File.ReadAllText(receiptPath))!.AsObject();
        var output = Path.Combine(receipt["artifactsPath"]!.GetValue<string>(), "bin", "Mcg.AgentOrchestrator.Infrastructure.Tests", "debug");
        var detailPath = Path.Combine(output, ".mcg-build-receipt.txt");
        switch (mutation)
        {
            case "missing": File.Delete(receiptPath); break;
            case "scope-metadata":
                Directory.CreateDirectory(Path.Combine(sandbox.Root, ".orchestrator-context"));
                File.WriteAllText(WorkerBuildProjectScope.MetadataPath(sandbox.Root), "{}");
                break;
            case "malformed": File.WriteAllText(receiptPath, "{"); break;
            case "legacy": receipt.Remove("artifactsPath"); receipt.Remove("buildProperties"); break;
            case "source": File.WriteAllText(Path.Combine(sandbox.Root, "Feature.cs"), "// edited"); break;
            case "project-file": File.AppendAllText(Path.Combine(sandbox.Root, Project), "\n<!-- edit -->"); break;
            case "referenced-source": File.WriteAllText(Path.Combine(sandbox.Root, "Dependency.cs"), "// edited"); break;
            case "foreign": receipt["worktreeRoot"] = sandbox.LocalApplicationDataRoot; break;
            case "configuration": receipt["configuration"] = "Release"; break;
            case "project": receipt["projects"] = new JsonArray("Other.csproj"); break;
            case "escape": receipt["artifactsPath"] = sandbox.Root; break;
            case "properties": receipt["buildProperties"]!["UseArtifactsOutput"] = "false"; break;
            case "tfm": File.WriteAllText(detailPath, File.ReadAllText(detailPath).Replace("K\ttargetFramework\tnet10.0", "K\ttargetFramework\tnet9.0", StringComparison.Ordinal)); break;
            case "rid": File.WriteAllText(detailPath, File.ReadAllText(detailPath).Replace("K\truntimeIdentifier\t", "K\truntimeIdentifier\twin-x64", StringComparison.Ordinal)); break;
            case "detail-missing": File.Delete(detailPath); break;
            case "closure": File.AppendAllText(Path.Combine(output, "receipt-source.cs"), "// changed"); break;
            case "ambiguous":
                var payload = Path.Combine(output, "receipt-source.cs");
                File.AppendAllText(payload, "// divergent closure");
                var detail = File.ReadAllText(detailPath);
                var oldHash = detail.Split('\n').Single(line => line.StartsWith($"F\tclosure\t{payload}\t", StringComparison.Ordinal)).Trim().Split('\t')[3];
                File.WriteAllText(detailPath, detail.Replace($"F\tclosure\t{payload}\t{oldHash}", $"F\tclosure\t{payload}\t{Sha256(payload)}", StringComparison.Ordinal));
                break;
        }
        if (mutation is not "missing" and not "malformed") File.WriteAllText(receiptPath, receipt.ToJsonString());
        var result = sandbox.RunPartition("GoalWorktree", dotnetPath: sandbox.RunnerPath, runnerOverride: false);
        AssertRejected(new(result.ExitCode, result.Stdout, result.Stderr));
        Assert.Contains(reason, result.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(sandbox.ArgumentLog), "No rejected output may reach the managed test host.");
    }

    [Xunit.Theory]
    [Xunit.InlineData("closure", "Selected no-build closure changed before copying")]
    [Xunit.InlineData("receipt", "Selected worker build receipt changed before copying")]
    [Xunit.InlineData("source", "Selected worker build identity changed while copying")]
    public void SnapshotRejectsIdentityChangedAfterSelection(string mutation, string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var sandbox = MtpTestRunnerScriptTests.ScriptSandbox.Create("success");
        PrepareWorkerOutput(sandbox);
        var script = Path.Combine(sandbox.LocalApplicationDataRoot, "copy.ps1");
        File.WriteAllText(script, $$"""
            $ErrorActionPreference = 'Stop'
            Import-Module '{{Quote(Path.Combine(sandbox.Root, "scripts", "MtpTestRunner.psm1"))}}' -Force
            $module = Get-Module MtpTestRunner
            & $module {
                $root = '{{Quote(sandbox.Root)}}'
                $run = '{{Quote(sandbox.ResultsRoot)}}'
                $invocation = [pscustomobject]@{ project = '{{Project}}'; executablePathTemplate = 'bin/{projectName}/{configuration}/{projectName}{executableExtension}' }
                $selection = Select-MtpVerifiedBuildOutput -RepositoryRoot $root -Invocation $invocation -Configuration Debug -DotnetPath '{{Quote(sandbox.RunnerPath)}}' -RunDirectory $run
                switch ('{{mutation}}') {
                    'closure' { Add-Content -LiteralPath (Join-Path $selection.Directory 'receipt-source.cs') -Value 'changed after selection' }
                    'receipt' { Add-Content -LiteralPath $selection.WorkerProvenance.Path -Value 'changed after selection' }
                    'source' { Add-Content -LiteralPath (Join-Path $root 'Feature.cs') -Value 'changed after selection' }
                }
                try {
                    Copy-MtpStableNoBuildClosure -SourceDirectory $selection.Directory -PublishedDirectory (Join-Path $run 'copied') -ManagedAssemblyLeaf 'Mcg.AgentOrchestrator.Infrastructure.Tests.dll' -ProjectName 'Mcg.AgentOrchestrator.Infrastructure.Tests' -BuildSelection $selection -RepositoryRoot $root -RunDirectory $run
                    throw 'Copy unexpectedly authorized replaced closure.'
                }
                catch {
                    if ($_.Exception.Message -notlike '*{{reason}}*') { throw }
                    Write-Output 'REJECTED selected closure replacement'
                }
                if (Test-Path (Join-Path $run 'copied')) { throw 'Rejected closure was published.' }
            }
            """);
        var start = sandbox.SandboxPowerShellStartInfo();
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        var result = TestChildProcessCapture.Run(start);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Contains("REJECTED selected closure replacement", result.Stdout, StringComparison.Ordinal);
    }
}
