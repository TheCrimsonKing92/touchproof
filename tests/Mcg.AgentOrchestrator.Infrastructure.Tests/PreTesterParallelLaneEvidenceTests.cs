using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using CommandResult = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.CommandResult;
using Scenario = ConductorDriverTestsPreTesterDeferredEvidenceExitNotes.Scenario;

// Parallel-safe: each case owns its build artifacts, permit pool, receipts, and injected executor.
public sealed class PreTesterParallelLaneEvidenceTests
{
    private const string Project = "tests/Fixture.Tests/Fixture.Tests.csproj";
    private const int MaxConcurrentShards = 2;
    private const string InfrastructureProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string ShardProbeProject = "Mcg.AgentOrchestrator.RealProcessShardProbe";
    private const string Alpha = "DeferredAlphaTests";
    private const string Beta = "DeferredBetaTests";
    private const string Gamma = "DeferredGammaTests";

    [Fact]
    public void OverBoundSerialSelectionLaunchesTwoShortFilters()
    {
        using var scenario = CreateRoutingScenario(includeGamma: true);
        var settings = RoutingSettings();
        string? launchedRequest = null;
        var driver = RoutingDriver(scenario, settings, seconds: [60, 30, 25]);
        driver.PreTesterLaunchRequestProbe = (request, _) => launchedRequest = request;

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.NotNull(launchedRequest);
        var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(
            driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(scenario.Goal.Id.Value));
        Assert.Equal(launchedRequest, attempt.FocusedEvidenceRequest);
        Assert.Empty(scenario.ExitNotes());
        var note = Assert.Single(RouteNotes(scenario));
        Assert.Contains("route=parallel-lanes lanes=2", note, StringComparison.Ordinal);
        Assert.Contains("serial_predicted_seconds=115", note, StringComparison.Ordinal);
        Assert.Contains("slowest_lane_predicted_seconds=60", note, StringComparison.Ordinal);
        Assert.Contains("bound_seconds=100", note, StringComparison.Ordinal);
        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(launchedRequest, settings, scenario.Worktree,
            out var checks, out _, out var rejection), rejection.Detail);
        Assert.Collection(checks,
            check => Assert.Contains(Alpha, check.Name, StringComparison.Ordinal),
            check =>
            {
                Assert.Contains(Beta, check.Name, StringComparison.Ordinal);
                Assert.Contains(Gamma, check.Name, StringComparison.Ordinal);
            });
    }

    [Theory]
    [InlineData(101, 50, "slowest_lane_predicted_seconds=101")]
    [InlineData(null, null, "lane_prediction=unavailable reason=history-empty")]
    [InlineData(60, null, "lane_prediction=unavailable reason=history-incomplete")]
    public void UnfitOrUnpredictableParallelSelectionTakesTesterRoute(int? alpha, int? beta, string detail)
    {
        using var scenario = CreateRoutingScenario();
        var driver = RoutingDriver(scenario, RoutingSettings(), seconds: [alpha, beta]);
        var launches = 0;
        driver.PreTesterLaunchRequestProbe = (_, _) => launches++;

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(0, launches);
        Assert.Empty(RouteNotes(scenario));
        var note = Assert.Single(scenario.ExitNotes());
        Assert.Contains("exit=predicted-over-bound", note, StringComparison.Ordinal);
        Assert.Contains("route=tester-focused-tests full-gate-backstop", note, StringComparison.Ordinal);
        Assert.Contains(detail, note, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void PublishedParallelResultIsReconciledAfterDurationHistoryChanges()
    {
        using var scenario = CreateRoutingScenario(includeGamma: true);
        var settings = RoutingSettings();
        var launches = new List<ConductorParallelAcceptanceAttempt>();
        var driver = RoutingDriverWithHolder(scenario, settings, launches);
        var launchRequests = new List<string>();
        driver.PreTesterLaunchRequestProbe = (request, _) => launchRequests.Add(request);
        var seconds = new int?[] { 60, 30, 25 };
        driver.PreTesterSerialCostInputs = (_, _) => CostInputs(seconds);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        var original = Assert.Single(launches);
        Assert.Single(RouteNotes(scenario));
        // Beta becomes the largest class, so a fresh packing would put it in the first lane.
        seconds = [25, 60, 30];
        var request = Assert.IsType<string>(original.FocusedEvidenceRequest);
        var artifact = new ConductorParallelAcceptanceRunArtifact("focused-evidence", null, null, null, null,
            null, original.BranchHeadSha, original.MainHeadSha, null, null,
            FocusedEvidence: ConductorDriverTests.PassingPreReviewEvidence(request));
        File.WriteAllText(original.ResultPath, JsonSerializer.Serialize(artifact, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(original.ExitCodePath, "0");

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Single(launches);
        Assert.Equal(request, Assert.Single(launchRequests));
        Assert.Single(RouteNotes(scenario));
        Assert.Empty(scenario.ExitNotes());
        var reconciled = Assert.IsType<ConductorParallelAcceptanceAttempt>(
            driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(scenario.Goal.Id.Value));
        Assert.Equal(original.AttemptId, reconciled.AttemptId);
        Assert.Equal(request, reconciled.FocusedEvidenceRequest);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, reconciled.Outcome);
        Assert.NotNull(reconciled.ReconciledAt);
    }

    [Fact]
    public void TwoOverdueAttemptsBlockAnOtherwiseAdmissibleParallelSelection()
    {
        using var scenario = CreateRoutingScenario();
        var settings = RoutingSettings();
        var launches = new List<ConductorParallelAcceptanceAttempt>();
        var driver = RoutingDriverWithHolder(scenario, settings, launches);
        driver.PreTesterSerialCostInputs = (_, _) => CostInputs([60, 50]);
        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);
        var original = Assert.Single(launches);
        var routesBeforeRetry = RouteNotes(scenario).Count();
        Assert.Equal(1, routesBeforeRetry);
        SeedOverdue(original, original.AttemptId, original.MetadataPath);
        SeedOverdue(original, "earlier-overdue", Path.Combine(Path.GetDirectoryName(original.MetadataPath)!, "earlier-overdue.attempt.json"));

        driver.PreTesterSerialCostInputs = (_, _) => throw new InvalidOperationException("The overdue exit must precede cost evaluation.");
        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Single(launches);
        Assert.Equal(routesBeforeRetry, RouteNotes(scenario).Count());
        Assert.Contains("exit=repeated-overdue", Assert.Single(scenario.ExitNotes()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GateShardResultsOverrideDoesNotCreateAFocusedLaneTempRoot()
    {
        var project = $"tests/{InfrastructureProjectName}/{InfrastructureProjectName}.csproj";
        using var fixture = new LaneFixture(project);
        var token = TestContext.Current.CancellationToken;
        await using var owner = AcceptanceExecutionOwners.CreateAttempt(fixture.Root, cancellationToken: token,
            options: new(ResultsPrefix: Path.Combine(fixture.Root, "results", "gate")));
        var overrides = fixture.Overrides(1);
        var verifier = new GoalAcceptanceVerifier(
            new GoalAcceptanceVerifier(new CrosswalkExecutableResolver(), overrides),
            (IAcceptanceRunExecutionContext)owner);
        var check = AcceptanceLaneMembership.BuildInfrastructureShardCheck(new Check
        {
            Name = DeclaredTestProjectCatalog.InfrastructureCheck,
            Project = project,
            Type = "dotnet-test",
            Runner = "mtp"
        }, new("Temp scope probe", "FullyQualifiedName~TempScopeProbeTests"));
        Assert.True(GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _));
        // Pre-complete the build. A missing fixture assembly lets the real host launch without running tests.
        var buildPhase = fixture.PreparedBuild(overrides);
        var resultsDirectory = Path.Combine(fixture.Root, "gate-shard-results");

        var (result, _) = await verifier.RunCheckWithPartitionVerdictCacheAsync(check, null, fixture.Root, null,
            stableSlotIndex: null, stableSlotLease: null, buildPhase, token, testResultsDirectoryOverride: resultsDirectory);

        Assert.NotNull(result.ChildProcessId);
        Assert.True(Directory.Exists(resultsDirectory));
        // Setting the focused TEMP, TMP and TMPDIR overrides creates this directory before starting the host.
        Assert.False(Directory.Exists(Path.Combine(resultsDirectory, "tmp")));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task OverlappingFocusedHostsObserveDistinctTempRoots()
    {
        var project = $"tests/{ShardProbeProject}/{ShardProbeProject}.csproj";
        using var fixture = new LaneFixture(project);
        var token = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateOwner(token);
        var overrides = fixture.Overrides(MaxConcurrentShards);
        var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifier(new CrosswalkExecutableResolver(), overrides), owner);
        var buildPhase = fixture.PreparedBuild(overrides);
        var stagedAssemblyDirectory = StageShardProbe(buildPhase.BuildEnvironment!.ArtifactsPath);
        var probes = Directory.CreateDirectory(Path.Combine(fixture.Root, "focused-lane-temp-probe")).FullName;
        File.WriteAllText(Path.Combine(stagedAssemblyDirectory, "focused-lane-temp-probe-path.txt"), probes);
        var checks = new[] { "ShardProbeAlphaTests", "ShardProbeBetaTests" }.Select(name => new Check
        {
            Name = name,
            Project = project,
            Type = "dotnet-test",
            Runner = "mtp",
            Arguments = ["--filter", $"FullyQualifiedName~{name}"]
        }).ToArray();

        var batch = await verifier.RunCheckBatchAsync(checks, null, fixture.Root, null,
            stableSlotIndex: null, stableSlotLease: null, buildPhase, MaxConcurrentShards, token, continueAfterFailure: true);

        Assert.Equal(checks.Select(check => check.Name), batch.Results.Select(result => result.Name));
        var roots = new List<string>();
        foreach (var result in batch.Results)
        {
            // Each probe can pass only after its peer has also started and written a snapshot.
            Assert.True(result.Passed, $"{result.Name}: exit={result.ExitCode}; {result.OutputTail}");
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(1, result.ExecutedTestCount);
            var snapshotPath = Path.Combine(probes, result.Name + ".json");
            Assert.True(File.Exists(snapshotPath), $"{result.Name} passed without publishing its temp-root snapshot at '{snapshotPath}'.");
            var snapshot = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(snapshotPath))!;
            var root = Assert.IsType<string>(snapshot["TEMP"]);
            Assert.DoesNotContain(root, roots, StringComparer.OrdinalIgnoreCase);
            roots.Add(root);
            Assert.Equal(root, snapshot["TMP"]);
            Assert.Equal(root, snapshot["TMPDIR"]);
            var laneDirectory = Path.GetDirectoryName(Assert.Single(result.TestResultPaths!))!;
            Assert.Equal(Path.Combine(laneDirectory, "tmp"), root);
            Assert.True(Directory.Exists(root));
        }
    }

    private static string StageShardProbe(string artifactsPath)
    {
        var assembly = ShardProbeProject + ".dll";
        var source = FixtureProbeLocator.FindDirectory(typeof(PreTesterParallelLaneEvidenceTests), ShardProbeProject,
            assembly, ShardProbeProject + ".runtimeconfig.json", ShardProbeProject + ".deps.json")
            ?? throw new FileNotFoundException($"Missing prebuilt MTP fixture {assembly}.");
        var destination = Path.Combine(artifactsPath, "bin");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return destination;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 2)]
    public async Task UnleasedBatchBuildsOnceAndReturnsOrderedResults(int permits, int expectedPeak)
    {
        using var fixture = new LaneFixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var permitWait = Signal();
        var started = Channel.CreateUnbounded<int>();
        var release = LaneFixture.Checks.Select(_ => Signal()).ToArray();
        var buildStarted = Signal();
        var releaseBuild = Signal();
        var outputs = new ConcurrentDictionary<int, (string Results, string Trx)>();
        var buildCount = 0;
        var buildFinished = false;
        var active = 0;
        var peak = 0;
        var countLock = new object();
        await using var owner = fixture.CreateOwner(cancellation.Token);
        var testOverrides = fixture.Overrides(permits);
        testOverrides.OnShardPermitWaitingForTests = _ => permitWait.TrySetResult();
        var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifier(testOverrides, Run), owner);

        async Task<CommandResult> Run(string[] args, string _, CancellationToken token)
        {
            if (args[1] == "build")
            {
                Assert.Contains(Project, args);
                Interlocked.Increment(ref buildCount);
                buildStarted.TrySetResult();
                await releaseBuild.Task.WaitAsync(token);
                Volatile.Write(ref buildFinished, true);
                return new(0, "Build succeeded.");
            }

            Assert.True(Volatile.Read(ref buildFinished));
            var index = Array.FindIndex(LaneFixture.Checks, check => args.Any(arg =>
                arg.Contains(check.Name, StringComparison.Ordinal)));
            Assert.InRange(index, 0, release.Length - 1);
            var directory = Assert.IsType<string>(AcceptanceLaneResultsDirectory.FromArguments(args));
            Assert.True(outputs.TryAdd(index, (directory, args[Array.IndexOf(args, "--report-trx-filename") + 1])));
            lock (countLock)
            {
                active++;
                peak = Math.Max(peak, active);
            }
            Assert.True(started.Writer.TryWrite(index));
            try
            {
                await release[index].Task.WaitAsync(token);
                return new(index == 1 ? 2 : 0, index == 1 ? "Test failed." : "Test passed.");
            }
            finally
            {
                lock (countLock) active--;
            }
        }

        var run = fixture.RunBatch(verifier, cancellation.Token);
        try
        {
            await WaitFor(buildStarted.Task, "shared project build starts");
            releaseBuild.SetResult();
            var first = await ReadStart("first lane starts");
            if (permits == 1)
            {
                await WaitFor(permitWait.Task, "a second lane waits on the shared permit pool");
                release[first].SetResult();
                await ReadStart("a follower acquires the released permit");
            }
            else
            {
                var second = await ReadStart("second lane starts while the first is held");
                release[Math.Max(first, second)].SetResult();
                await ReadStart("third lane starts after the higher plan index completes");
            }
            foreach (var gate in release) gate.TrySetResult();
            await WaitFor(run, "focused batch drains");
            var result = await run;
            Assert.Equal(1, buildCount);
            Assert.Equal(expectedPeak, peak);
            Assert.Equal(LaneFixture.Checks.Select(check => check.Name), result.Results.Select(check => check.Name));
            Assert.Equal(new[] { true, false, true }, result.Results.Select(check => check.Passed));
            Assert.Equal(release.Length, outputs.Values.Select(output => output.Results).Distinct().Count());
            Assert.Equal(release.Length, outputs.Values.Select(output => Path.Combine(output.Results, output.Trx)).Distinct().Count());
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await WaitFor(run, "cancelled focused batch drains"); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        async Task<int> ReadStart(string missingEvent)
        {
            var reading = started.Reader.ReadAsync(cancellation.Token).AsTask();
            await WaitFor(reading, missingEvent);
            return await reading;
        }
    }

    [Fact]
    public async Task FailedSharedBuildReturnsEveryResultWithoutLaunchingTestHosts()
    {
        using var fixture = new LaneFixture();
        var token = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateOwner(token);
        var builds = 0;
        var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifier(fixture.Overrides(2), (args, _, _) =>
        {
            Assert.Equal("build", args[1]);
            Interlocked.Increment(ref builds);
            return Task.FromResult(new CommandResult(1, "Build failed."));
        }), owner);

        var result = await fixture.RunBatch(verifier, token);

        Assert.Equal(1, builds);
        Assert.Equal(LaneFixture.Checks.Select(check => check.Name), result.Results.Select(check => check.Name));
        Assert.All(result.Results, check => Assert.False(check.Passed));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Scenario CreateRoutingScenario(bool includeGamma = false)
    {
        var declared = includeGamma ? $"{Alpha}, {Beta}, {Gamma}" : $"{Alpha}, {Beta}";
        var scenario = new Scenario($"deferred naming {declared}", InfrastructureProjectName, Alpha);
        foreach (var name in includeGamma ? new[] { Beta, Gamma } : [Beta])
            File.WriteAllText(Path.Combine(scenario.Worktree, "tests", InfrastructureProjectName, $"{name}.cs"),
                $"public class {name} {{ [Xunit.Fact] public void Runs() {{}} }}");
        return scenario;
    }

    private static AcceptanceGateEngineSettings RoutingSettings() => AcceptanceGateEngineSettings.Parse($$"""
        {
          "engine": {
            "maxConcurrentShards": {{MaxConcurrentShards}},
            "mtpInvocations": [{
              "project": "tests/{{InfrastructureProjectName}}/{{InfrastructureProjectName}}.csproj",
              "executablePathTemplate": "bin/{projectName}{executableExtension}",
              "arguments": ["{executable}", "--no-ansi"]
            }]
          }
        }
        """);

    private static ConductorDriver RoutingDriver(Scenario scenario, AcceptanceGateEngineSettings settings, int?[] seconds)
    {
        var driver = scenario.Driver(request => new(request, true, true, "passed", []), _ => { }, settings);
        driver.PreTesterSerialCostInputs = (_, _) => CostInputs(seconds);
        return driver;
    }

    private static ConductorDriver RoutingDriverWithHolder(Scenario scenario, AcceptanceGateEngineSettings settings,
        List<ConductorParallelAcceptanceAttempt> launches)
    {
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(scenario.Root, "attempts"),
            TrunkBranchName.Default, isProcessAlive: processId => processId == 7103,
            launchOwnedProcess: launch =>
            {
                launches.Add(launch.Attempt);
                return new(7103);
            }, acquireStableSlotLease: (_, _) => null);
        var driver = ConductorDriverTests.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getPreReviewEvidenceContext: _ => ConductorDriverTests.NoPreReviewContext(scenario.Candidate),
            getFindingEvidenceEngineSettings: _ => settings,
            focusedEvidenceAttemptCoordinator: coordinator,
            runFocusedEvidence: (_, _) => throw new InvalidOperationException("The injected holder owns the attempt."),
            dispatchAndStart: _ => DispatchStartOutcome.Started(),
            recordTaskNote: (goal, task, note) => scenario.Kernel.RecordTaskNote(goal, task, note),
            executionDirectory: scenario.Root);
        driver.OverrideDeveloperCompletionStructuralPreflightForTests(
            _ => new DeveloperCompletionStructuralFindings(false, "clean"), TimeSpan.FromSeconds(5));
        driver.PreTesterRecorder = new(
            (goal, task, entry, note) => scenario.Kernel.RecordFindingEvidenceRequest(goal, task, entry, note),
            (goal, task, entry, note) => scenario.Kernel.RecordFindingEvidenceRun(goal, task, entry, note));
        return driver;
    }

    private static PreTesterSerialEvidenceCostGuard.Inputs CostInputs(int?[] seconds)
    {
        var medians = new Dictionary<string, double>();
        if (seconds[0] is { } alpha) medians.Add(Alpha, alpha);
        if (seconds[1] is { } beta) medians.Add(Beta, beta);
        if (seconds.Length > 2 && seconds[2] is { } gamma) medians.Add(Gamma, gamma);
        return new(medians, 60, new(40, 15, 5));
    }

    private static IEnumerable<string> RouteNotes(Scenario scenario) => scenario.Goal.Timeline
        .Where(evt => evt.TaskId == scenario.Developer.Id && evt.Kind == ProgressKind.TaskNote &&
            evt.Message.StartsWith("pre-tester-deferred-evidence route: ", StringComparison.Ordinal))
        .Select(evt => evt.Message);

    private static void SeedOverdue(ConductorParallelAcceptanceAttempt original, string id, string path)
    {
        var overdue = original with
        {
            AttemptId = id,
            MetadataPath = path,
            StartedAt = id == original.AttemptId ? original.StartedAt : original.StartedAt.AddMinutes(-1),
            CompletedAt = original.StartedAt,
            ReconciledAt = original.StartedAt,
            Outcome = ConductorParallelAcceptanceAttemptOutcome.Cancelled,
            Detail = "focused-evidence-overdue elapsed=101s bound=100s"
        };
        File.WriteAllText(path, JsonSerializer.Serialize(overdue, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static async Task WaitFor(Task task, string missingEvent)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken); }
        catch (TimeoutException) { Assert.Fail($"Timed out waiting for {missingEvent}."); }
    }

    private sealed class LaneFixture : IDisposable
    {
        private readonly string _root = InfrastructureTestSupport.CreateTempDirectory();
        internal string Root => _root;

        internal static readonly Check[] Checks = Enumerable.Range(0, 3)
            .Select(index => new Check
            {
                Name = $"FixtureLane{index}Tests",
                Project = Project,
                Type = "dotnet-test",
                Runner = "mtp",
                Arguments = ["--filter", $"FullyQualifiedName~FixtureLane{index}Tests"]
            }).ToArray();

        internal LaneFixture(string project = Project)
        {
            Directory.CreateDirectory(Path.Combine(_root, "config"));
            File.WriteAllText(Path.Combine(_root, "config", "acceptance-manifest.json"), $$"""
                {
                  "version": 1,
                  "engine": {
                    "maxConcurrentShards": {{MaxConcurrentShards}},
                    "mtpInvocations": [{
                      "project": "{{project}}",
                      "executablePathTemplate": "bin/{projectName}{executableExtension}",
                      "arguments": ["{executable}", "--results-directory", "{resultsDirectory}", "--report-trx", "--report-trx-filename", "{trxFileName}"]
                    }]
                  },
                  "checks": []
                }
                """);
        }

        internal IAcceptanceRunExecutionContext CreateOwner(CancellationToken token) =>
            (IAcceptanceRunExecutionContext)AcceptanceExecutionOwners.CreateFocusedVerification(_root,
                cancellationToken: token, options: new(ResultsPrefix: Path.Combine(_root, "results", "attempt")));

        internal GoalAcceptanceVerifierTestOverrides Overrides(int permits) => new()
        {
            BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(_root, "build")),
            ShardPermitRootForTests = Path.Combine(_root, "permits"),
            ResolveGateShardBudgetForTests = () => permits,
            ShardPermitPollInterval = TimeSpan.FromMilliseconds(10)
        };

        internal DotnetTestBuildPhase PreparedBuild(GoalAcceptanceVerifierTestOverrides overrides) => new([], cachePlan: null)
        {
            BuildEnvironment = DotnetBuildEnvironmentManager.CreateAttempt(null, "fixture-build",
                storageRoot: overrides.BuildStorageRootForTests, repositoryRoot: Root),
            Run = (new("fixture build", true, 0, null), false)
        };

        internal Task<GoalAcceptanceVerifier.CheckBatchResult> RunBatch(GoalAcceptanceVerifier verifier, CancellationToken token) =>
            verifier.RunCheckBatchAsync(Checks, null, _root, null, stableSlotIndex: null, stableSlotLease: null,
                dotnetTestBuildPhase: null, MaxConcurrentShards, token, continueAfterFailure: true);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
