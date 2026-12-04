using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: isolated temp roots and SQLite files, async-local stdout capture, and fixture process hosts.
public sealed class ConductorBreakingUpgradeEndToEndTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string StoreName = "a";
    private const int RetainedVersion = 1;
    private const int BreakingStep = 2;
    private const StateSchemaCompatibilityKind StepKind = StateSchemaCompatibilityKind.Breaking;
    private const string UpgradeDrainEvent = "LOOP_UPGRADE_DRAIN ";
    private const string RelaunchDrainEvent = "LOOP_RELAUNCH_DRAIN ";
    private const string RebuildEvent = "LOOP_RELAUNCH_REBUILD ";
    private const string DetachEvent = "LOOP_RELAUNCH_DETACH ";
    private const string SchemaUpgradeEvent = "LOOP_HANDOFF_SCHEMA_UPGRADE ";
    private const string HandoffFailedEvent = "LOOP_HANDOFF_FAILED ";

    [Xunit.Fact]
    public async Task QuietTickAppliesBreakingStepThroughSupervisorHandoff()
    {
        using var supervisor = new SupervisorFixture();
        var loop = RunLoop(supervisor, withWork: false);

        var transitions = AssertTransitions(loop, "UpgradePending", "Applied");
        AssertWork(transitions[1], elapsedSeconds: "0", active: "0", liveGates: "0");
        Assert.DoesNotContain(RelaunchDrainEvent, loop.Stdout, StringComparison.Ordinal);
        await AssertAppliedHandoff(loop, supervisor, transitions[1]);
    }

    [Xunit.Fact]
    public async Task BoundedDrainAppliesBreakingStepAfterWorkFinishes()
    {
        using var supervisor = new SupervisorFixture();
        var loop = RunLoop(supervisor, withWork: true, finishAfterDrainWaits: 2);

        var transitions = AssertTransitions(loop, "UpgradePending", "Draining", "Applied");
        AssertWork(transitions[1], elapsedSeconds: "0", active: "2", liveGates: "1");
        AssertWork(transitions[2], elapsedSeconds: "120", active: "0", liveGates: "0");
        var draining = loop.Stdout.IndexOf(transitions[1], StringComparison.Ordinal);
        var applied = loop.Stdout.IndexOf(transitions[2], StringComparison.Ordinal);
        var waits = loop.Stdout[draining..applied].Split('\n').Where(line =>
            line.StartsWith(RelaunchDrainEvent, StringComparison.Ordinal)).Select(ReadFields).ToArray();
        Assert.Equal(2, waits.Length);
        Assert.All(waits, fields =>
        {
            Assert.Equal("2", fields["active"]);
            Assert.Equal("1", fields["liveGates"]);
        });
        Assert.DoesNotContain(DetachEvent, loop.Stdout, StringComparison.Ordinal);
        await AssertAppliedHandoff(loop, supervisor, transitions[2]);
    }

    [Xunit.Fact]
    public async Task ExpiredDrainEscalatesAndSupervisorRefusesSetup()
    {
        using var supervisor = new SupervisorFixture();
        var loop = RunLoop(supervisor, withWork: true);

        var transitions = AssertTransitions(loop, "UpgradePending", "Draining", "Escalated");
        AssertWork(transitions[2], elapsedSeconds: "180", active: "2", liveGates: "1");
        var fields = ReadFields(transitions[2]);
        Assert.Equal(loop.WorkIdentities.Order(StringComparer.Ordinal), fields["running"].Split(',').Order(StringComparer.Ordinal));
        Assert.Equal("0", fields["unnamedDispatches"]);
        Assert.Equal("0", fields["unnamedGates"]);
        Assert.Equal("decision", loop.Events[2].Operator);
        Assert.DoesNotContain(DetachEvent, loop.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(RebuildEvent, loop.Stdout, StringComparison.Ordinal);
        Assert.False(loop.HandoffStarted);
        Assert.Equal("stop-file", loop.ExitArtifact.StopReason);
        Assert.False(loop.ExitArtifact.RestartRequested);

        // The real exit declined restart. Supply a fixture-owned restart request to exercise the
        // supervisor's refusal of the same child's unmodified stdout during preparation.
        var restartRequest = loop.ExitArtifact with { StopReason = "self-relaunch-handoff", RestartRequested = true };
        Assert.Equal(0, await supervisor.RunAsync(loop.Stdout, restartRequest));
        Assert.Equal(0, supervisor.SetupCalls);
        Assert.Equal(RetainedVersion, supervisor.Version());
        Assert.False(Directory.Exists(supervisor.BackupRoot));
        Assert.Equal(
            $"{SchemaUpgradeEvent}stores={StoreName}:{RetainedVersion}->{BreakingStep} compatibility=breaking breaking_steps={StoreName}:{BreakingStep} backup=none attempt=1 path=failed-before-setup result=failed",
            Assert.Single(supervisor.Events, line => line.StartsWith(SchemaUpgradeEvent, StringComparison.Ordinal)));
        Assert.Contains(supervisor.Events, line => line.StartsWith(HandoffFailedEvent, StringComparison.Ordinal) &&
            line.Contains("phase=schema-upgrade reason=quiescence ", StringComparison.Ordinal));
        Assert.Collection(supervisor.Requests, incumbent => Assert.Null(incumbent.CommandPrefix),
            retained => Assert.Null(retained.CommandPrefix));
    }

    private static async Task AssertAppliedHandoff(LoopRun loop, SupervisorFixture supervisor, string applied)
    {
        Assert.True(loop.HandoffStarted);
        Assert.True(loop.ExitArtifact.RestartRequested);
        Assert.True(loop.Stdout.IndexOf(RebuildEvent, StringComparison.Ordinal) >
            loop.Stdout.IndexOf(applied, StringComparison.Ordinal));

        Assert.Equal(0, await supervisor.RunAsync(loop.Stdout, loop.ExitArtifact));
        Assert.Equal(1, supervisor.SetupCalls);
        Assert.Equal(BreakingStep, supervisor.Version());
        var upgrade = Assert.Single(supervisor.Events, line => line.StartsWith(SchemaUpgradeEvent, StringComparison.Ordinal));
        Assert.StartsWith(
            $"{SchemaUpgradeEvent}stores={StoreName}:{RetainedVersion}->{BreakingStep} compatibility=breaking breaking_steps={StoreName}:{BreakingStep} ",
            upgrade, StringComparison.Ordinal);
        Assert.EndsWith(" result=applied", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain(supervisor.Events, line => line.StartsWith(HandoffFailedEvent, StringComparison.Ordinal));
        Assert.Collection(supervisor.Requests, incumbent => Assert.Null(incumbent.CommandPrefix),
            successor => Assert.Equal(new[] { SupervisorFixture.DotnetPath, supervisor.SuccessorDll }, successor.CommandPrefix));
    }

    private static string[] AssertTransitions(LoopRun loop, params string[] states)
    {
        var transitions = loop.Stdout.Split('\n')
            .Where(line => line.StartsWith(UpgradeDrainEvent, StringComparison.Ordinal))
            .Select(line => line[..line.LastIndexOf(" ts=", StringComparison.Ordinal)]).ToArray();
        Assert.Equal(states, transitions.Select(line => ReadFields(line)["state"]));
        Assert.Equal(transitions, loop.Events.Select(evt => evt.Detail));
        Assert.All(transitions, line =>
        {
            var fields = ReadFields(line);
            Assert.Equal("180", fields["boundSeconds"]);
            Assert.Equal("default", fields["boundSource"]);
        });
        return transitions;
    }

    private static void AssertWork(string transition, string elapsedSeconds, string active, string liveGates)
    {
        var fields = ReadFields(transition);
        Assert.Equal(elapsedSeconds, fields["elapsedSeconds"]);
        Assert.Equal(active, fields["active"]);
        Assert.Equal(liveGates, fields["liveGates"]);
    }

    private static Dictionary<string, string> ReadFields(string line) =>
        line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Where(field => field.Contains('=')).Select(field => field.Split('=', 2))
            .ToDictionary(field => field[0], field => field[1], StringComparer.Ordinal);

    private static LoopRun RunLoop(SupervisorFixture supervisor, bool withWork, int? finishAfterDrainWaits = null)
    {
        var root = CreateTempDirectory("breaking-upgrade-drain");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
            kernel.SetGoalPriority(landing.Id, GoalPriority.Critical, "test", "land before queued work");
            var now = new DateTimeOffset(2026, 9, 28, 0, 0, 0, TimeSpan.Zero);
            var workers = new List<Goal>();
            var holders = new AcceptanceHolderExitFixture();
            ConductorGroupedGateAttemptCoordinator? coordinator = null;
            ConductorGroupedGateAttempt? gate = null;
            var workIdentities = new List<string>();
            if (withWork)
            {
                for (var index = 0; index < 2; index++)
                {
                    var worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), $"Worker {index}");
                    var task = worker.Tasks.Single();
                    var directory = Path.Combine(root, worker.Id.Value);
                    var pid = 100 + index;
                    const string command = "worker Developer";
                    kernel.RecordTaskDispatch(worker.Id, task.Id,
                        new TaskDispatchRecord("test-worker", command, directory, now, BaseCommit: "abc123"));
                    kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(
                        pid, command, directory, Path.Combine(directory, "out"), Path.Combine(directory, "err"),
                        Path.Combine(directory, "exit"), now, null, null, OwnedProcessIds: [pid], ProcessIdentityStartedAt: now));
                    workers.Add(worker);
                    workIdentities.Add($"dispatch:{worker.Id.Value}:1");
                }

                coordinator = new ConductorGroupedGateAttemptCoordinator(Path.Combine(root, "gates"),
                    generationId: 111, isProcessAlive: pid => pid == 222, utcNow: () => now, classifyHolder: holders.Classify);
                gate = ConductorLiveGroupedGateCountTests.SaveAttempt(coordinator, root, "train") with
                {
                    Members = [new(landing.Id.Value, "branch", "candidate", [], [], ChangeRiskTier.Behavior)]
                };
                ConductorGroupedGateAttemptCoordinator.Save(gate);
                workIdentities.Add($"gate:{landing.Id.Value}:1:{gate.AttemptId}");
            }

            var stopPath = Path.Combine(root, "stop");
            var eventPath = Path.Combine(root, "events.jsonl");
            var driver = ConductorLiveGroupedGateCountTests.LandingDriver(
                () => throw new InvalidOperationException("Upgrade drain fixture attempted to admit additional work."));
            var drainWaits = 0;
            var drainStarted = false;
            BatchLoopSummary? summary = null;
            var stdout = AsyncLocalConsoleRouter.Capture(() =>
            {
                summary = new ConductorBatchLoop(
                    utcNow: () => now,
                    readRelaunchDrainCap: () => null,
                    readPendingSchemaStepKinds: _ =>
                    {
                        Assert.Equal(RetainedVersion, supervisor.Version());
                        driver._groupedGateAttempts = coordinator;
                        drainStarted = true;
                        return [StepKind];
                    },
                    countLiveGroupedGates: () => 0,
                    conductEventLogWriter: new ConductEventLogWriter(eventPath, utcNow: () => now),
                    selfRelaunchEnabled: true,
                    selfRelaunch: _ => ConductorLiveGroupedGateCountTests.Handoff())
                {
                    ReadUpgradeDrainGateDurations = _ => []
                }.Run(kernel, driver, ConductorAutonomyPolicy.Conservative, stopPath,
                    maxIterations: 20, watchInterval: TimeSpan.FromMinutes(1),
                    sleepFunc: _ =>
                    {
                        if (drainStarted)
                        {
                            now += TimeSpan.FromMinutes(1);
                            drainWaits++;
                            if (drainWaits == finishAfterDrainWaits)
                            {
                                foreach (var worker in workers)
                                    CompleteDispatchedTask(kernel, worker, worker.Tasks.Single(), now, "def456");
                                Assert.NotNull(gate);
                                File.WriteAllText(gate.ExitCodePath, "0");
                                holders.RecordExit(gate);
                            }
                        }
                        if (drainWaits == 5) File.WriteAllText(stopPath, "fixture drain observation finished");
                        return false;
                    });
            });

            Assert.NotNull(summary);
            var artifact = ConductorContinuityExitArtifactFactory.FromLoopSummary(summary, delegateSelfRelaunchToSupervisor: true);
            return new(stdout, ReadDrainEvents(eventPath), artifact, summary.Handoff?.Started == true, workIdentities);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static DrainEvent[] ReadDrainEvents(string eventPath) => File.ReadLines(eventPath).Select(line =>
    {
        using var document = JsonDocument.Parse(line);
        var entry = document.RootElement;
        return new DrainEvent(entry.GetProperty("detail").GetString()!,
            entry.TryGetProperty("operator", out var disposition) ? disposition.GetString() : null);
    }).Where(evt => evt.Detail.StartsWith(UpgradeDrainEvent, StringComparison.Ordinal)).ToArray();

    private sealed record DrainEvent(string Detail, string? Operator);
    private sealed record LoopRun(string Stdout, DrainEvent[] Events, ConductorContinuityExitArtifact ExitArtifact,
        bool HandoffStarted, IReadOnlyList<string> WorkIdentities);

    private sealed class SupervisorFixture : IDisposable
    {
        internal const string DotnetPath = "dotnet-fixture";
        private const string SuccessorCommit = "commit-b";
        private readonly string _root = Directory.CreateTempSubdirectory("breaking-upgrade-supervisor-").FullName;
        private readonly string _stateDirectory;
        private string StorePath => Path.Combine(_stateDirectory, StoreName + ".db");
        internal string SuccessorDll => Path.Combine(_root, "successor", "Mcg.AgentOrchestrator.App.dll");
        internal string BackupRoot => Path.Combine(_stateDirectory, "backups");
        internal List<string> Events { get; } = [];
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];
        internal int SetupCalls { get; private set; }

        internal SupervisorFixture()
        {
            _stateDirectory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;
            RecordVersion(StorePath, RetainedVersion);
        }

        internal int Version()
        {
            using var connection = OpenStore(StorePath);
            return StoreSchemaVersions.Read(connection, StoreName)!.Value;
        }

        internal Task<int> RunAsync(string loopStdout, ConductorContinuityExitArtifact exitArtifact)
        {
            var upgrade = new ConductorHandoffSchemaUpgrade(_stateDirectory, _root, RunSetupChild,
                rehearsal: new(new RehearsalHost(), dotnetPath: DotnetPath));
            var supervisor = new ConductorContinuitySupervisor(new ChildHost(this, loopStdout, exitArtifact), new RecordingEvents(),
                schemaUpgrade: upgrade,
                stageSuccessorWithHook: (prepare, token) =>
                {
                    prepare(SuccessorDll, SuccessorCommit, token);
                    Assert.Equal(BreakingStep, Version());
                    return new(Path.GetDirectoryName(SuccessorDll)!, SuccessorDll, SuccessorCommit, SuccessorCommit, "fixture self-check passed");
                },
                inspectStores: () => [new StoreSetupPlanEntry(StoreName, StorePath, Version(), RetainedVersion)],
                appendConductEvent: (_, _, detail) => Events.Add(detail),
                dotnetPath: DotnetPath, activationHealthyTicks: 3,
                activationDelay: (_, _) => throw new InvalidOperationException("Fixture successor did not report its activation ticks."),
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));
            return supervisor.RunAsync(["conduct", "--loop", "--repository-root", _root,
                    "--expected-state-directory", _stateDirectory, "--disposable-fixture"], _root,
                Path.Combine(_stateDirectory, "continuity"), "fixture", "tenant");
        }

        private ConductorHandoffSchemaUpgrade.ProcessOutput RunSetupChild(
            string dll, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(SuccessorDll, dll);
            Assert.Equal(new[] { "conductor", "setup" }, arguments.Take(2));
            var binding = WorkspaceInvocationBinding.Parse(arguments);
            Assert.True(binding.DisposableFixture);
            Assert.Equal(_stateDirectory, binding.ExpectedStateDirectory);
            if (arguments.Contains("--plan"))
            {
                var entry = new StoreSetupPlanEntry(StoreName, StorePath, Version(), BreakingStep);
                var compatibility = entry.RequiresMigration ? $" compatibility {BreakingStep}:{StepKind.ToString().ToLowerInvariant()}" : "";
                return new(0, $"{entry.StoreName}: recorded {entry.RecordedVersion}; required {entry.RequiredVersion}; action {entry.Action} ({entry.DatabasePath}){compatibility}", "");
            }

            SetupCalls++;
            using var lease = ConductorLoopLease.Acquire(_stateDirectory);
            RecordVersion(StorePath, BreakingStep);
            return new(0, "setup finished", "");
        }

        private static SqliteConnection OpenStore(string path)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }

        private static void RecordVersion(string path, int version)
        {
            using var connection = OpenStore(path);
            StoreSchemaVersions.UpgradeToCurrent(connection, new StoreSchemaEntry(StoreName, "", StoreName + ".db", "fixture", version));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private sealed class ChildHost(SupervisorFixture fixture, string loopStdout, ConductorContinuityExitArtifact exitArtifact)
            : IConductorSupervisorProcessHost
        {
            public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                fixture.Requests.Add(request);
                Assert.InRange(fixture.Requests.Count, 1, 2);
                if (fixture.Requests.Count == 1)
                {
                    File.WriteAllText(request.StdoutPath, loopStdout);
                    ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, exitArtifact);
                    return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
                }

                if (request.CommandPrefix is not null)
                {
                    request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                    request.OnStandardOutputLine("LOOP_START tick=0");
                    for (var tick = 1; tick <= 3; tick++) request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                }
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 3, 1, false));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 101));
            }
        }

        private sealed class RehearsalHost : IConductorSupervisorProcessHost
        {
            public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (request.Arguments[0] == "conductor")
                {
                    Assert.Equal("setup", request.Arguments[1]);
                    var binding = WorkspaceInvocationBinding.Parse(request.Arguments);
                    Assert.True(binding.DisposableFixture);
                    RecordVersion(Path.Combine(binding.ExpectedStateDirectory!, StoreName + ".db"), BreakingStep);
                }
                else
                {
                    Assert.Equal(ConductorSuccessorSelfCheck.SubcommandName, request.Arguments[0]);
                }
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 200));
            }
        }

        private sealed class RecordingEvents : IRunEventStore
        {
            public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default) =>
                Task.FromResult(new RunEventRecord(1, evt.EventId ?? "fixture", evt.OccurredAt ?? DateTimeOffset.MinValue,
                    evt.EventType, evt.GoalId, evt.Operation, evt.Status, evt.Detail, evt.PayloadJson));

            public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0, string? goalId = null,
                int maxCount = 500, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
        }
    }
}
