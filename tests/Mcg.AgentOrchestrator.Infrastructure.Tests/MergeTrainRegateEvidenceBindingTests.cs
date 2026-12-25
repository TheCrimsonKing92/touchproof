using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each case owns its train store, repositories, verifier and lane artifacts.
public sealed class MergeTrainRegateEvidenceBindingTests(
    CohortCandidateTemplate template, WorktreeSetupTemplate setupTemplate)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>, IClassFixture<WorktreeSetupTemplate>
{
    [Fact]
    public async Task SurvivorRegate_IdentityWithInvalidatedReceipt_RunsWithoutReuseAndBindsOwnAttemptPaths()
    {
        await WithTrain(async (driver, kernel, goals, store, verifier) =>
        {
            var pair = new[] { goals[0], goals[2] };
            var original = PassGate(driver, pair);
            var earlier = Assert.Single(verifier.Gates);
            var id = original.Identity.Value;
            store.InvalidateLanding(id, MergeTrainInvalidationReason.UnusedPassedExpired, "Expired pass");
            Assert.Null(store.TryReadReceipt(id));
            Assert.NotNull(store.TryReadInvalidation(id));

            var selection = ProjectTrainSelection(driver, goals);
            Assert.Equal(3, selection.Members.Count);
            kernel.RequestHumanInputDeduplicated(goals[1].Id, null, "Missing landing evidence",
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "Acceptance");
            var result = driver.RunMergeTrain(selection, goals, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(goals[1].Id, Assert.Single(result.Ejections).GoalId);
            Assert.Equal(id, result.Receipt!.Identity.Value);
            Assert.Equal(3, verifier.Gates.Count);
            Assert.False(verifier.Gates[1].Forced);
            var survivor = verifier.Gates[2];
            Assert.True(survivor.Forced);
            Assert.NotEqual(earlier.Id, survivor.Id);
            Assert.True(File.Exists(earlier.Path));
            // The receipt store prefixes the copied TRX filename with its evidence index.
            var storedPath = Assert.Single(result.Receipt.GateTestResultPaths);
            Assert.EndsWith("-" + Path.GetFileName(survivor.Path), Path.GetFileName(storedPath), StringComparison.Ordinal);
            Assert.All(result.Receipt.GateTestResultPaths, path => Assert.DoesNotContain(earlier.Id, path));
            await AssertLaneEvidence(verifier.Root, earlier.Id, survivor);
        });
    }

    [Fact]
    public async Task ValidPassOnCurrentMain_StartsNoGateAndReplaysReceipt()
    {
        await WithTrain((driver, _, goals, store, verifier) =>
        {
            var pair = new[] { goals[0], goals[2] };
            var selection = ProjectTrainSelection(driver, pair);
            var pass = PassGate(driver, pair);
            Assert.Equal(pass.ReceiptId, store.TryReadReceipt(pass.Identity.Value)?.ReceiptId);
            var replay = driver.RunMergeTrain(selection, pair, ConductorAutonomyPolicy.Permissive);

            Assert.Single(verifier.Gates);
            Assert.Equal(pass.ReceiptId, replay.Receipt!.ReceiptId);
            Assert.Equal(pass.GateAttemptId, replay.Receipt.GateAttemptId);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task IdentityWithoutStoredReceipt_KeepsPartitionVerdictReuse()
    {
        await WithTrain(async (driver, _, goals, _, verifier) =>
        {
            PassGate(driver, [goals[0], goals[2]]);
            var first = Assert.Single(verifier.Gates);
            Assert.False(first.Forced);
            await AssertLaneEvidence(verifier.Root, "prior-green", first);
        });
    }

    private static MergeTrainReceipt PassGate(ConductorDriver driver, Goal[] pair)
    {
        var result = driver.RunMergeTrain(ProjectTrainSelection(driver, pair), pair,
            ConductorAutonomyPolicy.Permissive, gateOnly: true);
        Assert.Equal(MergeTrainGateOutcome.Passed, result.Receipt?.Outcome);
        return result.Receipt!;
    }

    private async Task WithTrain(Func<ConductorDriver, AgentOrchestratorKernel, Goal[], MergeTrainAcceptanceStore, RecordingVerifier, Task> check)
    {
        string[] paths = [
            "tests/Mcg.AgentOrchestrator.Core.Tests/TrainFirst.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrainSecond.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/TrainThird.cs"];
        var copy = template.Copy("train-regate", 3, (repo, ids) =>
        {
            AddAcceptanceManifest(repo, setupTemplate);
            for (var index = 0; index < paths.Length; index++)
                CreateWorktreeCandidate(repo, ids[index], paths[index], $"member {index}");
        });
        var cleanup = CreateIsolatedCleanupContext(copy.Repo);
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = Enumerable.Range(0, 3)
                .Select(index => copy.CreateCompletedGoal(kernel, index, $"Train member {index}")).ToArray();
            for (var index = 0; index < goals.Length; index++)
            {
                var goal = goals[index];
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full train gate passes"], VerificationClass.TestVerifiable, [], []));
                kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                    "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: copy.Revisions[index]);
            }
            var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
            var verifier = new RecordingVerifier(workspace.OrchestratorDirectory);
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), cleanupHooks: cleanup.Hooks);
            var store = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            await check(driver, kernel, goals, store, verifier);
        }
        finally
        {
            DeleteDirectory(copy.Repo);
        }
    }

    private sealed record Gate(string Id, bool Forced, string Path);

    private sealed class RecordingVerifier(string root) : IGoalAcceptanceVerifier
    {
        internal string Root => root;
        internal List<Gate> Gates { get; } = [];

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            var owner = Assert.IsType<AcceptanceAttemptExecutionOwner>(executionOwner);
            var id = owner.Identity.AttemptId;
            var path = WritePassingTrx(Root, id + ".trx");
            Gates.Add(new Gate(id, owner.ForcePartitionVerdictFullRerun, path));
            return Task.FromResult(new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [new AcceptanceCheckResult("merge train", true, 0, null, TestResultPaths: [path])],
                TestResultPaths: [path]));
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new NotSupportedException();
    }

    private static async Task AssertLaneEvidence(string directory, string earlierId, Gate gate)
    {
        // Replay the observed gate option against one stable tree, main and manifest.
        var root = Path.Combine(directory, "lane");
        var project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, project))!);
        File.WriteAllText(Path.Combine(root, project), "<Project />");
        Directory.CreateDirectory(Path.Combine(root, "config"));
        const string filter = "FullyQualifiedName~AlphaTests";
        File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            engine = new
            {
                enforceStructuralCoverage = false,
                maxConcurrentShards = 1,
                infrastructureTestLanes = new[] { new { name = "alpha", filter } }
            },
            checks = new[] { new { name = "infrastructure tests: alpha", type = "dotnet-test",
                runner = "vstest", project, arguments = new[] { "--filter", filter } } }
        }));

        var executions = 0;
        var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifierTestOverrides
        {
            ResolveMainWorktreePathForTests = _ => root,
            ResolveDeletedTestFilesForTests = _ => [],
            ResolvePartitionVerdictCandidateTreeShaForTests = _ => "tree-a",
            ResolvePartitionVerdictMainShaForTests = _ => "main-a",
            ResolvePartitionVerdictVerifyingCommitShaForTests = _ => "commit-a",
            ResolvePartitionVerdictClosureHashForTests = _ => "closure-a",
            ResolvePartitionVerdictChangedFilesForTests = (_, _, _) => [],
            PartitionVerdictWithinAttemptRerunEnabled = false,
            BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(root, "dotnet")),
            ShardPermitRootForTests = Path.Combine(root, "permits"),
            MainBaselineDiscoveryCacheEnabled = false
        }, (args, _, _) =>
        {
            if (args is ["dotnet", "test", ..])
            {
                executions++;
                var output = args[Array.IndexOf(args, "--results-directory") + 1];
                var logger = args[Array.IndexOf(args, "--logger") + 1];
                Assert.StartsWith("trx;LogFileName=", logger);
                Directory.CreateDirectory(output);
                var path = Path.Combine(output, logger["trx;LogFileName=".Length..]);
                File.WriteAllText(path, """
                    <TestRun>
                      <TestDefinitions><UnitTest id="1" name="AlphaTests.Runs"><TestMethod className="AlphaTests" name="Runs" /></UnitTest></TestDefinitions>
                      <Results><UnitTestResult testId="1" testName="AlphaTests.Runs" outcome="Passed" /></Results>
                      <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>
                    </TestRun>
                    """);
            }
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
        });

        async Task<AcceptanceVerificationResult> Run(string id, bool forced)
        {
            var goal = new GoalId("12345678123456781234567812345678");
            var options = new AcceptanceRunExecutionOptions(RunId: id, ResultsPrefix: Path.Combine(root, id, "gate"))
            {
                ForcePartitionVerdictFullRerun = forced
            };
            await using var owner = AcceptanceExecutionOwners.CreateAttempt(root, goal, null, CancellationToken.None,
                options, new AcceptanceAttemptIdentityResolvers(_ => "tree-a", _ => "main-a", _ => "commit-a"));
            var result = await verifier.RunOwnedAsync(root, goal, null, null, null, owner);
            Assert.True(result.Passed, result.OutputTail);
            return result;
        }

        var seed = await Run(earlierId, false);
        Assert.Equal(1, executions);
        var earlierPath = Assert.Single(seed.TestResultPaths!);
        Assert.Contains(earlierId, earlierPath);
        var current = await Run(gate.Id, gate.Forced);
        Assert.True(File.Exists(earlierPath));
        var lane = Assert.Single(current.Checks!, check => check.Name == "infrastructure tests: alpha");
        Assert.NotEmpty(current.TestResultPaths!);
        Assert.NotEmpty(lane.TestResultPaths!);
        if (gate.Forced)
        {
            Assert.Equal(2, executions);
            Assert.False(lane.TestResultIsExplicitCrossAttemptReuse);
            Assert.Equal(gate.Id, lane.TestResultAttemptId);
            Assert.All(current.TestResultPaths!.Concat(current.Checks!.SelectMany(check => check.TestResultPaths ?? [])), path =>
            {
                Assert.DoesNotContain(earlierId, path);
                Assert.Contains(gate.Id, path);
            });
        }
        else
        {
            Assert.Equal(1, executions);
            Assert.True(lane.TestResultIsExplicitCrossAttemptReuse);
            Assert.Equal(earlierId, lane.TestResultAttemptId);
            Assert.Contains(earlierPath, lane.TestResultPaths!);
        }
    }
}
