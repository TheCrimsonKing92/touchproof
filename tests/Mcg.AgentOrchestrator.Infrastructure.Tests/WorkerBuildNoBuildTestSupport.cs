using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class WorkerBuildNoBuildTestSupport
{
    internal const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";

    internal static string PrepareWorkerOutput(MtpTestRunnerScriptTests.ScriptSandbox sandbox, bool keepDeclared = false)
    {
        var assembly = sandbox.CreateManagedAssemblyPlaceholder();
        var declared = Path.GetDirectoryName(assembly)!;
        var marker = System.Text.RegularExpressions.Regex.Match(sandbox.Root.Replace('\\', '/'), @"/\.orchestrator-worktrees/([^/]+)");
        var goal = marker.Success ? marker.Groups[1].Value : "manual";
        var artifacts = Path.Combine(sandbox.LocalApplicationDataRoot, "worker-builds", "goals", goal, "artifacts");
        var output = Path.Combine(artifacts, "bin", "Mcg.AgentOrchestrator.Infrastructure.Tests", "debug");
        Directory.CreateDirectory(output);
        foreach (var file in Directory.GetFiles(declared)) File.Copy(file, Path.Combine(output, Path.GetFileName(file)));
        var detailPath = Path.Combine(output, ".mcg-build-receipt.txt");
        var detail = File.ReadAllText(detailPath);
        var sourceLine = detail.Split('\n').Single(line => line.StartsWith("S\tsource\t", StringComparison.Ordinal));
        detail = detail.Replace(declared + Path.DirectorySeparatorChar, output + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var copiedSourceLine = detail.Split('\n').Single(line => line.StartsWith("S\tsource\t", StringComparison.Ordinal));
        detail = detail.Replace(copiedSourceLine, sourceLine, StringComparison.Ordinal);
        File.WriteAllText(detailPath, detail);
        if (!keepDeclared)
            foreach (var file in Directory.GetFiles(declared).Where(file => Path.GetFileName(file) != "receipt-source.cs")) File.Delete(file);

        var runner = Path.Combine(sandbox.Root, "scripts", "FakeRunner.ps1");
        var script = File.ReadAllText(runner);
        var beforePayload = "    $open = [char]123";
        Assert.Contains(beforePayload, script, StringComparison.Ordinal);
        script = script.Replace(beforePayload, $$"""
                $workerProperty = @($Arguments | Where-Object { $_ -like '-p:ArtifactsPath=*' })
                if ($workerProperty.Count -eq 1) {
                    $targetPath = Join-Path $workerProperty[0].Substring('-p:ArtifactsPath='.Length) 'bin\Mcg.AgentOrchestrator.Infrastructure.Tests\debug\Mcg.AgentOrchestrator.Infrastructure.Tests.dll'
                }
            {{beforePayload}}
            """, StringComparison.Ordinal);
        File.WriteAllText(runner, script);
        File.WriteAllText(Path.Combine(sandbox.Root, ".gitignore"), "bin/\nrunner-arguments.txt*\n");
        File.WriteAllText(Path.Combine(sandbox.Root, "Feature.cs"), "// feature");
        File.WriteAllText(Path.Combine(sandbox.Root, "Dependency.cs"), "// dependency");
        InitializeGit(sandbox.Root);
        Assert.True(WorktreeTreeDigest.TryCompute(sandbox.Root, out var digest, out var failure), failure);
        var receiptPath = Path.Combine(artifacts, "worker-build-receipt.json");
        File.WriteAllText(receiptPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, treeDigest = digest, digestAlgorithm = "wbc1:git-tree", buildOutcome = "success",
            generatedAtUtc = DateTimeOffset.UtcNow, worktreeRoot = sandbox.Root, configuration = "Debug", projects = new[] { Project },
            artifactsPath = artifacts, buildProperties = new { UseArtifactsOutput = "true", ArtifactsPath = artifacts, BuildInParallel = "false" }
        }));
        return receiptPath;
    }

    internal static void AssertRejected(TestChildProcessCapture.Result result)
    {
        Assert.True(result.ExitCode == 24, result.Stdout + result.Stderr);
        var summary = Summary(result);
        Assert.Empty(summary.GetProperty("executedTestNames").EnumerateArray());
        Assert.Empty(summary.GetProperty("trxPaths").EnumerateArray());
    }

    internal static JsonElement Summary(TestChildProcessCapture.Result result)
    {
        const string prefix = "MTP_TERMINAL_SUMMARY ";
        var line = Assert.Single(result.Stdout.Split('\n').Where(line => line.StartsWith(prefix, StringComparison.Ordinal)));
        using var document = JsonDocument.Parse(line[prefix.Length..]);
        return document.RootElement.Clone();
    }

    internal static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);
    internal static string Sha256(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    internal static void InitializeGit(string root)
    {
        foreach (var args in new[]
        {
            new[] { "init", "--initial-branch=fixture" }, new[] { "add", "-A" },
            new[] { "-c", "user.name=Bridge Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=", "commit", "-m", "fixture" }
        })
        {
            var start = StartInfo(root, "git", args);
            foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES" }) start.Environment.Remove(key);
            var result = TestChildProcessCapture.Run(start);
            Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        }
    }

    internal static ProcessStartInfo StartInfo(string root, string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }
}
