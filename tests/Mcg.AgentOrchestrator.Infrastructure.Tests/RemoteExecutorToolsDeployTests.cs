using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class RemoteExecutorToolsDeployTests
{
    private static readonly RemoteLaneExecutorEntry Entry = new("one", 60, "ssh", "runner", "admin", RunRoot: "D:/runner");
    private static readonly ExecutorToolsSource Source = new(new string('a', 40), "C:/fixture/tools-staging-B", "B");

    [Fact]
    public void DeployUsesAdminCopyThenBoundedSwapAndReturnsReceipt()
    {
        var calls = new List<string[]>();
        var directories = new List<string>();
        var bounds = new List<TimeSpan>();
        byte[]? uploaded = null;
        string? keepAliveScript = null;
        var deploy = Create((args, directory, bound, token) =>
        {
            calls.Add(args);
            directories.Add(directory);
            bounds.Add(bound);
            if (calls.Count == 2) uploaded = File.ReadAllBytes(Path.Combine(directory, args[^2]));
            if (calls.Count == 5) keepAliveScript = File.ReadAllText(Path.Combine(directory, args[^2]));
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0,
                calls.Count == 6 ? "{\"outcome\":\"unchanged\"}" : "{\"previous\":\"A\",\"backup\":\"tools.bak-x\",\"readback\":\"B\"}"));
        });
        var result = deploy.Deploy(Entry, Source, "tools.bak-x");
        Assert.Equal(new ExecutorToolsDeployResult("deployed", null, "A", "B", "tools.bak-x", null,
            SshdKeepAlive: new("unchanged")), result);
        Assert.Equal(6, calls.Count);
        var name = calls[1][^2];
        var attempt = Path.GetFileNameWithoutExtension(name);
        Assert.Matches("^tools-deploy-[a-f0-9]{32}$", attempt);
        Assert.Equal(new[] { SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", "-r", Source.Folder, $"admin:D:/runner/{attempt}.staging" }, calls[0]);
        Assert.Equal(new[] { SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", name, $"admin:D:/runner/{name}" }, calls[1]);
        Assert.Equal(new[] { SshRemoteLaneExecutor.SshPath, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "admin",
            "powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $"\"D:/runner/{name}\"" }, calls[2]);
        Assert.Equal(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(
            RemoteExecutorToolsDeploy.Script(Entry.RunRoot!, attempt, Source.Digest, "tools.bak-x"))), uploaded!);
        var script = Encoding.UTF8.GetString(uploaded!);
        foreach (var text in new[] { "'tools.bak-x'", "$expected = 'B'", "runner-state.json",
            "Get-ExecutorToolsDigest.ps1", "Set-ScriptSet $bak $tools", "[IO.File]::WriteAllBytes($manifest, $original)",
            "$files.Name -notcontains $file.Name", "finally", "Remove-Attempt" })
            Assert.Contains(text, script);
        Assert.True(script.IndexOf("if ($staged -ne $expected)", StringComparison.Ordinal) <
            script.IndexOf("Copy-Item -LiteralPath $tools", StringComparison.Ordinal));
        Assert.Equal(RemoteExecutorToolsDeploy.CleanupScript(Entry.RunRoot!, attempt),
            Encoding.Unicode.GetString(Convert.FromBase64String(calls[3][^1])));
        var keepAliveName = calls[4][^2];
        Assert.Matches(@"^sshd-keepalive-[a-f0-9]{32}\.ps1$", keepAliveName);
        Assert.Equal(new[] { SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", keepAliveName, $"admin:D:/runner/{keepAliveName}" }, calls[4]);
        Assert.Equal(new[] { SshRemoteLaneExecutor.SshPath, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "admin",
            "powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $"\"D:/runner/{keepAliveName}\"" }, calls[5]);
        Assert.Equal(ExecutorSshdKeepAliveScript.Script, keepAliveScript);
        Assert.Equal(new[] { TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2) }, bounds);
        Assert.False(Directory.Exists(directories[0]));
        Assert.False(Directory.Exists(directories[4]));
    }

    [Theory]
    [InlineData("D:/runner")]
    [InlineData("D:/Executor roots/検証 runner")]
    public void ActualUploadedScriptUsesBoundedProductionCommands(string runRoot)
    {
        if (!OperatingSystem.IsWindows()) return;
        var commands = new List<string[]>();
        var composed = new List<string>();
        var deploy = Create((args, directory, _, _) =>
        {
            commands.Add(args);
            var startInfo = GoalAcceptanceVerifierCaptureCustody.BuildAcceptanceProcessStartInfo(args, directory,
                @"\\.\pipe\mcg-acceptance-stdout-01234567890123456789012345678901",
                @"\\.\pipe\mcg-acceptance-stderr-01234567890123456789012345678901");
            Assert.Equal(args[0], startInfo.FileName);
            Assert.Empty(startInfo.Arguments);
            Assert.Equal(args.Skip(1), startInfo.ArgumentList);
            composed.Add(string.Join(' ', new[] { startInfo.FileName }.Concat(startInfo.ArgumentList)
                .Select(OwnedProcessGroup.QuoteCommandArgument)));
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0,
                commands.Count == 6 ? "{\"outcome\":\"applied\"}" : "{\"readback\":\"B\"}"));
        });
        var result = deploy.Deploy(Entry with { RunRoot = runRoot }, Source with { Folder = "C:/Main tools/検証/tools-staging-B" }, "tools.bak-x");
        Assert.Equal("deployed", result.Outcome); // Fails against the former oversized inline script transport.
        Assert.Equal(new ExecutorSshdKeepAliveResult("applied"), result.SshdKeepAlive);
        Assert.Equal(6, composed.Count);
        // Keep the remote cmd transport bound even though the local check now launches directly.
        Assert.All(composed, command => Assert.InRange(command.Length, 1, 8191));
        Assert.Equal(SshRemoteLaneExecutor.ScpPath, commands[0][0]);
        Assert.StartsWith(OwnedProcessGroup.QuoteCommandArgument(SshRemoteLaneExecutor.ScpPath), composed[0]);
        Assert.Contains("-File", commands[2]);
        Assert.DoesNotContain("-EncodedCommand", commands[2]);
        Assert.Contains("-File", commands[5]);
        Assert.DoesNotContain("-EncodedCommand", commands[5]);
    }

    [Theory]
    [InlineData("upload", 1, false, "", "transport_failed")]
    [InlineData("run", 255, false, "", "transport_failed")]
    [InlineData("run", 0, true, "{\"outcome\":\"applied\"}", "transport_failed")]
    [InlineData("run", 0, false, "", "transport_failed")]
    [InlineData("throw", 0, false, "", "transport_failed")]
    [InlineData("run", 1, false, "{\"outcome\":\"applied\"}", "invalid_response")]
    [InlineData("run", 0, false, "not JSON", "invalid_response")]
    [InlineData("run", 0, false, "{\"outcome\":\"failed\",\"reason\":\"unknown\"}", "invalid_response")]
    [InlineData("run", 0, false, "{\"outcome\":\"failed\",\"reason\":\"validation_failed\"}", "validation_failed")]
    public void KeepAliveFailurePreservesDeployedReceipt(string stage, int exit, bool timedOut, string output, string reason)
    {
        var calls = new List<(string[] Args, TimeSpan Bound)>();
        var deploy = Create((args, _, bound, _) =>
        {
            calls.Add((args, bound));
            return calls.Count switch
            {
                3 => Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "{\"previous\":\"A\",\"readback\":\"B\"}")),
                5 when stage == "upload" => Task.FromResult(new GoalAcceptanceVerifier.CommandResult(exit, output, timedOut)),
                6 when stage == "throw" => throw new IOException("Keep-alive fixture transport failure"),
                6 when stage == "run" => Task.FromResult(new GoalAcceptanceVerifier.CommandResult(exit, output, timedOut)),
                _ => Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""))
            };
        });

        Assert.Equal(new ExecutorToolsDeployResult("deployed", null, "A", "B", null, null,
            SshdKeepAlive: new("failed", reason)), deploy.Deploy(Entry, Source, "tools.bak-x"));
        Assert.Equal(stage == "upload" ? 0 : 1, calls.Skip(4).Count(call => call.Args.Contains("-File")));
        var cleanups = calls.Skip(4).Where(call => call.Args.Contains("-EncodedCommand")).ToArray();
        if (reason == "validation_failed") Assert.Empty(cleanups);
        else
        {
            var cleanup = Assert.Single(cleanups);
            Assert.Equal("admin", cleanup.Args[5]);
            Assert.Equal(TimeSpan.FromSeconds(30), cleanup.Bound);
            var command = Encoding.Unicode.GetString(Convert.FromBase64String(cleanup.Args[^1]));
            Assert.Contains(calls[4].Args[^2], command);
            Assert.Contains(@"\Asshd-keepalive-[a-f0-9]{32}\.ps1\z", command);
        }
    }

    [Theory]
    [InlineData(0, false, "{\"readback\":\"C\"}", "readback-mismatch")]
    [InlineData(0, false, "{\"error\":\"runner-busy\"}", "remote-runner-busy")]
    [InlineData(0, false, "{\"error\":\"staged-digest-mismatch\"}", "remote-staged-digest-mismatch")]
    [InlineData(0, false, "{\"error\":\"backup-exists\"}", "remote-backup-exists")]
    [InlineData(0, false, "{\"error\":\"swap-failed\"}", "remote-swap-failed")]
    [InlineData(255, false, "{}", "unreachable")]
    [InlineData(0, false, "", "unreachable")]
    [InlineData(-1, true, "", "timed-out")]
    [InlineData(1, false, "{}", "remote-exit-1")]
    [InlineData(0, false, "not-json", "output-unparsable")]
    [InlineData(0, false, "{}", "output-unparsable")]
    public void SwapFailureSignalsRetainSpecificReasons(int exit, bool timedOut, string output, string reason)
    {
        var calls = 0;
        var deploy = Create((_, _, _, _) => Task.FromResult(++calls == 3
            ? new GoalAcceptanceVerifier.CommandResult(exit, output, timedOut) { Stderr = "fixture-error" }
            : new GoalAcceptanceVerifier.CommandResult(0, "")));
        var result = deploy.Deploy(Entry, Source, "tools.bak-x");
        Assert.Equal(4, calls);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Equal("fixture-error", result.ErrorTail);
        Assert.Null(result.SshdKeepAlive);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void CopyFailureNeverRunsSwapAndCleansPartialUpload(int failAt, bool timeout)
    {
        var calls = new List<string[]>();
        var deploy = Create((args, _, _, _) =>
        {
            calls.Add(args);
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(calls.Count == failAt ? 1 : 0, "", calls.Count == failAt && timeout));
        });
        Assert.Equal(failAt == 1 ? "copy-failed" : "script-copy-failed", deploy.Deploy(Entry, Source, "tools.bak-x").Reason);
        Assert.Equal(failAt + 1, calls.Count);
        Assert.DoesNotContain(calls, args => args.Contains("-File"));
        Assert.Equal("-EncodedCommand", calls[^1][^2]);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void ThrownTransportMapsToTransportError(int throwAt, bool asynchronous)
    {
        var calls = 0;
        var deploy = Create((_, _, _, _) => ++calls != throwAt
            ? Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""))
            : asynchronous ? Task.FromException<GoalAcceptanceVerifier.CommandResult>(new IOException("fixture")) : throw new IOException("fixture"));
        Assert.Equal("transport-error", deploy.Deploy(Entry, Source, "tools.bak-x").Reason);
        Assert.Equal(throwAt + 1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupFailureCannotReportSuccessOrErasePrimaryFailure(bool primaryFailed)
    {
        var calls = 0;
        var result = Create((_, _, _, _) => Task.FromResult(++calls == 4
            ? new GoalAcceptanceVerifier.CommandResult(255, "")
            : new GoalAcceptanceVerifier.CommandResult(0, primaryFailed ? "{\"error\":\"swap-failed\",\"backup\":\"tools.bak-x\"}" : "{\"readback\":\"B\",\"backup\":\"tools.bak-x\"}")))
            .Deploy(Entry, Source, "tools.bak-x");
        Assert.Equal(4, calls);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(primaryFailed ? "remote-swap-failed" : "cleanup-failed", result.Reason);
        Assert.Equal("tools.bak-x", result.Backup);
        Assert.Contains("cleanup-failed", result.Detail);
        Assert.Null(result.SshdKeepAlive);
    }

    [Theory]
    [InlineData("D:/runner/../other")]
    [InlineData("D:/runner%SECRET%")]
    [InlineData("D:/runner\" & whoami")]
    public void UnsafeRootFailsBeforeAnyTransfer(string path)
    {
        var calls = 0;
        var result = Create((_, _, _, _) => { calls++; return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "")); })
            .Deploy(Entry with { RunRoot = path }, Source, "tools.bak-x");
        Assert.Equal("unsafe-path", result.Reason);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("failed")]
    public void ManifestReadRemovesStaleDataAndValidatesNewFile(string mode)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var digest = new string('a', 64);
            var path = Path.Combine(root, ExecutorToolsDigest.ManifestFileName);
            File.WriteAllText(path, JsonSerializer.Serialize(new { digest }));
            var calls = new List<(string[] Args, string Directory, TimeSpan Bound, CancellationToken Token, bool Stale)>();
            var deploy = Create((args, directory, bound, token) =>
            {
                calls.Add((args, directory, bound, token, File.Exists(path)));
                if (mode != "missing") File.WriteAllText(path, mode == "invalid" ? "broken" : JsonSerializer.Serialize(new { digest }));
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(mode == "failed" ? 255 : 0, ""));
            });
            Assert.Equal(mode == "valid" ? digest : null, deploy.ReadDeployedDigest(Entry, root));
            // Assert outside the transport: the reader deliberately catches callback exceptions.
            var call = Assert.Single(calls);
            Assert.Equal(new[] { SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", "admin:D:/runner/tools-digest.json", "tools-digest.json" }, call.Args);
            Assert.Equal(root, call.Directory);
            Assert.Equal(TimeSpan.FromSeconds(30), call.Bound);
            Assert.Equal(CancellationToken.None, call.Token);
            Assert.False(call.Stale);
        }
        finally { Directory.Delete(root, true); }
    }

    private static RemoteExecutorToolsDeploy Create(Func<string[], string, TimeSpan, CancellationToken,
        Task<GoalAcceptanceVerifier.CommandResult>> transport) => new(transport, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
}
