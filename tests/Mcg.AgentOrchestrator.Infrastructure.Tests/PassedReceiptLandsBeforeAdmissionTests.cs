using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PassedReceiptLandsBeforeAdmissionTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void CompletedGateWidthOne_NextTickLandsTrainAndAdmitsNoNewTrain()
    {
        var fixture = CreatePassedTrain(keepRegistration: true);
        try
        {
            var (repo, kernel, goals, driver, verifier, _, receipt) = fixture;
            var pending = new BackgroundGateStartHarness();
            pending.Capture(driver);
            var landings = new List<ConductorLandingReceipt>();
            driver.SuccessfulLandingSink = landings.Add;
            Assert.All(goals, goal => Assert.Equal(GoalStatus.Verified, goal.Status));
            var tick = RunOneTick(repo, kernel, driver, ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = 1 });
            var lines = tick.ProgressLines ?? [];
            Assert.Contains(lines, line => line.Contains(
                $"outcome=passed attempts=1 landings=3 receipt={receipt.ReceiptId}", StringComparison.Ordinal));
            Assert.All(goals, goal => Assert.Equal(GoalStatus.Completed, goal.Status));
            Assert.Equal(goals.Length, landings.Count);
            Assert.DoesNotContain(lines, line => line.Contains("outcome=inflight", StringComparison.Ordinal));
            Assert.Equal(0, pending.StartCount);
            Assert.Equal(1, verifier.RunCount);
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    [Fact]
    public void Census_CompletedPassedTrainMemberNotListed_RunningGateMemberStillListed()
    {
        var fixture = CreatePassedTrain(keepRegistration: true);
        try
        {
            var (repo, kernel, goals, driver, _, store, receipt) = fixture;
            var running = CreateReadyGoals(kernel, repo, "Running", 2, offset: 3);
            Assert.True(driver.TryRegisterCohortGateRunForTests(ProjectSelection(driver, running[0], running[1]), new()));
            var capacity = driver.GetActiveAcceptanceCohortCapacity();
            var first = goals.Select(goal => goal.Id.Value).Order(StringComparer.Ordinal).First();
            var before = ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(), capacity, []);
            Assert.Contains($"goal:{first[..8]}", before.Occupants);
            var filtered = LiveAcceptanceOccupantListing.WithoutPassedTrainRoots(capacity, store.ReadWaitingPassedReceipts());
            var after = ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(), filtered, []);
            Assert.DoesNotContain(after.Entries, entry => entry.GoalIds.Contains(first));
            Assert.All(running, goal => Assert.Contains(goal.Id.Value, Assert.Single(after.Entries).GoalIds));
            var parent = Assert.Single(capacity.ActiveRoots, root => root.MemberGoalIds.Contains(first));
            var identity = receipt.Identity;
            var survivor = receipt with
            {
                Identity = MergeTrainIdentity.Create(identity.Members.Skip(1).ToArray(), identity.ObservedMainRevision,
                    identity.TrainTreeRevision, identity.ManifestIdentity)
            };
            Assert.Equal(parent, Assert.Single(LiveAcceptanceOccupantListing.WithoutPassedTrainRoots(
                new([parent]), [survivor]).ActiveRoots));
            foreach (var uncertain in new[]
            {
                parent with { StartedAt = default },
                parent with { StartedAt = receipt.CompletedAt.AddTicks(1) }
            })
                Assert.Equal(uncertain, Assert.Single(LiveAcceptanceOccupantListing.WithoutPassedTrainRoots(
                    new([uncertain]), [receipt]).ActiveRoots));
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    [Fact]
    public void Guard_RemovesEveryMemberOfQualifyingReceipt()
    {
        var fixture = CreatePassedTrain();
        try
        {
            var (_, kernel, goals, driver, _, store, receipt) = fixture;
            var candidates = goals.Select(goal => new ConductorSpeculativeAcceptanceCandidate(goal.Id,
                driver.ProjectGroupedAdmissionCandidate(goal, ConductorAutonomyPolicy.Permissive, kernel))).ToArray();
            var waiting = store.ReadWaitingPassedReceipts();
            var qualifying = PassedReceiptMemberAdmissionGuard.Qualifying(waiting, candidates);
            var members = PassedReceiptMemberAdmissionGuard.ProtectedMembers(qualifying);
            Assert.Equal(goals.Select(goal => goal.Id.Value).Order(StringComparer.Ordinal), members.Order(StringComparer.Ordinal));
            Assert.Empty(PassedReceiptMemberAdmissionGuard.Qualifying([receipt with { ValidForLanding = false }], candidates));
            Assert.Empty(PassedReceiptMemberAdmissionGuard.Qualifying([], candidates));
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    [Fact]
    public void BlockedValidReceipt_NoNewTrainFormedFromItsMembers()
    {
        var fixture = CreatePassedTrain();
        try
        {
            var (repo, kernel, goals, driver, _, store, receipt) = fixture;
            // Suppression declines landing without placing a member wait on the ready peers.
            var members = ProjectTrainSelection(driver, goals).Members;
            Assert.Equal(3, members.Count);
            store.SuppressPair(GroupedPairFingerprint.Compute(members[0], members[1]), "prior-red-pair");
            store.SuppressPair(GroupedPairFingerprint.Compute(members[1], members[0]), "prior-red-pair");
            var candidates = goals.Select(goal => new ConductorSpeculativeAcceptanceCandidate(goal.Id,
                driver.ProjectGateReadyCandidate(goal, ConductorAutonomyPolicy.Permissive))).ToArray();
            var replacement = Assert.IsType<ConductorMergeTrainSelection>(
                ConductorMergeTrainSelector.Select(candidates, driver.ReadSuppressedGroupedPairs()));
            Assert.Equal(2, replacement.Members.Count);
            var pending = new BackgroundGateStartHarness();
            pending.Capture(driver);
            var tick = RunOneTick(repo, kernel, driver, ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = 3 });
            Assert.Contains(tick.ProgressLines ?? [], line => line.Contains(
                $"receipt={receipt.ReceiptId} reason=SuppressedPair", StringComparison.Ordinal));
            Assert.Equal(receipt.ReceiptId, Assert.Single(store.ReadWaitingPassedReceipts()).ReceiptId);
            Assert.DoesNotContain(tick.ProgressLines ?? [], line => line.Contains("ACCEPTANCE_TRAIN", StringComparison.Ordinal) &&
                line.Contains("outcome=inflight", StringComparison.Ordinal));
            Assert.All(goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    [Fact]
    public void StaleMainReceipt_ReportedStaleInvalidatedAndMembersRegated()
    {
        var fixture = CreatePassedTrain();
        try
        {
            var (repo, kernel, goals, driver, _, _, receipt) = fixture;
            File.WriteAllText(Path.Combine(repo, "advance.txt"), "later main");
            RunGit(repo, "add", "advance.txt");
            RunGit(repo, "commit", "-m", "Advance main");
            var pending = new BackgroundGateStartHarness();
            pending.Capture(driver);
            var log = Path.Combine(repo, "conduct.jsonl");
            var tick = RunOneTick(repo, kernel, driver, ConductorAutonomyPolicy.Permissive, log);
            Assert.Contains(File.ReadAllLines(log), line => line.Contains("TRAIN_RECEIPT_STALE", StringComparison.Ordinal) &&
                line.Contains(receipt.ReceiptId, StringComparison.Ordinal) && line.Contains("moved=main", StringComparison.Ordinal));
            Assert.Contains(tick.ProgressLines ?? [], line => line.Contains("ACCEPTANCE_TRAIN", StringComparison.Ordinal) &&
                line.Contains("outcome=inflight", StringComparison.Ordinal));
            Assert.Equal(1, pending.StartCount);
            Assert.All(goals, goal => Assert.Contains(goal.Id.Value, driver.GetActiveCohortGateMemberGoalIds()));
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    // Keep the registered train visible until the next sweep, independently of the gate verdict.
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_cohortGateRuns")]
    private static extern ref System.Collections.Concurrent.ConcurrentDictionary<string, CohortGateRun> Runs(ConductorDriver driver);

    private static BatchTickSummary RunOneTick(string repo, AgentOrchestratorKernel kernel,
        ConductorDriver driver, ConductorAutonomyPolicy policy, string? logPath = null, ConductorBatchLoop? loop = null)
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        BatchTickSummary? observed = null;
        AdmissionFactsTestData.Warm(driver, kernel);
        loop ??= new ConductorBatchLoop(conductEventLogWriter: logPath is null ? null :
            new ConductEventLogWriter(logPath));
        _ = loop.Run(kernel, driver, policy,
            Path.Combine(repo, "stop-does-not-exist"), maxIterations: 1,
            onTick: summary => observed = summary);
        return Assert.IsType<BatchTickSummary>(observed);
    }

    private static (string Repo, AgentOrchestratorKernel Kernel, Goal[] Goals, ConductorDriver Driver,
        SequenceAcceptanceVerifier Verifier, MergeTrainAcceptanceStore Store, MergeTrainReceipt Receipt)
        CreatePassedTrain(bool keepRegistration = false)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        AddAcceptanceManifest(repo);
        var kernel = new AgentOrchestratorKernel();
        var goals = CreateReadyGoals(kernel, repo, "Passed train", 3);
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var verifier = new SequenceAcceptanceVerifier(
            [new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [new AcceptanceCheckResult("passed train", true, 0, null)],
                TestResultPaths: [WritePassingTrx(repo, "passed-train-green.trx")])]);
        var cleanup = CreateIsolatedCleanupContext(repo);
        var driver = new ConductorDriver(kernel, workspace, verifier,
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
            runAcceptanceAttemptsInCurrentProcess: true, cleanupHooks: cleanup.Hooks);
        CohortGateRun? registered = null;
        driver.SetCohortGateBackgroundStartForTests(action =>
        {
            registered = Assert.Single(Runs(driver)).Value;
            action();
        });
        var selection = ProjectTrainSelection(driver, goals);
        var started = driver.RunMergeTrain(selection, goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: true);
        Assert.Contains("outcome=inflight", started.Detail, StringComparison.Ordinal);
        var store = new MergeTrainAcceptanceStore(
            Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var receipt = Assert.Single(store.ReadPassedReceiptsForGoal(goals[0].Id));
        Assert.Equal(1, verifier.RunCount);
        var root = Assert.IsType<CohortGateRun>(registered);
        Assert.True(root.Completion.Task.IsCompletedSuccessfully);
        if (keepRegistration)
        {
            var key = ConductorDriver.TrainGateRunIdentity(root.MemberGoalIds);
            Runs(driver)[key] = root with { Completion = new TaskCompletionSource() };
        }
        return (repo, kernel, goals, driver, verifier, store, receipt);
    }

    private static Goal[] CreateReadyGoals(AgentOrchestratorKernel kernel, string repo,
        string label, int count, int offset = 0)
    {
        var paths = new[]
        {
            "tests/Mcg.AgentOrchestrator.Core.Tests/ReceiptFirst.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ReceiptSecond.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/ReceiptThird.cs",
            "tests/Mcg.AgentOrchestrator.Core.Tests/ReceiptFourth.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ReceiptFifth.cs"
        };
        var goals = Enumerable.Range(0, count)
            .Select(index => CreateCompletedGoal(kernel, $"{label} {index}", repo)).ToArray();
        for (var index = 0; index < count; index++)
        {
            var goal = goals[index];
            var candidate = CreateWorktreeCandidate(repo, goal.Id, paths[offset + index], $"{label} {index}");
            kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
            {
                AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
            });
            kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1,
                CriterionEvidenceOwner.Acceptance, "test",
                CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: candidate);
        }
        return goals;
    }
}
