using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OuterTrainSurvivorReceiptLandingTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void EjectedMember_SurvivorsLandFromReceiptBeforeSoloAdmission()
    {
        Exercise("same");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unrelated")]
    public void UncoveredLiveMember_KeepsEntireTrainExcluded(string evidence)
    {
        Exercise(evidence);
    }

    [Fact]
    public void LaterOrUndatedRegistration_KeepsItsSlot()
    {
        var fixture = CreateSurvivorTrain();
        try
        {
            var (_, kernel, goals, driver, _, store, receipt) = fixture;
            store.RecordEjections(Assert.IsType<string>(receipt.GateAttemptId),
                [new(goals[2].Id, MergeTrainEjectionReason.RedAttributedMember, [], "red member")]);
            var guard = CurrentGuard(kernel, goals, driver, store);
            var registration = Assert.Single(Runs(driver));
            foreach (var start in new[] { receipt.CompletedAt.AddTicks(1), default })
            {
                Runs(driver)[registration.Key] = registration.Value with { StartedAt = start };
                Assert.Equal(start, Assert.Single(guard.Capacity(driver, out _).ActiveRoots).StartedAt);
            }
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }

    private static PassedReceiptMemberAdmissionGuard CurrentGuard(AgentOrchestratorKernel kernel,
        Goal[] goals, ConductorDriver driver, MergeTrainAcceptanceStore store)
    {
        var candidates = goals.Select(goal => new ConductorSpeculativeAcceptanceCandidate(goal.Id,
            driver.ProjectGroupedAdmissionCandidate(goal, ConductorAutonomyPolicy.Permissive, kernel))).ToArray();
        return PassedReceiptMemberAdmissionGuard.ReadCurrent(store, candidates, 0, message => Assert.Fail(message));
    }

    private static void Exercise(string evidence)
    {
        var fixture = CreateSurvivorTrain();
        try
        {
            var (repo, kernel, goals, driver, verifier, store, receipt) = fixture;
            var survivors = goals[..2];
            var attempt = Assert.IsType<string>(receipt.GateAttemptId);
            if (evidence != "missing")
                store.RecordEjections(evidence == "same" ? attempt : "another-attempt",
                    [new(goals[2].Id, MergeTrainEjectionReason.RedAttributedMember, [], "red member")]);

            var guard = CurrentGuard(kernel, goals, driver, store);
            var active = guard.Capacity(driver, out var registered);
            var root = Assert.Single(registered.ActiveRoots);
            var (all, excluded) = LiveAcceptanceOccupantListing.LandingExclusions(driver, 0, _ => { }, registered, active);
            Assert.True(all.SetEquals(goals.Select(goal => goal.Id.Value)));
            if (evidence == "same")
            {
                Assert.Empty(active.ActiveRoots);
                Assert.All(survivors, goal => Assert.DoesNotContain(goal.Id.Value, excluded));
            }
            else
            {
                Assert.Equal(root, Assert.Single(active.ActiveRoots));
                Assert.True(all.SetEquals(excluded));
            }

            var pending = new BackgroundGateStartHarness();
            pending.Capture(driver);
            var landings = new List<ConductorLandingReceipt>();
            driver.SuccessfulLandingSink = landings.Add;
            var tick = RunOneTick(repo, kernel, driver, ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = 1 });
            var lines = tick.ProgressLines ?? [];
            Assert.Equal(0, pending.StartCount);
            Assert.Equal(1, verifier.RunCount);
            var attempts = Path.Combine(OrchestratorWorkspace.ForDirectory(repo).OrchestratorDirectory,
                "acceptance-gate-attempts");
            foreach (var survivor in survivors)
            {
                var directory = Path.Combine(attempts, survivor.Id.Value);
                if (Directory.Exists(directory))
                    Assert.Empty(Directory.EnumerateFiles(directory, "*.attempt.json"));
            }
            // A hold echoes the registered outer gate's outcome=inflight even when no new gate starts.
            foreach (var goal in survivors)
            {
                var held = lines.Any(line => line.StartsWith("ACCEPTANCE_COHORT ", StringComparison.Ordinal) &&
                    line.Contains($" goal={goal.Id.Value[..8]} result=held ", StringComparison.Ordinal));
                Assert.Equal(evidence != "same", held);
            }
            if (evidence == "same")
            {
                Assert.Contains(lines, line => line.Contains(
                    $"outcome=passed attempts=1 landings=2 receipt={receipt.ReceiptId}", StringComparison.Ordinal));
                Assert.All(survivors, goal => Assert.Equal(GoalStatus.Completed, goal.Status));
                Assert.Equal(survivors.Select(goal => goal.Id.Value).Order(StringComparer.Ordinal),
                    landings.Select(landing => landing.GoalId).Order(StringComparer.Ordinal));
            }
            else
            {
                Assert.Empty(landings);
                Assert.All(goals, goal => Assert.NotEqual(GoalStatus.Completed, goal.Status));
                Assert.DoesNotContain(lines, line => line.Contains($"receipt={receipt.ReceiptId}", StringComparison.Ordinal));
            }
        }
        finally
        {
            DeleteDirectory(fixture.Repo);
        }
    }
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_cohortGateRuns")]
    private static extern ref System.Collections.Concurrent.ConcurrentDictionary<string, CohortGateRun> Runs(ConductorDriver driver);

    private static BatchTickSummary RunOneTick(string repo, AgentOrchestratorKernel kernel,
        ConductorDriver driver, ConductorAutonomyPolicy policy)
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        BatchTickSummary? observed = null;
        AdmissionFactsTestData.Warm(driver, kernel);
        var loop = new ConductorBatchLoop();
        _ = loop.Run(kernel, driver, policy,
            Path.Combine(repo, "stop-does-not-exist"), maxIterations: 1,
            onTick: summary => observed = summary);
        return Assert.IsType<BatchTickSummary>(observed);
    }

    private static (string Repo, AgentOrchestratorKernel Kernel, Goal[] Goals, ConductorDriver Driver,
        SequenceAcceptanceVerifier Verifier, MergeTrainAcceptanceStore Store, MergeTrainReceipt Receipt)
        CreateSurvivorTrain()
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
        var selection = ProjectTrainSelection(driver, goals[..2]);
        var started = driver.RunMergeTrain(selection, goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: true);
        Assert.Contains("outcome=inflight", started.Detail, StringComparison.Ordinal);
        var store = new MergeTrainAcceptanceStore(
            Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var receipt = Assert.Single(store.ReadPassedReceiptsForGoal(goals[0].Id));
        Assert.Equal(1, verifier.RunCount);
        var root = Assert.IsType<CohortGateRun>(registered);
        Assert.True(root.Completion.Task.IsCompletedSuccessfully);
        var members = goals.Select(goal => goal.Id.Value).ToHashSet(StringComparer.Ordinal);
        driver.SweepCompletedCohortGateRuns();
        Runs(driver)[ConductorDriver.TrainGateRunIdentity(members)] = root with
        {
            MemberGoalIds = members,
            Completion = new TaskCompletionSource()
        };
        return (repo, kernel, goals, driver, verifier, store, receipt);
    }

    private static Goal[] CreateReadyGoals(AgentOrchestratorKernel kernel, string repo,
        string label, int count)
    {
        var paths = new[]
        {
            "tests/Mcg.AgentOrchestrator.Core.Tests/ReceiptFirst.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ReceiptSecond.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/ReceiptThird.cs"
        };
        var goals = Enumerable.Range(0, count)
            .Select(index => CreateCompletedGoal(kernel, $"{label} {index}", repo)).ToArray();
        for (var index = 0; index < count; index++)
        {
            var goal = goals[index];
            var candidate = CreateWorktreeCandidate(repo, goal.Id, paths[index], $"{label} {index}");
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
