using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the scenario owns its repositories and stores; process I/O and lease time are injected.
public sealed class GroupedGateV1SuccessorAdoptionScenarioTests : AcceptanceCohortWorkflowTests
{
    private const int FirstGeneration = 91001;
    private const int SecondGeneration = 91002;
    private const int HolderPid = 92001;
    private const string ImagePath = "C:\\dotnet.exe";

    [Fact]
    public void Successor_TwoTrainTicks_AdoptsDurableHolderExactlyOnce()
    {
        using var scenario = new Scenario();
        var now = DateTimeOffset.UtcNow;
        var firstAlive = true;
        var firstLaunches = 0;
        var launches = 0;
        var stops = 0;
        var events = new List<string>();
        var firstIdentity = new SpawnProcessIdentity(FirstGeneration, DateTimeOffset.UnixEpoch, ImagePath);
        var successorIdentity = new SpawnProcessIdentity(SecondGeneration, DateTimeOffset.UnixEpoch, ImagePath);
        var holder = new SpawnProcessIdentity(HolderPid, DateTimeOffset.UnixEpoch, ImagePath);
        var lease = new AcceptanceHolderLease(utcNow: () => now,
            classify: identity => identity == holder || identity == successorIdentity ||
                (identity == firstIdentity && firstAlive)
                ? SpawnTrackedProcessStatus.LiveMatch : SpawnTrackedProcessStatus.DeadOrRecycled,
            attach: _ => new EmptyContainment(),
            job: (_, identity, status, cancel) =>
            {
                Assert.Equal(holder, identity);
                Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, status);
                if (cancel) stops++;
                return new(true, cancel, "scenario-holder");
            },
            stopUnclaimed: _ => throw new InvalidOperationException("Holder must have claimed its lease"));
        var first = new ConductorGroupedGateAttemptCoordinator(scenario.AttemptRoot,
            generationId: FirstGeneration, utcNow: () => now,
            launch: attempt =>
            {
                firstLaunches++;
                using var claim = lease.Claim(AcceptanceHolderBinding.For(attempt), holder);
                return new(HolderPid, holder.StartedAt, holder.ImagePath);
            },
            isProcessAlive: pid => pid == HolderPid || (pid == FirstGeneration && firstAlive),
            stop: _ => { stops++; return true; }, holderLease: lease, generationIdentity: firstIdentity);
        var firstDriver = scenario.Driver(first);
        var firstTick = Run(firstDriver, ProjectTrainSelection(firstDriver, scenario.Goals), scenario.Goals);
        Assert.Contains("outcome=inflight", firstTick.Detail, StringComparison.Ordinal);
        var original = Assert.Single(first.ReadAll());
        Assert.Equal(1, firstLaunches);
        Assert.Equal("train", original.Kind);
        Assert.Equal(1, original.HolderContractVersion);
        Assert.Equal(3, original.Members.Count);
        Assert.Null(original.AdoptedByGenerationId);
        Assert.Equal(holder, lease.Read(AcceptanceHolderBinding.For(original)).Holder);

        firstAlive = false;
        now = now.AddSeconds(1);
        var successor = new ConductorGroupedGateAttemptCoordinator(scenario.AttemptRoot,
            generationId: SecondGeneration, utcNow: () => now,
            launch: _ => { launches++; return new(HolderPid, holder.StartedAt, holder.ImagePath); },
            isProcessAlive: pid => pid == HolderPid,
            stop: _ => { stops++; return true; }, eventSink: events.Add,
            holderLease: lease, generationIdentity: successorIdentity);
        Assert.True(successor.ShouldAdopt(original));
        var successorDriver = scenario.Driver(successor);

        for (var tick = 0; tick < 2; tick++)
        {
            now = now.AddSeconds(1);
            var result = Run(successorDriver,
                ProjectTrainSelection(successorDriver, scenario.Goals), scenario.Goals);

            Assert.Contains("outcome=inflight", result.Detail, StringComparison.Ordinal);
            var saved = Assert.Single(successor.ReadAll());
            Assert.Equal(original.AttemptId, saved.AttemptId);
            Assert.Equal(SecondGeneration, saved.AdoptedByGenerationId);
            Assert.Null(saved.ReconciledAt);
            var active = successorDriver.GetActiveCohortGateMemberGoalIds();
            Assert.Equal(original.Members.Count, active.Count);
            Assert.True(active.ToHashSet(StringComparer.Ordinal).SetEquals(
                original.Members.Select(member => member.GoalId)));
        }

        Assert.Single(events, line => line.StartsWith("ACCEPTANCE_COHORT_ADOPTED ", StringComparison.Ordinal));
        Assert.DoesNotContain(events, line => line.StartsWith("ACCEPTANCE_COHORT_ADOPTION_REFUSED ", StringComparison.Ordinal));
        Assert.Equal(0, launches);
        Assert.Equal(0, stops);
    }

    [Fact]
    public void Successor_AdoptedV1Attempt_ReconcilesToChildPublishedVerdict()
    {
        const string childVerdict = "passed";
        const string childDetail = "holder published a passing train result";
        const string receiptId = "grouped-v1-adopted";
        const string holderExitReason = "scenario-holder-exited";
        using var scenario = new Scenario();
        var now = DateTimeOffset.UtcNow;
        var firstAlive = true;
        var holderAlive = true;
        var launches = 0;
        var stops = 0;
        var events = new List<string>();
        var firstIdentity = new SpawnProcessIdentity(FirstGeneration, DateTimeOffset.UnixEpoch, ImagePath);
        var successorIdentity = new SpawnProcessIdentity(SecondGeneration, DateTimeOffset.UnixEpoch, ImagePath);
        var holder = new SpawnProcessIdentity(HolderPid, DateTimeOffset.UnixEpoch, ImagePath);
        Func<ConductorGroupedGateAttempt, ConductorGroupedGateLaunchResult> launch =
            _ => { launches++; return new(HolderPid, holder.StartedAt, holder.ImagePath); };
        Func<ConductorGroupedGateAttempt, bool> stop = _ => { stops++; return true; };
        var lease = new AcceptanceHolderLease(utcNow: () => now,
            classify: identity => identity == successorIdentity ||
                (identity == firstIdentity && firstAlive) || (identity == holder && holderAlive)
                ? SpawnTrackedProcessStatus.LiveMatch : SpawnTrackedProcessStatus.DeadOrRecycled,
            attach: _ => new EmptyContainment(),
            job: (_, identity, status, cancel) =>
            {
                Assert.Equal(holder, identity);
                if (cancel) stops++;
                return status == SpawnTrackedProcessStatus.LiveMatch
                    ? new(true, cancel, "scenario-holder")
                    : new(false, true, holderExitReason);
            },
            stopUnclaimed: _ => { stops++; return false; });
        var first = new ConductorGroupedGateAttemptCoordinator(scenario.AttemptRoot,
            generationId: FirstGeneration, utcNow: () => now, launch: launch, stop: stop,
            isProcessAlive: pid => (pid == HolderPid && holderAlive) || (pid == FirstGeneration && firstAlive),
            holderLease: lease, generationIdentity: firstIdentity);
        var selection = ProjectTrainSelection(scenario.Driver(first), scenario.Goals);
        var mainRevision = selection.Members[0].MainRevision;
        var members = selection.BindMembers(
            id => scenario.Goals.Single(goal => goal.Id == id).AuthoritativeBrief.Version);
        MergeTrainIdentity trainIdentity;
        ConductorGroupedGateAttempt pending;
        using (var train = GoalWorktrees.CreateMergeTrainWorkspace(
            scenario.Repo, mainRevision, members, TrunkBranchName.Default))
        {
            Assert.Equal(selection.Members.Count, train.Members.Count);
            var changedFiles = train.Members.SelectMany(member => member.LandingPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var manifest = GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(train.Path, changedFiles);
            trainIdentity = MergeTrainIdentity.Create(train.Members, mainRevision, train.TreeRevision, manifest);
            pending = first.Create("train", selection.Members, mainRevision, train.TreeRevision,
                manifest, trainIdentity.Value, scenario.Repo, ConductorAutonomyPolicy.Permissive);
        }

        // Establish the predecessor's launched attempt and claimed lease without executing a gate.
        ConductorGroupedGateAttemptCoordinator.Save(pending);
        var binding = AcceptanceHolderBinding.For(pending);
        lease.Reserve(binding, firstIdentity);
        using var claim = lease.Claim(binding, holder);
        var original = Assert.IsType<ConductorGroupedGateAttempt>(
            ConductorGroupedGateAttemptCoordinator.TryClaimOwner(pending.MetadataPath,
                HolderPid, holder.StartedAt, holder.ImagePath));
        Assert.Equal(1, original.HolderContractVersion);
        Assert.Equal(FirstGeneration, original.LaunchingGenerationId);
        Assert.Null(original.AdoptedByGenerationId);
        Assert.True(first.ReservesCapacity(original));
        Assert.Equal(0, launches);
        Assert.Equal(0, stops);

        firstAlive = false;
        now = now.AddSeconds(1);
        var successor = new ConductorGroupedGateAttemptCoordinator(scenario.AttemptRoot,
            generationId: SecondGeneration, utcNow: () => now, launch: launch, stop: stop,
            isProcessAlive: pid => pid == HolderPid && holderAlive, eventSink: events.Add,
            holderLease: lease, generationIdentity: successorIdentity);
        var successorDriver = scenario.Driver(successor);
        var successorSelection = ProjectTrainSelection(successorDriver, scenario.Goals);
        var adoptionTick = Run(successorDriver, successorSelection, scenario.Goals);
        Assert.Contains("outcome=inflight", adoptionTick.Detail, StringComparison.Ordinal);
        var adopted = Assert.Single(successor.ReadAll());
        Assert.Equal(original.AttemptId, adopted.AttemptId);
        Assert.Equal(SecondGeneration, adopted.AdoptedByGenerationId);
        Assert.Null(adopted.ReconciledAt);
        Assert.True(successor.ReservesCapacity(adopted));
        Assert.Equal(0, launches);
        Assert.Equal(0, stops);

        var trx = WritePassingTrx(scenario.Repo, "grouped-v1-adopted.trx");
        new MergeTrainAcceptanceStore(Path.Combine(scenario.OrchestratorDirectory,
            "merge-train-acceptance.db")).SaveGateReceipt(new MergeTrainReceipt(
            receiptId, trainIdentity, MergeTrainGateOutcome.Passed, now, 1, [], 0, [trx], ValidForLanding: true));
        File.WriteAllText(original.ResultPath, GroupedGateChildResultDocument.Serialize(original.IdentityValue,
            new ConductorGroupedGateOutcome(childVerdict, receiptId) { Detail = childDetail }));
        File.WriteAllText(original.ExitCodePath, "0");
        holderAlive = false;
        now = now.AddSeconds(1);

        var reconcileTick = Run(successorDriver, successorSelection, scenario.Goals);

        var saved = Assert.Single(successor.ReadAll());
        Assert.Equal(original.AttemptId, saved.AttemptId);
        Assert.Equal(SecondGeneration, saved.AdoptedByGenerationId);
        Assert.Equal(now, saved.ReconciledAt);
        Assert.Equal("Reconciled", saved.Outcome);
        Assert.Equal("child-result-published", saved.Detail);
        var attemptEvents = events.Where(line => line.Split([' ', '='])
            .Contains(original.AttemptId, StringComparer.Ordinal)).ToArray();
        var completed = Assert.Single(attemptEvents,
            line => line.StartsWith("ACCEPTANCE_COHORT_CHILD_COMPLETED ", StringComparison.Ordinal));
        Assert.Contains($" attempt={original.AttemptId} ", completed, StringComparison.Ordinal);
        Assert.Contains($" reason={saved.Detail} result=completed verdict={childVerdict} receipt={receiptId} ",
            completed, StringComparison.Ordinal);
        Assert.EndsWith($" detail=\"{childDetail}\"", completed, StringComparison.Ordinal);
        Assert.Single(events, line => line.StartsWith("ACCEPTANCE_COHORT_ADOPTED ", StringComparison.Ordinal));
        Assert.DoesNotContain(events, line => line.StartsWith("ACCEPTANCE_COHORT_ADOPTION_REFUSED ", StringComparison.Ordinal));
        Assert.DoesNotContain(attemptEvents,
            line => line.StartsWith("ACCEPTANCE_COHORT_RECONCILED_DEAD ", StringComparison.Ordinal));

        var savedMetadata = File.ReadAllText(saved.MetadataPath);
        foreach (var forbidden in new[] { "owner-dead", "ProcessDied", "holder-tree-settled", "job-gone-after-custody" })
        {
            Assert.DoesNotContain(forbidden, savedMetadata, StringComparison.OrdinalIgnoreCase);
            Assert.All(attemptEvents, line => Assert.DoesNotContain(forbidden, line, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(receiptId, reconcileTick.RecordedReceipt?.ReceiptId);
        Assert.Equal(MergeTrainGateOutcome.Passed, reconcileTick.RecordedReceipt?.Outcome);
        Assert.False(successor.ReservesCapacity(saved));
        var released = lease.Read(binding);
        Assert.Equal("Released", released.Phase);
        Assert.Equal(holderExitReason, released.Receipts.Last().Reason);
        Assert.Equal(0, launches);
        Assert.Equal(0, stops);
    }

    private static ConductorMergeTrainRunResult Run(ConductorDriver driver,
        ConductorMergeTrainSelection selection, Goal[] goals) => driver.RunMergeTrain(selection, goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: true);

    private sealed class EmptyContainment : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Scenario : IDisposable
    {
        private readonly string _repo;
        private readonly AgentOrchestratorKernel _kernel;
        private readonly OrchestratorWorkspace _workspace;
        private readonly GoalWorktreeCleanupHooks _cleanup;
        internal Goal[] Goals { get; }
        internal string Repo => _repo;
        internal string OrchestratorDirectory => _workspace.OrchestratorDirectory;
        internal string AttemptRoot => Path.Combine(_workspace.OrchestratorDirectory, "grouped-gate-attempts");

        internal Scenario()
        {
            _repo = CreateReducedAcceptanceCohortRepository();
            try
            {
                AddAcceptanceManifest(_repo);
                _kernel = new AgentOrchestratorKernel();
                Goals = Enumerable.Range(0, 3).Select(index =>
                    CreateCompletedGoal(_kernel, $"Successor adoption member {index}", _repo)).ToArray();
                var paths = new[]
                {
                    "tests/Mcg.AgentOrchestrator.Core.Tests/First.cs",
                    "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Second.cs",
                    "tests/Mcg.AgentOrchestrator.Dashboard.Tests/Third.cs"
                };
                for (var index = 0; index < Goals.Length; index++)
                {
                    var revision = CreateWorktreeCandidate(_repo, Goals[index].Id, paths[index], $"member-{index}");
                    _kernel.RecordGoalRefinement(Goals[index].Id, new RefinedSpec(Goals[index].Objective,
                        ["The acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                        { AcceptanceGateOwnedAcceptanceCriteria = ["The acceptance gate passes"] });
                    _kernel.MapCriterionEvidenceOwner(Goals[index].Id, 0, 1,
                        CriterionEvidenceOwner.Acceptance, "test",
                        CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: revision);
                }
                _workspace = OrchestratorWorkspace.ForDirectory(_repo);
                _cleanup = CreateIsolatedCleanupContext(_repo).Hooks;
            }
            catch { DeleteDirectory(_repo); throw; }
        }

        internal ConductorDriver Driver(ConductorGroupedGateAttemptCoordinator coordinator)
        {
            var driver = new ConductorDriver(_kernel, _workspace, new SequenceAcceptanceVerifier([]),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), cleanupHooks: _cleanup);
            driver.EnableOwnedGroupedGateAttempts(coordinator);
            return driver;
        }

        public void Dispose() => DeleteDirectory(_repo);
    }
}
