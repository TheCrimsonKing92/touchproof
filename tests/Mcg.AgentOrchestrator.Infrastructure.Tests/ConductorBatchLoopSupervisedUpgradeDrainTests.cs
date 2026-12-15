using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopSupervisedUpgradeDrainTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    private const string ConductorSource = "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs";
    private const string RegistrySource = "src/Mcg.AgentOrchestrator.Execution/Persistence/StoreSchemaRegistry.cs";
    private const string StateMigrationSource = "src/Mcg.AgentOrchestrator.Execution/Persistence/StateDbMigrations.cs";
    private const string TimelineSource = "src/Mcg.AgentOrchestrator.Execution/Persistence/GoalTimelineStore.cs";
    private const string RecordedCommit = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void NoDeclaringSourceLanding_StartsNoUpgradeDrainAndAdmitsVerifiedGate()
    {
        var result = RunLanding([ConductorSource], new SupervisedPendingSchemaStepReader().Read);

        Assert.DoesNotContain("state=UpgradePending", result.Output, StringComparison.Ordinal);
        Assert.Contains("active=1 admitting=false liveGates=1 admittedGates=1", result.Output, StringComparison.Ordinal);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.Attempt?.Outcome);
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData(RegistrySource)]
    [Xunit.InlineData(StateMigrationSource)]
    [Xunit.InlineData(TimelineSource)]
    public void DeclaringSourceLanding_EmitsUpgradePendingThenDrainingAndAdmitsNoGate(string declaringSource)
    {
        AssertUpgradeDrain(RunLanding([ConductorSource, declaringSource], new SupervisedPendingSchemaStepReader().Read));
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData(RegistrySource)]
    [Xunit.InlineData(StateMigrationSource)]
    [Xunit.InlineData(TimelineSource)]
    public void UnrecordedDeclaringSourceLanding_StartsNoUpgradeDrainAndAdmitsVerifiedGate(string declaringSource)
    {
        WithQuiescenceRecord((_, reader) =>
        {
            var result = RunLanding([ConductorSource, declaringSource], reader.Read);

            Assert.DoesNotContain("state=UpgradePending", result.Output, StringComparison.Ordinal);
            Assert.Contains("active=1 admitting=false liveGates=1 admittedGates=1", result.Output, StringComparison.Ordinal);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.Attempt?.Outcome);
        });
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void RecordedDeclaringSourceLanding_EmitsUpgradePendingThenDrainingAndAdmitsNoGate()
    {
        WithQuiescenceRecord((record, reader) =>
        {
            var request = new ConductorSelfRelaunchRequest("landing", 1, ChangedFiles: [ConductorSource, RegistrySource]);
            Assert.Empty(reader.Read(request)!);
            record.Set(RecordedCommit, DateTimeOffset.UnixEpoch);
            Assert.Null(reader.Read(request));

            AssertUpgradeDrain(RunLanding([ConductorSource, RegistrySource], reader.Read,
                mergeCommit: "cccccccccccccccccccccccccccccccccccccccc"));
        });
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData("{")]
    [Xunit.InlineData("""{"version":2,"commit":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","recordedAtUtc":"2026-12-15T00:00:00Z"}""")]
    [Xunit.InlineData("""{"version":1,"commit":"abbreviated","recordedAtUtc":"2026-12-15T00:00:00Z"}""")]
    [Xunit.InlineData("""{"version":1,"recordedAtUtc":"2026-12-15T00:00:00Z"}""")]
    [Xunit.InlineData("""{"version":1,"commit":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}""")]
    public void UnreadableQuiescenceRecord_StartsUpgradeDrainAndAdmitsNoGate(string contents)
    {
        WithQuiescenceRecord((record, reader) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(record.Path)!);
            File.WriteAllText(record.Path, contents);

            Assert.Throws<InvalidDataException>(() => record.IsSet());
            AssertUpgradeDrain(RunLanding([RegistrySource], reader.Read));
        });
    }

    [Xunit.Fact]
    public void NonDeclaringLanding_DoesNotReadRecord()
    {
        WithQuiescenceRecord((record, reader) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(record.Path)!);
            File.WriteAllText(record.Path, "{");
            Assert.Empty(reader.Read(new("landing", 1, ChangedFiles: [ConductorSource]))!);
        });
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void ReaderException_StartsUpgradeDrainAndAdmitsNoGate()
    {
        AssertUpgradeDrain(RunLanding([ConductorSource], _ => throw new InvalidOperationException("Reader failed")));
    }

    [Xunit.Fact]
    public void UnavailableChangedFiles_RequireUpgradeDrain()
    {
        // Landings without a readable scope are suppressed before scheduling. Exercise the drain decision directly.
        var request = new ConductorSelfRelaunchRequest("landing", 1);

        Assert.True(SupervisedPendingSchemaStepReader.RequiresUpgradeDrain(new SupervisedPendingSchemaStepReader().Read, request));
    }

    private static void AssertUpgradeDrain((string Output, ConductorParallelAcceptanceAttempt? Attempt) result)
    {
        var pending = result.Output.IndexOf("LOOP_UPGRADE_DRAIN state=UpgradePending", StringComparison.Ordinal);
        Assert.True(pending >= 0, result.Output);
        Assert.True(result.Output.IndexOf("LOOP_UPGRADE_DRAIN state=Draining from=UpgradePending", StringComparison.Ordinal) > pending,
            result.Output);
        Assert.Contains("active=1 admitting=false liveGates=0 admittedGates=0", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("admittedGates=1", result.Output, StringComparison.Ordinal);
        Assert.Null(result.Attempt);
    }

    private static void WithQuiescenceRecord(
        Action<QuiescenceRequiredCommitRecord, SupervisedPendingSchemaStepReader> assertion)
    {
        var root = CreateTempDirectory("quiescence-required-record");
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            assertion(QuiescenceRequiredCommitRecord.ForOrchestratorDirectory(workspace.OrchestratorDirectory),
                SupervisedPendingSchemaStepReader.ForWorkspace(workspace));
        }
        finally { TryDeleteDirectory(root); }
    }

    private static (string Output, ConductorParallelAcceptanceAttempt? Attempt) RunLanding(
        IReadOnlyList<string> changedFiles,
        Func<ConductorSelfRelaunchRequest, IReadOnlyList<StateSchemaCompatibilityKind?>?> reader,
        string? mergeCommit = null)
    {
        var root = CreateTempDirectory("supervised-upgrade-drain");
        var completion = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        try
        {
            using var liveGateProbe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
            var now = DateTimeOffset.UnixEpoch;
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Land a conductor change");
            var worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Running worker");
            var task = worker.Tasks.Single();
            const string command = "worker Developer";
            kernel.RecordTaskDispatch(worker.Id, task.Id,
                new TaskDispatchRecord("test-worker", command, root, now, BaseCommit: "abc123"));
            kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(
                111, command, root, Path.Combine(root, "out"), Path.Combine(root, "err"), Path.Combine(root, "exit"),
                now, null, null, OwnedProcessIds: [111], ProcessIdentityStartedAt: now));

            const string main = "cccccccccccccccccccccccccccccccccccccccc";
            static string Branch(GoalId id) => id.Value.PadRight(40, 'a');
            IReadOnlyList<string> Paths(GoalId id) => id == landing.Id
                ? changedFiles : ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/DrainCandidate.cs"];

            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 2, AcceptanceCohortGatherWindowSeconds = 0 };
            var attemptRoot = Path.Combine(root, "attempts");
            var inline = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                executionDirectory: root, utcNow: () => now, runInline: true, tryRunPreSlot: PassingRun);
            var seed = inline.Evaluate(
                ConductorParallelAcceptanceCandidate.Create(landing, 0, Paths(landing.Id), Branch(landing.Id), main),
                policy, PassingRun).Attempt;
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, seed.Outcome);
            var exited = new HashSet<string>(StringComparer.Ordinal);
            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                executionDirectory: root, utcNow: () => now, isProcessAlive: pid => pid == Environment.ProcessId,
                classifyHolder: attempt => exited.Contains(attempt.AttemptId)
                    ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch,
                resultPublishedForTests: attempt => exited.Add(attempt.AttemptId),
                tryRunPreSlot: PassingRun, attemptCompletionGateForTests: completion);

            Goal? gate = null;
            var landed = false;
            var polls = 0;
            var handoffs = 0;
            var gateWasReady = false;
            var stopPath = Path.Combine(root, "stop");
            var eventPath = Path.Combine(root, "events.log");
            var driver = MakeDriver(
                getFacts: goal => goal.Id == landing.Id && landed
                    ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                    : new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: _ => DispatchStartOutcome.Started(),
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                land: goal =>
                {
                    Assert.Equal(landing.Id, goal.Id);
                    landed = true;
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                        new LandingDecision.Promote(), "integration", true, "Landed", MergeCommitSha: mergeCommit);
                },
                classifyRisk: _ => ChangeRiskTier.DocsOnly,
                getLandingFileScopes: goal => Paths(goal.Id),
                isVerificationGateSatisfied: goal => kernel.BuildVerificationGate(goal.Id).IsSatisfied,
                parallelAcceptanceAttemptCoordinator: attempts,
                resolveAcceptanceHeads: goal => (Branch(goal.Id), main),
                gateReadyCandidateProjector: new GateReadyCandidateProjector(
                    id => new GateReadyCandidateRevisionPair(Branch(id), main),
                    id => new GateReadyLandingScopeObservation(true, Paths(id)),
                    (_, _, _) => new GateReadyMergeTreeObservation(true)),
                utcNow: () => now, executionDirectory: root, mergeTrainsEnabled: false);

            var output = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                utcNow: () => now, readRelaunchDrainCap: () => "3",
                readPendingSchemaStepKinds: reader,
                countLiveGroupedGates: () => 0,
                conductEventLogWriter: new ConductEventLogWriter(eventPath, utcNow: () => now),
                selfRelaunchEnabled: true,
                selfRelaunch: _ =>
                {
                    handoffs++;
                    return ConductorLiveGroupedGateCountTests.Handoff();
                }).Run(kernel, driver, policy, stopPath, maxIterations: 6,
                    watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true, sleepFunc: _ =>
                    {
                        switch (++polls)
                        {
                            case 1:
                                gate = CreateVerifiedSimpleGoal(kernel, "Ready acceptance");
                                gateWasReady = driver.ProjectGateReadyCandidate(gate, policy)
                                    is GateReadyCandidateProjectionResult.Ready;
                                now += TimeSpan.FromMinutes(1);
                                break;
                            case 2:
                                CompleteDispatchedTask(kernel, worker, task, now, "def456");
                                now += TimeSpan.FromMinutes(1);
                                break;
                            case 3 when completion.HeldCount > 0:
                                completion.RequiredHandleForTests(gate!.Id.Value).CompleteForTests();
                                break;
                        }
                        return false;
                    }));

            Assert.True(landed);
            Assert.NotNull(ReadAttempt(seed.MetadataPath).ReconciledAt);
            Assert.NotNull(gate);
            Assert.True(gateWasReady, "The Verified goal must be eligible on the drain tick.");
            Assert.Equal(1, handoffs);
            return (output, attempts.TryReadLatest(gate.Id.Value));
        }
        finally
        {
            try { completion.CompleteAllForTests(); }
            finally { TryDeleteDirectory(root); }
        }
    }

    public sealed class SupervisedPendingSchemaStepReaderTests
    {
        [Xunit.Fact]
        public void InventoryAndPlanSourcesAreClassifiedAsDeclaring()
        {
            var reader = new SupervisedPendingSchemaStepReader();
            Assert.Empty(reader.Read(new("landing", 1, ChangedFiles: [ConductorSource]))!);
            var repository = VerifiedRepositoryRoot.Find();
            var planDirectory = CreateTempDirectory("supervised-store-setup-plan");
            try
            {
                var plan = StoreSetupRunner.Plan(planDirectory, includeState: true);
                Assert.Contains(plan, entry => entry.StoreName == StateDbMigrations.StoreName);
                foreach (var entry in plan)
                {
                    var source = StoreSchemaRegistry.Inventory.FirstOrDefault(store => store.StoreName == entry.StoreName)?.SourceFile
                        ?? SupervisedPendingSchemaStepReader.TryGetDeclaringSource(entry.StoreName);
                    Assert.False(string.IsNullOrEmpty(source), $"Plan store '{entry.StoreName}' needs a declaring source.");
                    AssertDeclaring(source!);
                }

                foreach (var entry in StoreSchemaRegistry.Inventory)
                    AssertDeclaring(entry.SourceFile);

                Assembly[] assemblies = [typeof(StoreSchemaRegistry).Assembly, typeof(ConductorBatchLoop).Assembly,
                    typeof(MultiRepositoryLandingRecordStore).Assembly];
                var attributes = assemblies.SelectMany(assembly => assembly.GetTypes())
                    .SelectMany(type => type.GetMembers(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic |
                                                       BindingFlags.Instance | BindingFlags.Static))
                    .SelectMany(member => member.GetCustomAttributes<StoreSchemaSourceAttribute>(inherit: false)).ToArray();
                Assert.NotEmpty(attributes);
                foreach (var attribute in attributes)
                    AssertDeclaring(attribute.SourceFile);

                AssertDeclaring(RegistrySource);
            }
            finally { TryDeleteDirectory(planDirectory); }

            void AssertDeclaring(string path)
            {
                Assert.True(File.Exists(Path.Combine(repository, path)), $"Declaring source does not exist: '{path}'.");
                Assert.Null(reader.Read(new("landing", 1, ChangedFiles: [path])));
            }
        }

        [Xunit.Fact]
        public void OnlyNonDeclaringPathsReturnAnEmptyList()
        {
            var reader = new SupervisedPendingSchemaStepReader();

            Assert.Empty(reader.Read(new("landing", 1, ChangedFiles: []))!);
            Assert.Empty(reader.Read(new("landing", 1, ChangedFiles: [ConductorSource, "tests/StoreSchemaRegistry.cs"]))!);
        }

        [Xunit.Theory]
        [Xunit.InlineData("./SRC/MCG.AGENTORCHESTRATOR.EXECUTION/PERSISTENCE/STORESCHEMAREGISTRY.CS")]
        [Xunit.InlineData(@".\src\Mcg.AgentOrchestrator.Execution\Persistence\StoreSchemaRegistry.cs")]
        [Xunit.InlineData("/absolute/file.cs")]
        [Xunit.InlineData(@"C:\absolute\file.cs")]
        [Xunit.InlineData("src/../file.cs")]
        [Xunit.InlineData(" ")]
        public void DeclaringOrUnrelatablePathsReturnUnknown(string path)
        {
            Assert.Null(new SupervisedPendingSchemaStepReader().Read(new("landing", 1, ChangedFiles: [path])));
        }

        [Xunit.Theory]
        [Xunit.InlineData(RegistrySource, ConductorSource)]
        [Xunit.InlineData(ConductorSource, RegistrySource)]
        public void EitherKnownSideOfARenameCanBeDeclaring(string oldPath, string newPath)
        {
            Assert.Null(new SupervisedPendingSchemaStepReader().Read(new("landing", 1, ChangedFiles: [oldPath, newPath])));
        }

        [Xunit.Fact]
        public void InventoryFailureReturnsUnknown()
        {
            var reader = new SupervisedPendingSchemaStepReader(() => throw new InvalidOperationException("Inventory unavailable"));

            Assert.Null(reader.Read(new("landing", 1, ChangedFiles: [ConductorSource])));
        }
    }
}
