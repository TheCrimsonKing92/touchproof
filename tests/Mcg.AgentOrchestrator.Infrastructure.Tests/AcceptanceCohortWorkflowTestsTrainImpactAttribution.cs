using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each case owns its git repository, worktrees, database and cleanup hooks.
public sealed class AcceptanceCohortWorkflowTestsTrainImpactAttribution : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void ImpactRed_ImplicatesSourceMemberAndAdmitsOtherMembersNextTime()
    {
        WithTrain(ownership: false, (repo, driver, selection, goals, result, verifier) =>
        {
            Assert.Equal(2, verifier.RunCount);
            var ejection = Assert.Single(result.Ejections);
            Assert.Equal(goals[0].Id, ejection.GoalId);
            Assert.Equal(MergeTrainEjectionReason.RedAttributedMember, ejection.Reason);
            Assert.Equal(MergeTrainGateOutcome.Passed, result.Receipt!.Outcome);
            Assert.Equal(goals.Skip(1).Select(goal => goal.Id), result.Receipt.Identity.Members.Select(member => member.GoalId));
            var keys = driver.ReadTrainImplicatedMemberKeys();
            Assert.Equal(ConductorAcceptanceCohortAttributedMembers.Key(goals[0].Id, selection.Members[0].CandidateRevision), Assert.Single(keys));

            var candidates = selection.Members.Select(Candidate).ToArray();
            Assert.NotNull(ConductorMergeTrainSelector.Select(candidates));
            var remainder = Assert.IsType<ConductorMergeTrainSelection>(
                ConductorMergeTrainSelector.Select(candidates, trainImplicatedMemberKeys: keys));
            Assert.Equal(goals.Skip(1).Select(goal => goal.Id), remainder.Members.Select(member => member.GoalId));
            var partner = Candidate(new GateReadyCandidateProjection(new GoalId(new string('f', 32)), GoalLifecycleState.Verified,
                GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
                ["src/Partner.cs"], ["partner:f"], new GateReadyMergeEvidence(new string('f', 40), selection.Members[0].MainRevision,
                    GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
            var next = ConductorMergeTrainSelector.Select([.. candidates, partner], trainImplicatedMemberKeys: keys);
            Assert.Equal(new[] { goals[1].Id, goals[2].Id, partner.GoalId }, next!.Members.Select(member => member.GoalId));

            var events = AttributionEvents(repo);
            Assert.NotEmpty(events);
            Assert.All(events, record =>
            {
                Assert.Equal(goals[0].Id.Value, record.GoalId);
                Assert.Contains("attribution=impact", record.Detail, StringComparison.Ordinal);
                Assert.Contains("failing_test_classes=ProbeTests", record.Detail, StringComparison.Ordinal);
                Assert.Contains("subjects=ProbeTests", record.Detail, StringComparison.Ordinal);
            });
        });
    }

    [Fact]
    public void AmbiguousImpactRed_ExcludesBothReachingMembersAtNextAdmission()
    {
        WithTrain(ownership: false, (repo, driver, selection, goals, result, verifier) =>
        {
            Assert.Equal("outcome=Failed attempts=1 fallback=ordinary reason=inconclusive", result.Detail);
            Assert.Equal(1, verifier.RunCount);
            Assert.Empty(result.Ejections);
            Assert.Equal(selection.Members.SelectMany(member => member.LandingPaths), verifier.ChangedFiles[0]);
            Assert.Null(result.Receipt);
            var red = Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt);
            Assert.Equal(MergeTrainGateOutcome.Failed, red.Outcome);
            Assert.Equal(goals.Select(goal => goal.Id), red.Identity.Members.Select(member => member.GoalId));
            Assert.Empty(result.MemberResults);

            var reaching = selection.Members.Take(2).ToArray();
            var keys = driver.ReadTrainImplicatedMemberKeys();
            Assert.Equal(reaching.SelectMany(member => new[]
            {
                ConductorAcceptanceCohortAttributedMembers.Key(member.GoalId, member.CandidateRevision),
                ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(member.GoalId, Assert.IsType<string>(member.OwnChangeIdentity))
            }).Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
            var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
            var next = ConductorMergeTrainSelector.Select(selection.Members.Select(Candidate).ToArray(),
                trainImplicatedMemberKeys: keys, onSkipped: (goal, reason) => skipped.Add((goal, reason)));
            Assert.Equal(reaching.Select(member => (member.GoalId, ConductorMergeTrainSkipReason.TrainImplicatedMember)), skipped);
            Assert.Null(next);

            var events = AttributionEvents(repo);
            Assert.Equal(reaching.Select(member => member.GoalId.Value).Order(StringComparer.Ordinal),
                events.Select(record => record.GoalId).Order(StringComparer.Ordinal));
            Assert.All(events, record =>
            {
                Assert.StartsWith($"TRAIN_INCONCLUSIVE_REACH_IMPLICATED train={red.Identity.Value} member={record.GoalId} ", record.Detail);
                Assert.Contains("failing_tests=Ns.ProbeTests.Fails failing_classes=ProbeTests reach=ProbeTests:reach", record.Detail, StringComparison.Ordinal);
            });
        }, ambiguousImpact: true);
    }

    [Fact]
    public void OwnershipEvent_AddsOnlySourceMarkerToExistingDetail()
    {
        WithTrain(ownership: true, (repo, driver, selection, goals, result, verifier) =>
        {
            Assert.Equal(goals[0].Id, Assert.Single(result.Ejections).GoalId);
            var events = AttributionEvents(repo);
            Assert.NotEmpty(events);
            Assert.All(events, record =>
            {
                var train = record.Detail.Split(' ').Single(token => token.StartsWith("train=", StringComparison.Ordinal));
                Assert.Equal($"TRAIN_IMPLICATED {train} member={goals[0].Id.Value} " +
                    $"candidate_revision={selection.Members[0].CandidateRevision} subjects=ProbeTests attribution=ownership", record.Detail);
            });
        });
    }

    private void WithTrain(bool ownership,
        Action<string, ConductorDriver, ConductorMergeTrainSelection, Goal[], ConductorMergeTrainRunResult, SequenceAcceptanceVerifier> assert,
        bool ambiguousImpact = false)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        var cleanup = CreateIsolatedCleanupContext(repo);
        try
        {
            AddAcceptanceManifest(repo);
            Write(repo, "src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(repo, "src/Mcg.AgentOrchestrator.Core/Application/CandidateTreeProbe.cs", "public class CandidateTreeProbe { }");
            // Separate ownership subsystems let both sources enter a train while impacting ProbeTests.
            if (ambiguousImpact)
                Write(repo, "src/Mcg.AgentOrchestrator.Core/Domain/OtherService.cs", "public class OtherService { }");
            Write(repo, "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<ProjectReference Include=\"../../src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj\" />" +
                "</ItemGroup></Project>");
            Write(repo, "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            const string test = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProbeTests.cs";
            Write(repo, test, "public class ProbeTests { private CandidateTreeProbe probe = new(); " +
                (ambiguousImpact ? "private OtherService other = new(); " : string.Empty) +
                "[Xunit.Fact] public void Fails() { } }");
            RunGit(repo, "add", "src", "tests");
            RunGit(repo, "commit", "-m", "Add impact fixture projects and unchanged test");
            var kernel = new AgentOrchestratorKernel();
            string[] paths = [ownership ? test : "src/Mcg.AgentOrchestrator.Core/Application/CandidateTreeProbe.cs",
                ambiguousImpact ? "src/Mcg.AgentOrchestrator.Core/Domain/OtherService.cs"
                    : "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/OtherMemberTests.cs",
                "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/NewestMemberTests.cs"];
            string[] contents = [ownership
                ? "public class ProbeTests { private CandidateTreeProbe probe = new(); [Xunit.Fact] public void Fails() { } } // changed"
                : "public class CandidateTreeProbe { public bool Changed => true; }",
                ambiguousImpact ? "public class OtherService { public bool Changed => true; }"
                    : "public class OtherMemberTests { [Xunit.Fact] public void Runs() { } }",
                "public class NewestMemberTests { [Xunit.Fact] public void Runs() { } }"];
            var goals = Enumerable.Range(0, 3).Select(index =>
            {
                var goal = CreateCompletedGoal(kernel, $"Impact train member {index}", repo);
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                });
                _ = CreateWorktreeCandidate(repo, goal.Id, paths[index], contents[index]);
                return goal;
            }).ToArray();
            var path = Path.Combine(repo, "red.trx");
            XNamespace trxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            new XDocument(new XElement(trxNamespace + "TestRun", new XElement(trxNamespace + "Results", new XElement(trxNamespace + "UnitTestResult",
                new XAttribute("testName", "Ns.ProbeTests.Fails"), new XAttribute("outcome", "Failed"))),
                new XElement(trxNamespace + "ResultSummary", new XAttribute("outcome", "Failed"), new XElement(trxNamespace + "Counters",
                    new XAttribute("total", 1), new XAttribute("executed", 1), new XAttribute("passed", 0), new XAttribute("failed", 1))))).Save(path);
            var red = new AcceptanceVerificationResult(false, false, 1, "train failed",
                Checks: [new AcceptanceCheckResult("train", false, 1, "train failed")], TestResultPaths: [path]);
            Assert.Equal(AcceptanceCohortGateOutcome.Failed, ConductorDriver.ClassifyCohortVerification(red));
            var verifier = new SequenceAcceptanceVerifier(ambiguousImpact ? [red] :
                [red, new AcceptanceVerificationResult(true, false, 0, null,
                    Checks: [new AcceptanceCheckResult("remainder", true, 0, null)], TestResultPaths: [WritePassingTrx(repo, "pass.trx")])]);
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            ConductorParallelAcceptanceAttemptCoordinator? coordinator = null;
            if (ambiguousImpact)
            {
                var storageRoot = cleanup.Hooks.BuildStorageRoot!;
                coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                    Path.Combine(workspace.OrchestratorDirectory, "parallel-attempts"), workspace.IntegrationBranch,
                    buildStorageRoot: storageRoot,
                    acquireCohortStableSlotRound: (_, _, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(storageRoot.RootPath));
            }
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), cleanupHooks: cleanup.Hooks, parallelAcceptanceAttemptCoordinator: coordinator);
            if (ambiguousImpact)
            {
                driver.MergeTrainBisectionRunner = (_, _, _, _) => null;
                driver.MergeTrainMemberRunner = (_, _, _, _) => null;
            }
            var selection = ProjectTrainSelection(driver, goals);
            if (!ownership)
            {
                Assert.DoesNotContain(selection.Members.SelectMany(member => member.LandingPaths), landing => landing == test);
                var memberTree = Assert.IsType<string>(GoalWorktrees.TryResolve(repo, goals[0].Id));
                Assert.Null(MergeTrainRedAttribution.TryAttribute([path], memberTree, selection.BindMembers(), out _));
                Assert.Contains(RepositoryTestImpactPlanner.Plan(selection.Members[0].LandingPaths, memberTree).Checks,
                    check => check.TestClassSelections?.Contains("ProbeTests") == true);
                if (ambiguousImpact)
                {
                    var members = selection.BindMembers();
                    foreach (var member in members.Take(2))
                    {
                        var plan = RepositoryTestImpactPlanner.Plan(member.LandingPaths, memberTree);
                        Assert.False(plan.RequiresBroadVerification);
                        Assert.Null(plan.ReverseDependencyDegradation);
                        Assert.Contains(plan.Checks, check => check.TestClassSelections?.Contains("ProbeTests") == true);
                        Assert.Same(member, MergeTrainImpactAttribution.TryAttribute([path], memberTree, [member], out _));
                    }
                    Assert.Null(MergeTrainImpactAttribution.TryAttribute([path], memberTree, members, out var classes));
                    Assert.Empty(classes);
                }
            }
            var result = driver.RunMergeTrain(selection, goals, ConductorAutonomyPolicy.Permissive, gateOnly: true);
            assert(repo, driver, selection, goals, result, verifier);
            AssertNoMergeTrainWorkspaces(repo);
        }
        finally { DeleteDirectory(repo); }
    }

    private static void Write(string repo, string path, string text)
    {
        var absolute = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, text);
    }

    private static ConductEventRecord[] AttributionEvents(string repo) =>
        File.ReadAllLines(OrchestratorWorkspace.ForDirectory(repo).ConductEventsLogPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Where(record => record.EventKind == "train-attribution").ToArray();

    private static ConductorSpeculativeAcceptanceCandidate Candidate(GateReadyCandidateProjection projection) =>
        new(projection.GoalId, new GateReadyCandidateProjectionResult.Ready(projection));
}
