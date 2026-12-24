using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

[Xunit.Collection("ProcessSpawningHostBound")]
[Xunit.Trait("Isolation", "ProcessSpawningHostBound")]
public sealed class ConductorSelfRelaunchTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Xunit.Fact]
    public void FailedContinuableRelaunchStaysPendingAndRetriesOnLaterTick()
    {
        var handoff = ConductorSelfRelaunch.CreateSupervisorDelegated();
        var run = RunLandingRelaunch((attempt, request) => attempt == 1
            ? ConductorSelfRelaunchResult.PreparationFailed("build", "temporary build failure")
            : handoff(request));

        Assert.Equal(1, run.Landings);
        Assert.Equal(2, run.Requests.Count);
        Assert.Same(run.Requests[0], run.Requests[1]);
        var ticks = run.Lines.Where(line => line.StartsWith("LOOP_RELAUNCH_REBUILD tick=", StringComparison.Ordinal))
            .Select(line => int.Parse(line.Split(' ')[1]["tick=".Length..], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(2, ticks.Length);
        Assert.True(ticks[1] > ticks[0]);
        Assert.Contains(run.Lines, line => line.StartsWith("LOOP_RELAUNCH_PENDING ", StringComparison.Ordinal)
            && line.Split(' ').Contains($"retry=1/{PendingSelfRelaunchState.MaxSelfRelaunchRetries}", StringComparer.Ordinal));
        Assert.Equal("self-relaunch-handoff", run.Summary.StopReason);
        Assert.True(run.Summary.Handoff?.Started);
    }

    [Xunit.Fact]
    public void FailedRelaunchRetriesStopAtNamedBoundAndReportGivenUp()
    {
        var run = RunLandingRelaunch((_, _) => ConductorSelfRelaunchResult.PreparationFailed("build", "persistent build failure"));

        var retryBound = PendingSelfRelaunchState.MaxSelfRelaunchRetries;
        Assert.Equal(1, run.Landings);
        Assert.Equal(retryBound, run.Requests.Count - 1);
        var givenUp = Assert.Single(run.Lines, line => line.StartsWith("LOOP_RELAUNCH_GIVEN_UP ", StringComparison.Ordinal));
        var givenUpFields = givenUp.Split(' ');
        Assert.Contains($"retries={retryBound}/{retryBound}", givenUpFields);
        Assert.Contains("pending=cleared", givenUpFields);
        var givenUpIndex = Array.IndexOf(run.Lines, givenUp);
        Assert.Equal(retryBound, run.Lines.Take(givenUpIndex)
            .Count(line => line.StartsWith("LOOP_RELAUNCH_PENDING ", StringComparison.Ordinal)));
        Assert.DoesNotContain(run.Lines.Skip(givenUpIndex + 1), line =>
            line.StartsWith("LOOP_RELAUNCH_PENDING ", StringComparison.Ordinal) ||
            line.StartsWith("LOOP_RELAUNCH_REBUILD ", StringComparison.Ordinal));
        Assert.Null(run.Summary.PendingSelfRelaunch);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void RetryEntersUpgradeDrainAndWaitsForRunningWorker(bool carriedFromSupervisor)
    {
        using var directory = new PreTesterReverseDependencySelectionFixture();
        var kernel = new AgentOrchestratorKernel();
        var landing = carriedFromSupervisor ? null : CreateVerifiedSimpleGoal(kernel, "Land a schema upgrade");
        var carried = carriedFromSupervisor
            ? new PendingSelfRelaunchState(new ConductorSelfRelaunchRequest("prior-landing", 7))
                .ScheduleRetry("carried=true", _ => { })
            : null;
        var now = new DateTimeOffset(2026, 9, 28, 0, 0, 0, TimeSpan.Zero);
        Goal? worker = null;
        var stopPath = Path.Combine(directory.Root, "stop");
        var waits = 0;
        var workerWaits = 0;
        var workerCompleted = false;
        void StartWorker()
        {
            worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Running worker");
            var task = worker.Tasks.Single();
            const string command = "worker Developer";
            var root = directory.Root;
            kernel.RecordTaskDispatch(worker.Id, task.Id, new TaskDispatchRecord("test-worker", command, root, now, BaseCommit: "abc123"));
            kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(100, command, root,
                Path.Combine(root, "out"), Path.Combine(root, "err"), Path.Combine(root, "exit"),
                now, null, null, OwnedProcessIds: [100], ProcessIdentityStartedAt: now));
        }

        if (carriedFromSupervisor)
            StartWorker();

        var landed = false;
        var driver = MakeDriver(
            getFacts: goal => new GoalLifecycleFacts(WorkspaceExists: true,
                IsMerged: goal.Id == landing?.Id && landed, IsRecorded: goal.Id == landing?.Id && landed,
                IsCleanedUp: goal.Id == landing?.Id && landed),
            land: goal =>
            {
                landed = true;
                return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                    new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ => ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]);
        var handoff = ConductorSelfRelaunch.CreateSupervisorDelegated();
        var relaunchCalls = 0;
        var workerCompletedAtHandoff = false;
        var loop = new ConductorBatchLoop(utcNow: () => now, readRelaunchDrainCap: () => "1",
            readPendingSchemaStepKinds: _ => [StateSchemaCompatibilityKind.Breaking],
            selfRelaunchEnabled: true, initialPendingSelfRelaunch: carried,
            selfRelaunch: request =>
            {
                if (++relaunchCalls == 1 && !carriedFromSupervisor)
                {
                    StartWorker();
                    return ConductorSelfRelaunchResult.PreparationFailed("build", "temporary build failure");
                }

                workerCompletedAtHandoff = workerCompleted;
                return handoff(request);
            });
        var summary = default(BatchLoopSummary)!;
        var log = AsyncLocalConsoleRouter.Capture(() => summary = loop.Run(kernel, driver,
            ConductorAutonomyPolicy.Conservative, stopPath, maxIterations: 12, sleepFunc: _ =>
            {
                now += TimeSpan.FromMinutes(1);
                if (worker is not null && ++workerWaits == 3)
                {
                    CompleteDispatchedTask(kernel, worker, worker.Tasks.Single(), now, "def456");
                    workerCompleted = true;
                }
                if (++waits == 8)
                    File.WriteAllText(stopPath, "upgrade drain scenario did not hand off");
                return false;
            }));

        Assert.Equal(carriedFromSupervisor ? 1 : 2, relaunchCalls);
        Assert.Equal(carriedFromSupervisor ? 0 : 1, summary.LandedGoals);
        var lines = log.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(carriedFromSupervisor ? 1 : 2,
            lines.Count(line => line.StartsWith("LOOP_UPGRADE_DRAIN state=UpgradePending ", StringComparison.Ordinal)));
        var drain = Assert.Single(lines, line => line.StartsWith("LOOP_UPGRADE_DRAIN state=Escalated ", StringComparison.Ordinal));
        Assert.Contains($"running=dispatch:{worker!.Id.Value}:1", drain, StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH ", log, StringComparison.Ordinal);
        Assert.True(workerCompletedAtHandoff);
        Assert.Equal("self-relaunch-handoff", summary.StopReason);
    }

    private static (BatchLoopSummary Summary, int Landings, List<ConductorSelfRelaunchRequest> Requests, string[] Lines)
        RunLandingRelaunch(Func<int, ConductorSelfRelaunchRequest, ConductorSelfRelaunchResult> relaunch)
    {
        var kernel = new AgentOrchestratorKernel();
        CreateVerifiedSimpleGoal(kernel, "Update verifier");
        var landings = 0;
        var requests = new List<ConductorSelfRelaunchRequest>();
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true,
                IsMerged: landings > 0, IsRecorded: landings > 0, IsCleanedUp: landings > 0),
            land: candidate =>
            {
                landings++;
                return new LandingResult(candidate.Id.Value, candidate.Id.Value[..8],
                    new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ => ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"]);
        var loop = new ConductorBatchLoop(selfRelaunch: request =>
        {
            requests.Add(request);
            return relaunch(requests.Count, request);
        }, selfRelaunchEnabled: true);

        var summary = default(BatchLoopSummary)!;
        var log = AsyncLocalConsoleRouter.Capture(() => summary = loop.Run(kernel, driver,
            ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 12));
        return (summary, landings, requests, log.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Xunit.Fact]
    public void HomeStagingPreservesProjectScriptsBuildKeyAndWorkspaceStores()
    {
        var root = Path.Combine(Path.GetTempPath(), "self-relaunch-home");
        var workspace = OrchestratorWorkspace.ForProject("alpha", root);
        var home = OrchestratorHome.Resolve(root, _ => null);
        var staging = Assert.IsType<ConductorSuccessorStagingOptions>(home.CreateSuccessorStagingOptions(workspace));
        Assert.Equal(root, staging.RepositoryRoot);
        Assert.Equal(Path.Combine(root, "src", "Mcg.AgentOrchestrator.App", "Mcg.AgentOrchestrator.App.csproj"),
            staging.AppProjectPath);
        Assert.Equal(Path.Combine(root, "scripts", "Update-AppDllGitHeadMarker.ps1"), staging.UpdateHeadMarkerScriptPath);
        Assert.Equal(Path.Combine(root, "scripts", "resolve-run-dir.ps1"), staging.ResolveRunDirectoryScriptPath);
        var buildKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(root))))[..16];
        Assert.Equal(Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("self-relaunch-build"),
            buildKey, "Mcg.AgentOrchestrator.App.dll"), staging.AppDllPath);
        Assert.Equal(workspace.SqliteStatePath, staging.StateStorePath);
        Assert.Equal(workspace.AgentCatalogPath, staging.AgentCatalogPath);
        Assert.Equal(workspace.WorkerProfilePath, staging.WorkerProfilePath);
        Assert.Equal(workspace.ModelFunctionCatalogPath, staging.ModelFunctionCatalogPath);
        Assert.NotNull(staging.LandingAppBuildStore);
        Assert.NotNull(ConductorSelfRelaunch.CreateForHome(home, workspace, Options(root).HandoffOptions,
            line => throw new Xunit.Sdk.XunitException(line)));
        Assert.NotNull(ConductorSelfRelaunch.CreateSuccessorStagerForHome(home, workspace,
            line => throw new Xunit.Sdk.XunitException(line)));
    }

    [Xunit.Fact]
    public void NonHomeDisablesBothRelaunchAndSupervisorStagingWithSkipRecords()
    {
        var root = Path.Combine(Path.GetTempPath(), "self-relaunch-home");
        var home = OrchestratorHome.Resolve(root, _ => null);
        var workspace = OrchestratorWorkspace.ForProject("alpha", root + "-target");
        var relaunchRecords = new List<string>();
        var stagingRecords = new List<string>();
        var buildsBefore = ConductorSelfRelaunch.AppBuildInvocationCount;
        Assert.Null(home.CreateSuccessorStagingOptions(workspace));
        Assert.Null(ConductorSelfRelaunch.CreateForHome(home, workspace,
            Options(workspace.ExecutionDirectory).HandoffOptions, relaunchRecords.Add));
        Assert.Null(ConductorSelfRelaunch.CreateSuccessorStagerForHome(home, workspace, stagingRecords.Add));
        foreach (var records in new[] { relaunchRecords, stagingRecords })
        {
            var record = Assert.Single(records);
            Assert.Contains("LOOP_HANDOFF_SKIPPED reason=target-not-home", record);
            Assert.Contains($"target={workspace.ExecutionDirectory}", record);
            Assert.Contains($"home={home.SourceRootDirectory}", record);
        }
        Assert.Equal(buildsBefore, ConductorSelfRelaunch.AppBuildInvocationCount);
    }

    [Xunit.Fact]
    public void BothProductionCallSitesUseHomeStagingAndDisableDelegationForNonHome()
    {
        var root = HomeStagingSourceRoot();
        var goals = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliCommandHandlers.Goals.cs"));
        var program = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator.App", "Program.cs"));
        Assert.Contains("ConductorSelfRelaunch.CreateForHome(", goals);
        Assert.Contains("selfRelaunch: selfRelaunch is null ? null : supervisorSetup.DelegateSelfRelaunchToSupervisor", goals);
        Assert.Contains("ConductorSelfRelaunch.CreateSuccessorStagerForHome(", program);
        Assert.Contains("stageSuccessor: stageSuccessor", program);
        Assert.DoesNotContain("\"Update-AppDllGitHeadMarker.ps1\"", goals);
        Assert.DoesNotContain("\"Update-AppDllGitHeadMarker.ps1\"", program);
    }

    private static string HomeStagingSourceRoot(
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "") =>
        VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot)
            ? verifiedRoot
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", ".."));

    [Xunit.Fact(DisplayName = "ConductorSelfRelaunch_real_binary_build_self_check_and_handoff")]
    public void RealBinaryBuildSelfCheckAndHandoff()
    {
        using var fixture = RealRelaunchFixture.Create(usePrebuiltPayload: true);
        var expectedHead = Git(fixture.Options.RepositoryRoot, "rev-parse", "HEAD").Trim();
        var storeDirectory = Path.Combine(fixture.Root, "landing-store");
        var storeBuildCalls = 0;
        var store = new LandingAppBuildStore(storeDirectory, build: (_, _) =>
        {
            storeBuildCalls++;
            throw new Xunit.Sdk.XunitException("Landing build store must not be reached when prebuilt output is explicit.");
        });
        var options = fixture.OptionsWithCapturedSuccessorIdentity with { LandingAppBuildStore = store };
        Assert.Same(store, options.Staging.LandingAppBuildStore);
        var buildsBefore = ConductorSelfRelaunch.AppBuildInvocationCount;

        var result = ConductorSelfRelaunch.Create(options)(
            new ConductorSelfRelaunchRequest("goal-real-success", 7));

        Assert.True(result.HandedOff, result.Reason);
        Assert.NotNull(result.Successor);
        Assert.True(File.Exists(result.Successor!.AppDllPath));
        Assert.Equal(expectedHead, result.Successor!.RepositoryHead);
        Assert.Equal(expectedHead, result.Successor.StagedSourceCommit);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
        Assert.Contains("schemaVersion=", result.Successor!.SelfCheckDetail, StringComparison.Ordinal);
        Assert.Contains("manifestChecks=", result.Successor.SelfCheckDetail, StringComparison.Ordinal);
        Assert.Contains("lanes=", result.Successor.SelfCheckDetail, StringComparison.Ordinal);
        Assert.Contains("modelFunctions=", result.Successor.SelfCheckDetail, StringComparison.Ordinal);
        Assert.False(fixture.Lease.IsHeld);
        Assert.True(
            WaitUntil(
                () => File.Exists(result.Handoff!.StdoutPath) &&
                    ReadAllTextShared(result.Handoff.StdoutPath!).Contains(
                        "LOOP_STOP tick=",
                        StringComparison.Ordinal),
                TimeSpan.FromSeconds(15)),
            $"The freshly-built successor did not complete its first conductor decision. " +
            $"stdout={ReadAllTextShared(result.Handoff!.StdoutPath!)} " +
            $"stderr={ReadAllTextShared(result.Handoff.StderrPath!)}");
        var successorOutput = ReadAllTextShared(result.Handoff.StdoutPath!);
        Assert.True(
            successorOutput.IndexOf("LOOP_START ", StringComparison.Ordinal) <
            successorOutput.IndexOf("LOOP_STOP tick=", StringComparison.Ordinal),
            $"Successor output did not preserve start-before-first-decision ordering: {successorOutput}");
        Assert.Equal(0, storeBuildCalls);
        Assert.Equal(buildsBefore, ConductorSelfRelaunch.AppBuildInvocationCount);
        Assert.False(Directory.Exists(storeDirectory));
    }

    [Xunit.Fact(DisplayName = "ConductorSelfRelaunch_real_handoff_failure_stops_successor_and_reacquires_incumbent_lease")]
    public void RealHandoffFailureStopsSuccessorAndReacquiresIncumbentLease()
    {
        using var fixture = RealRelaunchFixture.Create(
            loopStartProbe: (_, _) => false,
            verificationTimeout: TimeSpan.FromMilliseconds(100),
            verificationHardTimeout: TimeSpan.FromSeconds(1),
            loopArgs: ["conduct", "--loop", "--daemon", "--watch", "1", "--max-duration", "30"],
            usePrebuiltPayload: true);

        var result = ConductorSelfRelaunch.Create(fixture.OptionsWithCapturedSuccessorIdentity)(
            new ConductorSelfRelaunchRequest("goal-real-handoff-failure", 8));

        Assert.False(result.HandedOff);
        Assert.Equal("handoff", result.FailedPhase);
        Assert.True(fixture.Lease.IsHeld);
        Assert.Contains("rollbackSucceeded=true", result.Handoff!.VerificationOutcome, StringComparison.Ordinal);
        Assert.False(IsProcessAlive(result.Handoff.ProcessId));
    }

    [Xunit.Fact(DisplayName = "ConductorSelfRelaunch_real_successor_process_failure_is_classified_as_self_check")]
    public void RealSuccessorProcessFailureIsClassifiedAsSelfCheck()
    {
        using var fixture = RealRelaunchFixture.Create(usePrebuiltPayload: true);
        File.WriteAllText(fixture.Options.StateStorePath, "not-a-sqlite-database");

        var result = ConductorSelfRelaunch.Create(fixture.Options)(
            new ConductorSelfRelaunchRequest("goal-real-self-check-failure", 9));

        Assert.False(result.HandedOff);
        Assert.Equal("self-check", result.FailedPhase);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
    }

    [Xunit.Fact]
    public void RealPrebuiltSuccessorThatCannotSelfCheckDoesNotHandOff()
    {
        using var fixture = RealRelaunchFixture.Create(usePrebuiltPayload: true);
        File.WriteAllBytes(
            Path.Combine(fixture.Options.PrebuiltAppOutputDirectory!, Path.GetFileName(fixture.Options.AppDllPath)),
            new byte[16]);

        var result = ConductorSelfRelaunch.Create(fixture.OptionsWithCapturedSuccessorIdentity)(
            new ConductorSelfRelaunchRequest("goal-real-corrupt-successor", 13));

        Assert.False(result.HandedOff, result.Reason);
        Assert.Equal("self-check", result.FailedPhase);
        Assert.Null(result.Successor);
        Assert.Null(result.Handoff);
        Assert.True(fixture.Lease.IsHeld);
        Assert.Null(fixture.SuccessorIdentity);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
    }

    [Xunit.Fact]
    public void Build_failure_removes_partial_successor_output()
    {
        using var fixture = RealRelaunchFixture.Create();
        var project = Path.Combine(fixture.Root, "partial-build.csproj");
        var buildProof = Path.Combine(fixture.Root, "partial-build-executed.txt");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="FailAfterPartialOutput" BeforeTargets="Build">
                <MakeDir Directories="$(OutputPath)" />
                <WriteLinesToFile File="$(OutputPath)/partial.txt" Lines="partial" Overwrite="true" />
                <Error Condition="!Exists('$(OutputPath)/partial.txt')" Text="partial output was not written" />
                <WriteLinesToFile File="{buildProof}" Lines="executed" Overwrite="true" />
                <Error Text="intentional partial build failure" />
              </Target>
            </Project>
            """);

        var result = ConductorSelfRelaunch.Create(fixture.Options with { AppProjectPath = project })(
            new ConductorSelfRelaunchRequest("goal-partial-build", 10));

        Assert.False(result.HandedOff);
        Assert.Equal("build", result.FailedPhase);
        Assert.True(File.Exists(buildProof), result.Reason);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
    }

    [Xunit.Fact]
    public void Resolver_failure_removes_built_successor_output()
    {
        using var fixture = RealRelaunchFixture.Create(usePrebuiltPayload: true);
        File.WriteAllText(fixture.Options.ResolveRunDirectoryScriptPath,
            "param([string]$Dll)\r\nWrite-Error 'intentional resolver failure'\r\nexit 13\r\n");

        var result = ConductorSelfRelaunch.Create(fixture.Options)(
            new ConductorSelfRelaunchRequest("goal-resolver-failure", 11));

        Assert.False(result.HandedOff);
        Assert.Equal("stage", result.FailedPhase);
        Assert.Contains("publish content-addressed run directory", result.Reason);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
    }

    [Xunit.Fact]
    public void Missing_prebuilt_output_fails_build_without_fallback()
    {
        using var fixture = RealRelaunchFixture.Create(expectNoAppBuild: true);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "prebuilt-app")));
        var missingOutput = Path.Combine(fixture.Root, "missing-prebuilt-app");

        var result = ConductorSelfRelaunch.Create(
            fixture.Options with { PrebuiltAppOutputDirectory = missingOutput })(
            new ConductorSelfRelaunchRequest("goal-missing-prebuilt-output", 12));

        Assert.False(result.HandedOff);
        Assert.Equal("build", result.FailedPhase);
        Assert.Contains(missingOutput, result.Reason, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Options.AppDllPath)));
    }

    [Xunit.Fact(DisplayName = "ConductorSelfRelaunch_launches_prepared_content_addressed_successor")]
    public void LaunchesPreparedContentAddressedSuccessor()
    {
        var root = CreateTempDirectory();
        try
        {
            ConductLoopHandoffOptions? observedOptions = null;
            using var runDirectoryLease = new MemoryStream();
            var prepared = new ConductorPreparedSuccessor(
                Path.Combine(root, "mcg-run", "abc123"),
                Path.Combine(root, "mcg-run", "abc123", "Mcg.AgentOrchestrator.App.dll"),
                "deadbeef",
                "deadbeef",
                "LOOP_START selfCheck=true",
                runDirectoryLease);
            var result = ConductorSelfRelaunch.TryRelaunch(
                Options(root),
                new ConductorSelfRelaunchRequest("goal1234", 7),
                _ => prepared,
                (options, _) =>
                {
                    observedOptions = options;
                    return ConductorLoopHandoffResult.StartedProcess(
                        42,
                        "out.log",
                        "err.log",
                        "LOOP_START");
                });

            Assert.True(result.HandedOff);
            Assert.Equal(prepared, result.Successor);
            Assert.Equal(
                ["dotnet", prepared.AppDllPath],
                observedOptions!.SuccessorCommandPrefix);
            Assert.Throws<ObjectDisposedException>(() => runDirectoryLease.ReadByte());
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void StagedSourceCommit_MatchingMarker_IsReturned()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "App.dll.git-head"), "deadbeef\r\n");

            var actual = ConductorSelfRelaunch.ReadStagedSourceCommit(
                root,
                "App.dll",
                "deadbeef");

            Assert.Equal("deadbeef", actual);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void StagedSourceCommit_DivergentMarker_FailsStage()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "App.dll.git-head"), "old-head");

            var error = Assert.Throws<ConductorSelfRelaunchPreparationException>(() =>
                ConductorSelfRelaunch.ReadStagedSourceCommit(root, "App.dll", "new-head"));

            Assert.Equal("stage", error.Phase);
            Assert.Contains("did not match repository HEAD", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void StagedSourceCommit_MissingMarker_FailsStage()
    {
        var root = CreateTempDirectory();
        try
        {
            var error = Assert.Throws<ConductorSelfRelaunchPreparationException>(() =>
                ConductorSelfRelaunch.ReadStagedSourceCommit(root, "App.dll", "new-head"));

            Assert.Equal("stage", error.Phase);
            Assert.Contains("could not be read", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void StagedSourceCommit_EmptyMarker_FailsStage()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "App.dll.git-head"), "  \r\n");

            var error = Assert.Throws<ConductorSelfRelaunchPreparationException>(() =>
                ConductorSelfRelaunch.ReadStagedSourceCommit(root, "App.dll", "new-head"));

            Assert.Equal("stage", error.Phase);
            Assert.Contains("was empty", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorSelfRelaunch_self_check_preparation_failure_keeps_incumbent_authority")]
    public void SelfCheckPreparationFailureKeepsIncumbentAuthority()
    {
        var root = CreateTempDirectory();
        try
        {
            var orchestratorDirectory = Path.Combine(root, ".orchestrator");
            Directory.CreateDirectory(orchestratorDirectory);
            using var lease = ConductorLoopLeaseController.Acquire(orchestratorDirectory);
            var baseOptions = Options(root);
            var options = baseOptions with
            {
                HandoffOptions = baseOptions.HandoffOptions with
                {
                    ReleaseCurrentLease = lease.Release,
                    ReacquireCurrentLease = lease.Reacquire
                }
            };
            var handoffCalled = false;
            var result = ConductorSelfRelaunch.TryRelaunch(
                options,
                new ConductorSelfRelaunchRequest("goal1234", 7),
                _ => throw new ConductorSelfRelaunchPreparationException("self-check", "bad protocol"),
                (_, _) =>
                {
                    handoffCalled = true;
                    return ConductorLoopHandoffResult.Skipped("unexpected");
                });

            Assert.False(result.HandedOff);
            Assert.Equal("self-check", result.FailedPhase);
            Assert.False(handoffCalled);
            Assert.True(lease.IsHeld);
            Assert.Null(result.Handoff);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static string Git(string repository, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(repository, ["-C", repository, .. arguments]);
        InfrastructureTestSupport.RequireCompleteGitOutput(result);
        Assert.True(result.Succeeded, $"git probe failed: {result}");
        return result.StandardOutput;
    }

    private static ConductorSelfRelaunchOptions Options(string root) =>
        new(
            root,
            Path.Combine(root, "App.csproj"),
            Path.Combine(root, "App.dll"),
            Path.Combine(root, "update.ps1"),
            Path.Combine(root, "resolve.ps1"),
            Path.Combine(root, "state.db"),
            Path.Combine(root, "agents.json"),
            Path.Combine(root, "profiles.json"),
            Path.Combine(root, "model-functions.json"),
            "dotnet",
            "powershell",
            new ConductLoopHandoffOptions(
                ["conduct", "--loop"],
                root,
                Path.Combine(root, ".orchestrator"),
                Path.Combine(root, ".orchestrator", "logs"),
                Path.Combine(root, ".orchestrator", "run-events.db"),
                Path.Combine(root, ".conduct-stop"),
                0,
                6,
                () => { }));

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mcg-self-relaunch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static bool IsProcessAlive(int? processId)
    {
        if (processId is null)
            return false;

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool WaitUntil(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
                return true;

            Thread.Sleep(50);
        }

        return predicate();
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class RealRelaunchFixture : IDisposable
    {
        private readonly int _appBuildInvocationCountAtStart;
        private readonly IReadOnlyDictionary<string, string>? _sharedPayloadBaseline;
        private readonly bool _expectNoAppBuild;

        private RealRelaunchFixture(
            string root,
            ConductorLoopLeaseController lease,
            ConductorSelfRelaunchOptions options,
            bool expectNoAppBuild,
            IReadOnlyDictionary<string, string>? sharedPayloadBaseline)
        {
            Root = root;
            Lease = lease;
            Options = options;
            _expectNoAppBuild = expectNoAppBuild;
            _sharedPayloadBaseline = sharedPayloadBaseline;
            _appBuildInvocationCountAtStart = ConductorSelfRelaunch.AppBuildInvocationCount;
        }

        public string Root { get; }
        public ConductorLoopLeaseController Lease { get; }
        public ConductorSelfRelaunchOptions Options { get; }
        public ConductorSupervisorProcessIdentity? SuccessorIdentity { get; set; }
        public ConductorSelfRelaunchOptions OptionsWithCapturedSuccessorIdentity => Options with
        {
            HandoffOptions = Options.HandoffOptions with
            {
                SuccessorReadyProbe = (launched, request) =>
                {
                    SuccessorIdentity = launched.SuccessorIdentity;
                    return ConductorLoopHandoff.HasSuccessorReadySignal(launched, request);
                }
            }
        };

        public static RealRelaunchFixture Create(
            Func<ConductLoopHandoffOptions, long, bool>? loopStartProbe = null,
            TimeSpan verificationTimeout = default,
            TimeSpan verificationHardTimeout = default,
            IReadOnlyList<string>? loopArgs = null,
            bool usePrebuiltPayload = false,
            bool expectNoAppBuild = false)
        {
            var expectsNoAppBuild = usePrebuiltPayload || expectNoAppBuild;
            var root = CreateTempDirectory();
            var repositoryRoot = InfrastructureTestSupport.FindRepositoryRoot();
            var orchestratorDirectory = Path.Combine(root, ".orchestrator");
            Directory.CreateDirectory(orchestratorDirectory);
            var stateStorePath = Path.Combine(orchestratorDirectory, "state.db");
            _ = CreateMigratedStateRepository(stateStorePath)
                .LoadAsync()
                .GetAwaiter()
                .GetResult();
            // Prepare every store while quiet; successor activation requires current schemas.
            StoreSetupRunner.Run(orchestratorDirectory);
            var agentCatalogPath = Path.Combine(orchestratorDirectory, "agents.json");
            AgentCatalogStore.Save(agentCatalogPath, AgentCatalog.Default());
            var lease = ConductorLoopLeaseController.Acquire(orchestratorDirectory);
            var appOutputDirectory = Path.Combine(root, "build-output");
            var resolverWrapper = Path.Combine(root, "resolve-test-run-dir.ps1");
            var isolatedTemp = Path.Combine(root, "isolated-temp");
            Directory.CreateDirectory(isolatedTemp);
            static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);
            File.WriteAllText(resolverWrapper, string.Join(Environment.NewLine,
                "param([string]$Dll)",
                "$ErrorActionPreference = 'Stop'",
                $"$env:TEMP = '{Quote(isolatedTemp)}'",
                $"$env:TMP = '{Quote(isolatedTemp)}'",
                $"& '{Quote(Path.Combine(repositoryRoot, "scripts", "resolve-run-dir.ps1"))}' -Dll $Dll"));
            var handoffOptions = new ConductLoopHandoffOptions(
                Args: loopArgs ?? ["conduct", "--loop", "--max-iterations", "1"],
                ExecutionDirectory: root,
                OrchestratorDirectory: orchestratorDirectory,
                LogDirectory: Path.Combine(orchestratorDirectory, "logs"),
                RunEventStorePath: Path.Combine(orchestratorDirectory, "run-events.db"),
                StopFilePath: Path.Combine(root, ConductorBatchLoop.StopFileName),
                RenewalCount: 0,
                MaxRenewals: ConductorLoopHandoff.DefaultMaxRenewalsWithoutLanding,
                ReleaseCurrentLease: lease.Release,
                VerificationTimeout: verificationTimeout,
                VerificationHardTimeout: verificationHardTimeout,
                LoopStartProbe: loopStartProbe,
                ReacquireCurrentLease: lease.Reacquire,
                StopFailedSuccessor: ConductorLoopHandoff.StopFailedSuccessor);
            var options = new ConductorSelfRelaunchOptions(
                RepositoryRoot: repositoryRoot,
                AppProjectPath: Path.Combine(repositoryRoot, "src", "Mcg.AgentOrchestrator.App", "Mcg.AgentOrchestrator.App.csproj"),
                AppDllPath: Path.Combine(appOutputDirectory, "Mcg.AgentOrchestrator.App.dll"),
                UpdateHeadMarkerScriptPath: Path.Combine(repositoryRoot, "scripts", "Update-AppDllGitHeadMarker.ps1"),
                ResolveRunDirectoryScriptPath: resolverWrapper,
                StateStorePath: stateStorePath,
                AgentCatalogPath: agentCatalogPath,
                WorkerProfilePath: Path.Combine(orchestratorDirectory, "worker-profiles.json"),
                ModelFunctionCatalogPath: Path.Combine(orchestratorDirectory, "model-functions.json"),
                DotnetPath: Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DOTNET_PATH") ?? "dotnet",
                PowerShellPath: "powershell",
                HandoffOptions: handoffOptions,
                // Build duration is not part of the verdict; a hung build is caught by the lane timeout.
                BuildTimeout: expectsNoAppBuild ? TimeSpan.FromMinutes(3) : default,
                SelfCheckTimeout: TimeSpan.FromSeconds(30));
            IReadOnlyDictionary<string, string>? sharedPayloadBaseline = null;
            if (usePrebuiltPayload)
            {
                sharedPayloadBaseline = ConductorSelfRelaunchSharedAppPayload.BaselineHashes;
                var privateCopy = Path.Combine(root, "prebuilt-app");
                ConductorSelfRelaunchSharedAppPayload.CreatePrivateCopy(privateCopy);
                Assert.NotEqual(ConductorSelfRelaunchSharedAppPayload.DirectoryPath, privateCopy);
                Assert.True(privateCopy.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                Assert.True(File.Exists(Path.Combine(privateCopy, Path.GetFileName(options.AppDllPath))));
                Assert.All(Directory.EnumerateFiles(privateCopy, "*", SearchOption.AllDirectories),
                    file => Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)));
                options = options with { PrebuiltAppOutputDirectory = privateCopy };
            }
            else
            {
                Assert.Null(options.PrebuiltAppOutputDirectory);
                Assert.Null(options.Staging.PrebuiltAppOutputDirectory);
            }

            return new RealRelaunchFixture(root, lease, options, expectsNoAppBuild, sharedPayloadBaseline);
        }

        public void Dispose()
        {
            TestOwnedProcessStop.StopTreeIfSame(SuccessorIdentity);

            Lease.Dispose();
            TryDeleteDirectory(Root);
            Assert.Equal(
                _expectNoAppBuild ? 0 : 1,
                ConductorSelfRelaunch.AppBuildInvocationCount - _appBuildInvocationCountAtStart);
            if (_sharedPayloadBaseline is not null)
            {
                ConductorSelfRelaunchSharedAppPayload.AssertHashesEqual(_sharedPayloadBaseline);
            }
        }
    }
}
