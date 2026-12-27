using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns the repository, worktrees, receipt stores and build root.
// Grouped selection used to skip the retained baseline-repair findings check, while live
// revalidation excluded any goal with retained findings as LandingHeld, even with current proof.
// src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.CohortPartnerProjection.cs:31
// and src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.ParallelAcceptance.cs:93
// now share the revision-bound evidence check at
// src/Mcg.AgentOrchestrator.App/Orchestration/GateReadyCandidateProjector.cs:174.
public sealed class PostGateReadyProjectionHoldTests : AcceptanceCohortWorkflowTests
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;
    private const string HoldPrefix = "post-gate binding changed; train held for fresh Ready projection";

    [Fact]
    public void CurrentRepairEvidence_LandsUnchangedPassedTrain() =>
        WithPassedTrain(train =>
        {
            var result = train.Replay();

            Assert.Equal(train.Receipt.ReceiptId, result.Receipt?.ReceiptId);
            Assert.Empty(result.Ejections);
            Assert.Equal(train.Goals.Length, result.MemberResults.Count);
            Assert.All(train.Goals, goal => Assert.IsType<ConductorAdvanceOutcome.Executed>(result.MemberResults[goal.Id.Value].Outcome));
            Assert.NotEqual(train.MainBefore, Revision(train.Repo, "main"));
            Assert.Equal(train.Receipt.Identity.TrainTreeRevision, Revision(train.Repo, "main^{tree}"));
        });

    [Fact]
    public void ChangedRiskTier_HoldsPassedTrainWithBothValues() =>
        WithPassedTrain(train =>
        {
            var selected = train.Selection.Members[0];
            Assert.Equal(ChangeRiskTier.DocsOnly, selected.ChangeRiskTier);
            var live = Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                train.Driver.ProjectGateReadyCandidate(train.Goals[0], Policy)).Projection;
            Assert.NotEqual(selected.ChangeRiskTier, live.ChangeRiskTier);
            train.AssertHeld(
                $"{HoldPrefix}; goal={selected.GoalId.Value}; ChangeRiskTier selected=\"DocsOnly\" live=\"{live.ChangeRiskTier}\"");
        }, overrideSelectedRisk: true);

    [Fact]
    public void MissingRepairProof_HoldsPassedTrainWithLiveExclusionReason() =>
        WithPassedTrain(train =>
        {
            File.Delete(Assert.IsType<string>(train.ValidationProof));

            var member = train.Goals[0];
            train.AssertHeld($"{HoldPrefix}; goal={member.Id.Value}; live=Excluded reason=LandingHeld");
            var admission = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(
                train.Driver.ProjectGroupedAdmissionCandidate(member, Policy, train.Kernel));
            Assert.Equal(GateReadyCandidateExclusionReason.LandingHeld, admission.Reason);
        });

    [Fact]
    public void MultipleDifferences_ReportAllFieldsWithExactValues()
    {
        var id = new GoalId("projection-detail");
        var branch = new string('a', 40);
        var liveBranch = new string('b', 40);
        var main = new string('c', 40);
        GateReadyCandidateProjection Projection(string head, string[] paths, string[] keys) =>
            new(id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied,
                ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, paths, keys,
                new(head, main, GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));

        var selected = Projection(branch, ["src/File.cs"], []);
        var live = Projection(liveBranch, ["src/file.cs"], ["ownership:tests"]);
        Assert.False(selected.Equals(live));
        var fields = GateReadyCandidateProjectionDifference.Describe(selected, live)
            .Split("; ", StringSplitOptions.None);

        Assert.Collection(fields,
            value => Assert.Equal($"BranchRevision selected=\"{branch}\" live=\"{liveBranch}\"", value),
            value => Assert.Equal("LandingPaths selected=[\"src/File.cs\"] live=[\"src/file.cs\"]", value),
            value => Assert.Equal("ResourceKeys selected=[] live=[\"ownership:tests\"]", value),
            value => Assert.Equal(
                "MergeEvidence selected=" + MergeEvidence(branch) + " live=" + MergeEvidence(liveBranch), value));

        string MergeEvidence(string head) =>
            $$"""{"BranchRevision":"{{head}}","MainRevision":"{{main}}","Status":"Clean","Reason":"NoConflictsDetected"}""";
    }

    private static void WithPassedTrain(Action<PassedTrain> check, bool overrideSelectedRisk = false)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var kernel = new AgentOrchestratorKernel();
            var goals = new[]
            {
                CreateCompletedGoal(kernel, "Large train member with retained repair findings", repo),
                CreateCompletedGoal(kernel, "Independent train member", repo)
            };
            var main = Revision(repo, "main");
            var largePaths = CommitLargeScope(repo, goals[0].Id);
            var partnerPath = "tests/Mcg.AgentOrchestrator.Dashboard.Tests/ProjectionPartner.cs";
            CreateWorktreeCandidate(repo, goals[1].Id, partnerPath, "// Partner");
            foreach (var goal in goals)
            {
                const string criterion = "The full acceptance gate passes";
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    [criterion], VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = [criterion]
                });
                kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                    "test", CriterionEvidenceScopes.FullAcceptanceGate,
                    expectedCandidateSha: Revision(repo, GoalWorktrees.BranchName(goal.Id)));
            }

            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            // The single-field negative control has no repair obligations.
            var proof = overrideSelectedRisk ? null : RetainValidatedRepair(workspace, goals[0].Id,
                Revision(repo, GoalWorktrees.BranchName(goals[0].Id)), main);
            var verifier = new SequenceAcceptanceVerifier(
            [
                new AcceptanceVerificationResult(true, false, 0, null,
                    Checks: [new AcceptanceCheckResult("merge train", true, 0, null)],
                    TestResultPaths: [WritePassingTrx(repo, "projection-train-green.trx")])
            ]);
            var driver = new ConductorDriver(kernel, workspace, verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                runAcceptanceAttemptsInCurrentProcess: true, cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);
            if (overrideSelectedRisk)
            {
                var factsRepository = new AdmissionFactsRepository(workspace.IntegrationBranch);
                driver.AdmissionFacts.Reader = new(repo, workspace.IntegrationBranch,
                    (inputs, token) => factsRepository.Derive(inputs, token)
                        .Select(facts => facts.Inputs.GoalId == goals[0].Id ? facts with { Risk = ChangeRiskTier.DocsOnly } : facts)
                        .ToArray());
            }

            AdmissionFactsTestData.Warm(driver, kernel);
            driver.BeginAdmissionFacts(goals, kernel);
            try
            {
                Assert.True(driver.AdmissionFacts.Active);
                var candidates = goals.Select(goal => new ConductorSpeculativeAcceptanceCandidate(
                    goal.Id, driver.ProjectGroupedAdmissionCandidate(goal, Policy, kernel))).ToArray();
                Assert.All(candidates, candidate => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(candidate.ProjectionResult));
                var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(candidates));
                Assert.Equal(goals.Select(goal => goal.Id), selection.Members.Select(member => member.GoalId));
                Assert.Equal(largePaths.Length, selection.Members[0].LandingPaths.Count);
                Assert.True(selection.Members[0].ResourceKeys.Count >= 6);

                var gate = driver.RunMergeTrain(selection, goals, Policy, gateOnly: true);
                var receipt = Assert.IsType<MergeTrainReceipt>(gate.Receipt);
                Assert.Equal(MergeTrainGateOutcome.Passed, receipt.Outcome);
                Assert.True(receipt.HasAuthoritativeLandingEvidence);
                Assert.Empty(gate.Ejections);
                Assert.Equal(goals.Length, receipt.Identity.Members.Count);
                Assert.Equal(1, verifier.RunCount);
                var gatePaths = Assert.Single(verifier.ChangedFiles);
                Assert.All(largePaths.Append(partnerPath), path => Assert.Contains(path, gatePaths));

                var train = new PassedTrain(repo, kernel, driver, goals, selection, receipt, main, proof);
                train.AssertInputsUnchanged();
                check(train);
                Assert.Equal(1, verifier.RunCount);
            }
            finally
            {
                driver.AdmissionFacts.Stop();
                AdmissionFactsTestData.Wait(driver.AdmissionFacts.Reader!.Derivation.Completion, "Admission facts worker did not stop.");
            }
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static string[] CommitLargeScope(string repo, GoalId id)
    {
        string[] directories =
        [
            "src/Mcg.AgentOrchestrator.App/Orchestration",
            "src/Mcg.AgentOrchestrator.Execution/Persistence",
            "src/Mcg.AgentOrchestrator.Execution/Processes",
            "src/Mcg.AgentOrchestrator.Execution/Verification",
            "src/Mcg.AgentOrchestrator.Execution/Workers",
            "tests/Mcg.AgentOrchestrator.Core.Tests",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests",
            "tests/Mcg.AgentOrchestrator.Contracts.Tests"
        ];
        var paths = directories.SelectMany(directory => Enumerable.Range(0, 6)
            .Select(index => $"{directory}/ProjectionScope{index}.cs")).ToArray();
        var worktree = GoalWorktrees.Ensure(repo, id);
        foreach (var relative in paths)
        {
            var path = Path.Combine(worktree, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "// Projection scope");
        }
        RunGit(worktree, ["add", "--", .. paths]);
        RunGit(worktree, "commit", "-m", "Add large train member scope");
        return paths;
    }

    private static string RetainValidatedRepair(OrchestratorWorkspace workspace, GoalId goal, string branch, string main)
    {
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var finding = SoloRepairReplaySupport.Finding() with { Candidate = branch, Main = main, Baseline = main };
        var key = SoloBaselineRepairStore.AttributionKey(goal.Value, finding, branch, main);
        var root = store.ResultDirectory(key);
        SoloAcceptanceArtifact Artifact(string path) => new(path, SoloBaselineRepairStore.Digest(File.ReadAllBytes(path)));
        var baseline = Artifact(WriteFailingTrx(root, "baseline.trx"));
        var candidate = Artifact(WriteFailingTrx(root, "candidate.trx"));
        var attribution = new SoloRepairCheckReceipt("inherited", "Both focused arms failed", [baseline], [candidate])
        {
            LaneEnvironmentVerified = true
        };
        var proof = Path.Combine(root, "focused-result.json");
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, branch, main,
            runBaseline: true, allowCandidatePass: true);
        File.WriteAllBytes(proof, JsonSerializer.SerializeToUtf8Bytes(
            new SoloRepairVerifierResult(identity, attribution, ProjectBound: true)));
        finding = finding with { Proof = Artifact(proof), BaselineArtifacts = [baseline], CandidateArtifacts = [candidate] };
        store.ReserveGroup(finding.GroupKey, "{}");
        store.AcknowledgeRepair(finding.GroupKey, GoalId.New().Value);
        store.Retain(goal.Value, [finding]);
        Assert.Equal(finding.Key, Assert.Single(store.ReadFindings(goal.Value)).Key);
        return SoloRepairWorkflowTests.RecordPassedValidation(store, finding, main).Proof!.Path;
    }

    private static string Revision(string repo, string revision) => RunGitOutput(repo, "rev-parse", revision).Trim();

    private sealed record PassedTrain(string Repo, AgentOrchestratorKernel Kernel, ConductorDriver Driver,
        Goal[] Goals, ConductorMergeTrainSelection Selection, MergeTrainReceipt Receipt, string MainBefore,
        string? ValidationProof)
    {
        internal ConductorMergeTrainRunResult Replay() =>
            Driver.RunMergeTrain(Selection, Goals, Policy, landFromReceiptOnly: true,
                expectedGateIdentity: Receipt.Identity.Value);

        internal void AssertInputsUnchanged()
        {
            Assert.Equal(MainBefore, Revision(Repo, "main"));
            foreach (var member in Selection.Members)
            {
                Assert.Equal(MainBefore, member.MainRevision);
                Assert.Equal(member.BranchRevision, Revision(Repo, GoalWorktrees.BranchName(member.GoalId)));
                Assert.Equal(GoalStatus.Verified, Kernel.GetGoal(member.GoalId).Status);
            }
        }

        internal void AssertHeld(string detail)
        {
            var expectedDetail = $"{detail}; receipt {Receipt.ReceiptId} invalidated (BindingChanged); " +
                "owner: conductor; next: fresh gate on the current projection at the next admission";
            var result = Replay();
            Assert.Equal(Receipt.ReceiptId, result.Receipt?.ReceiptId);
            Assert.Empty(result.Ejections);
            Assert.Equal(expectedDetail, result.Detail);
            Assert.Equal(Goals.Length, result.MemberResults.Count);
            Assert.All(Goals, goal =>
                Assert.Equal(expectedDetail, Assert.IsType<ConductorAdvanceOutcome.Held>(result.MemberResults[goal.Id.Value].Outcome).Reason));
            AssertInputsUnchanged();
        }
    }
}
