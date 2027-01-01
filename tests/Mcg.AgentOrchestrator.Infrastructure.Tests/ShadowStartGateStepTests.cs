using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each verifier owns its launcher, lane runner and temporary workspace.
public sealed class ShadowStartGateStepTests : GoalAcceptanceVerifierTestBase
{
    private const string Changed = "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs";
    private const string Pass = "SHADOW_START result=pass assertion=none wall_ms=341 peak_working_set_bytes=789123 first_tick_ms=23 scratch=a path";
    private const string Fail = "SHADOW_START result=fail assertion=startup-first-tick wall_ms=61 peak_working_set_bytes=456789 first_tick_ms=unavailable scratch=a path";
    private const string Name = "live-state shadow start";

    [Theory]
    [InlineData(true, "")]
    [InlineData(true, "SHADOW_START recovery=deferred run_id=abc cleanup_reason=process-group-unconfirmed")]
    [InlineData(false, "")]
    public async Task GateStartsOnceBeforeLanesAndWaitsForReport(bool success, string diagnostics)
    {
        var root = CreateManifestWorkspace("""
            {"version":1,"checks":[
              {"name":"first","type":"command","command":"git","arguments":["diff","--check"]},
              {"name":"second","type":"command","command":"git","arguments":["status","--short"]}
            ]}
            """);
        var release = new TaskCompletionSource<WorkerProcessRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lane = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = new System.Collections.Concurrent.ConcurrentQueue<WorkerProcessDirectRunRequest>();
        try
        {
            var home = Path.Combine(root, "project home");
            Directory.CreateDirectory(home);
            var directory = Path.Combine(root, "candidate output");
            Directory.CreateDirectory(directory);
            var dll = Path.Combine(directory, "Mcg.AgentOrchestrator.App.dll");
            var candidate = Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null);
            File.WriteAllText(dll, "");
            File.WriteAllText(candidate, "");
            var verifier = new GoalAcceptanceVerifier(TestOverrides, (args, _, _) =>
            {
                if (args.SequenceEqual(["git", "diff", "--check"]))
                    lane.TrySetResult(launches.Count == 1 && !release.Task.IsCompleted);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            })
            {
                ShadowStart = new()
                {
                    CandidateDirectoryForTests = directory,
                    Launch = (request, token) =>
                    {
                        launches.Enqueue(request);
                        return release.Task.WaitAsync(token);
                    }
                }
            };
            var gate = verifier.RunAsync(root, changedFiles: [Changed, Changed], projectHomeDirectory: home);
            var first = await Task.WhenAny(lane.Task, gate).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Same(lane.Task, first);
            Assert.True(await lane.Task, "The first lane must observe exactly one pending shadow launch.");
            Assert.False(gate.IsCompleted);
            var request = Assert.Single(launches);
            var scratch = request.Arguments[5];
            Assert.True(Path.IsPathFullyQualified(scratch));
            Assert.False(Path.Exists(scratch));
            Assert.False(scratch.StartsWith(home, StringComparison.OrdinalIgnoreCase));
            Assert.False(scratch.StartsWith(root, StringComparison.OrdinalIgnoreCase));
            Assert.False(home.StartsWith(scratch, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("dotnet", Path.GetFileNameWithoutExtension(request.FileName), ignoreCase: true);
            Assert.Equal(new[] { dll, "shadow-start", "--source", home, "--scratch", scratch,
                "--scratch-retention", "disposable", "--candidate", candidate }, request.Arguments);

            release.SetResult(success ? new(0, Pass, diagnostics) : new(1, "", Fail));
            var result = await gate;
            Assert.Single(launches);
            var check = Assert.Single(result.Checks!, item => item.Name == Name);
            Assert.Equal(success, result.Passed);
            Assert.Equal(success, check.Passed);
            Assert.Contains(success ? Pass : Fail, check.OutputTail);
            if (diagnostics.Length > 0) Assert.Contains(diagnostics, check.OutputTail);
            Assert.Contains(success ? "assertion=none" : "assertion=startup-first-tick", check.ResultSummary);
            Assert.Equal(success ? 341L : 61L, check.DurationMilliseconds);
            Assert.Contains(success ? "wall_ms=341" : "wall_ms=61", check.ResultSummary);
            Assert.Contains(success ? "peak_working_set_bytes=789123" : "peak_working_set_bytes=456789", check.ResultSummary);
        }
        finally
        {
            release.TrySetResult(new(1, "", Fail));
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task UnrelatedPathsSkipLaunchAndCheck()
    {
        var launches = 0;
        var step = new ShadowStartGateStep
        {
            Launch = (_, _) =>
            {
                launches++;
                return Task.FromResult(new WorkerProcessRunResult(0, Pass, ""));
            }
        };
        await using var run = step.Start(["docs/x.md", "README.md"], null, ".", null, TimeSpan.FromMinutes(1), default);
        Assert.Null(await run.CompleteAsync([]));
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(0, "SHADOW_START result=pass")]
    [InlineData(0, Pass + "\n" + Fail)]
    [InlineData(0, Fail)]
    [InlineData(2, Pass)]
    [InlineData(1, Pass)]
    public async Task RejectsInvalidOrContradictoryEvidence(int exit, string report)
    {
        var root = CreateManifestWorkspace("""{"version":1,"checks":[]}""");
        try
        {
            var step = new ShadowStartGateStep
            {
                CandidateDirectoryForTests = root,
                Launch = (_, _) => Task.FromResult(new WorkerProcessRunResult(exit, report, ""))
            };
            var dll = Path.Combine(root, "Mcg.AgentOrchestrator.App.dll");
            File.WriteAllText(dll, "");
            File.WriteAllText(Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null), "");
            await using var run = step.Start([Changed], root, root, null, TimeSpan.FromMinutes(1), default);
            var check = await run.CompleteAsync([]);
            Assert.NotNull(check);
            Assert.False(check.Passed);
            Assert.Equal(Name, check.Name);
            Assert.Contains(report, check.OutputTail);
        }
        finally { DeleteDirectoryWithRetry(root); }
    }
}
