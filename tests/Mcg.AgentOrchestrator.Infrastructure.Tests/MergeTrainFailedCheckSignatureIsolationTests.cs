using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class MergeTrainFailedCheckSignatureIsolationTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    private const string LaunchCheck = "heavy-fixture git launch bound";
    private const string OtherCheck = "another non-test check";
    private const string SharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/Candidate0.cs";
    private const string SharedBase = "public class Candidate0Tests {\n    // Main original\n    // Separator\n    // Goal original\n}\n";
    private static readonly string SharedChange = SharedBase.Replace("Goal original", "Goal change", StringComparison.Ordinal);
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public void RunMergeTrain_RepeatedNonTestCheckFailure_ImplicatesSharedMemberOnce()
    {
        WithTwoNonTestFailures(scenario =>
        {
            var shared = scenario.Projections[0];
            var key = AssertImplicationKeys(scenario);
            var audit = Assert.Single(IsolationEvents(scenario.Workspace));
            Assert.Equal("train-attribution", audit.EventKind);
            Assert.Equal(shared.GoalId.Value, audit.GoalId);
            Assert.Equal($"train-nontest-signature-isolated:{key}", audit.EventId);
            Assert.Contains($"failed_trains={scenario.Second.Identity.Value},{scenario.First.Identity.Value} ", audit.Detail);
            Assert.Contains($"failed_checks={LaunchCheck}", audit.Detail);

            // Recreate the persisted state after an interruption between the two writes.
            RemoveImplicationRows(scenario.Workspace);
            Assert.Empty(scenario.Driver.ReadTrainImplicatedMemberKeys());
            for (var replay = 0; replay < 2; replay++)
            {
                var repeated = RunNonTestFailure(scenario.Driver, scenario.Goals, scenario.Projections, [0, 3, 4]);
                Assert.Equal(scenario.Second.ReceiptId, repeated.ReceiptId);
                AssertImplicationKeys(scenario);
                Assert.Equal(audit, Assert.Single(IsolationEvents(scenario.Workspace)));
            }
            Assert.Equal(3, scenario.Verifier.RunCount);

            var repo = scenario.Workspace.ExecutionDirectory;
            CommitSharedSource(repo, SharedBase.Replace("Main original", "Main change", StringComparison.Ordinal),
                "Edit nearby lines on main");
            var worktree = Assert.IsType<string>(GoalWorktrees.TryResolve(repo, shared.GoalId));
            RunGit(worktree, "merge", "--no-edit", "main");
            RunGit(repo, "repack", "-a", "-d");

            var candidates = ProjectForAdmission(scenario);
            var updated = candidates[0];
            Assert.NotEqual(shared.MainRevision, updated.MainRevision);
            Assert.NotEqual(shared.CandidateRevision, updated.CandidateRevision);
            Assert.Equal(shared.OwnChangeIdentity, updated.OwnChangeIdentity);
            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            Assert.DoesNotContain(ConductorAcceptanceCohortAttributedMembers.Key(updated.GoalId, updated.CandidateRevision), keys);
            var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                candidates.Select(Candidate).ToArray(), trainImplicatedMemberKeys: keys,
                onSkipped: (goal, reason) => skipped.Add((goal, reason))));
            Assert.Equal((shared.GoalId, ConductorMergeTrainSkipReason.TrainImplicatedMember), Assert.Single(skipped));
            Assert.Equal(candidates.Skip(1).Take(3).Select(member => member.GoalId), selection.Members.Select(member => member.GoalId));
        });
    }

    [Fact]
    public void ThirdAdmission_ChangedOwnChange_ReadmitsSharedMember()
    {
        WithTwoNonTestFailures(scenario =>
        {
            AssertImplicationKeys(scenario);
            var shared = scenario.Projections[0];
            CreateWorktreeCandidate(scenario.Workspace.ExecutionDirectory, shared.GoalId, SharedPath,
                SharedChange.Replace("Goal change", "Goal revised", StringComparison.Ordinal));

            var candidates = ProjectForAdmission(scenario);
            Assert.NotEqual(shared.OwnChangeIdentity, Assert.IsType<string>(candidates[0].OwnChangeIdentity));
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                candidates.Select(Candidate).ToArray(), trainImplicatedMemberKeys: scenario.Driver.ReadTrainImplicatedMemberKeys()));
            Assert.Same(candidates[0], selection.Members[0]);
        });
    }

    [Theory]
    [InlineData("different check")]
    [InlineData("different case")]
    [InlineData("two common members")]
    [InlineData("two qualifying histories")]
    [InlineData("different own change")]
    [InlineData("fatal explanation")]
    [InlineData("fatal explanation without identities")]
    [InlineData("contradictory identities")]
    [InlineData("source size")]
    [InlineData("missing evidence")]
    [InlineData("incomplete evidence")]
    [InlineData("blank name")]
    [InlineData("later failure")]
    [InlineData("already attributed")]
    public void Find_NonMatchingSignature_ReturnsNothing(string scenario)
    {
        var members = CreateReceiptMembers();
        var prior = Receipt("prior", members, [0, 3, 4], LaunchCheck);
        var current = Receipt("current", members, [0, 1, 2], LaunchCheck) with { CompletedAt = prior.CompletedAt.AddSeconds(1) };
        switch (scenario)
        {
            case "different check": prior = WithChecks(prior, OtherCheck); break;
            case "different case": prior = WithChecks(prior, LaunchCheck.ToUpperInvariant()); break;
            case "two common members": prior = Receipt("prior", members, [0, 1, 4], LaunchCheck); break;
            case "different own change":
                members[0] = members[0] with { OwnChangeIdentity = new string('9', 40) };
                prior = Receipt("prior", members, [0, 3, 4], LaunchCheck);
                break;
            case "fatal explanation":
                current = WithChecks(current, LaunchCheck, OtherCheck) with
                {
                    FailedCheckEvidence = [new(LaunchCheck, false, []), new(OtherCheck, true, ["SomeTests.Fails"])]
                };
                prior = WithChecks(prior, LaunchCheck, OtherCheck);
                break;
            case "fatal explanation without identities":
                prior = prior with { FailedCheckEvidence = [new(LaunchCheck, true, [])] };
                break;
            case "contradictory identities": prior = prior with { FailedCheckEvidence = [new(LaunchCheck, false, ["SomeTests.Fails"])] }; break;
            case "source size":
                current = WithChecks(current, LaunchCheck, SourceSizeRatchetPreflight.CheckName);
                prior = WithChecks(prior, LaunchCheck, SourceSizeRatchetPreflight.CheckName);
                break;
            case "missing evidence": prior = prior with { FailedCheckEvidence = null }; break;
            case "incomplete evidence":
                current = WithChecks(current, LaunchCheck, OtherCheck);
                prior = prior with { FailedChecks = [LaunchCheck, OtherCheck] };
                break;
            case "blank name": current = WithChecks(current, " "); prior = WithChecks(prior, " "); break;
            case "later failure": prior = prior with { CompletedAt = current.CompletedAt.AddSeconds(1) }; break;
        }

        MergeTrainReceipt[] history = scenario == "two qualifying histories"
            ? [prior, Receipt("other", members, [1, 3, 4], LaunchCheck)]
            : [prior];
        Assert.Null(MergeTrainFailedCheckSignatureIsolation.Find(current,
            goal => HistoryFor(goal, history), _ => scenario == "already attributed"));
    }

    [Fact]
    public void Find_IdenticalOrdinalSetsAcrossHistory_ReturnsOnlySharedOwnChange()
    {
        var members = CreateReceiptMembers();
        var historicalMembers = members.ToArray();
        historicalMembers[0] = members[0] with { CandidateRevision = new string('9', 40) };
        var prior = Receipt("prior", historicalMembers, [0, 3, 4], OtherCheck, LaunchCheck, OtherCheck);
        var current = Receipt("current", members, [0, 1, 2], LaunchCheck, OtherCheck) with { CompletedAt = prior.CompletedAt.AddSeconds(1) };
        var evidence = Assert.IsType<MergeTrainFailedCheckSignatureIsolation.Evidence>(
            MergeTrainFailedCheckSignatureIsolation.Find(current, goal => HistoryFor(goal, [prior, prior, current]), _ => false));
        Assert.Same(members[0], evidence.Member);
        Assert.Equal([current.Identity.Value, prior.Identity.Value], evidence.FailedTrainIds);
        Assert.Equal([OtherCheck, LaunchCheck], evidence.FailedChecks);
    }

    private void WithTwoNonTestFailures(Action<Scenario> verify)
    {
        string[] projects = ["Core", "Infrastructure", "Dashboard", "Execution", "Domain"];
        var copy = template.Copy("non-test-signature-isolation", projects.Length, (repo, ids) =>
        {
            RunGit(repo, "config", "--local", "core.autocrlf", "false");
            AddAcceptanceManifest(repo);
            CommitSharedSource(repo, SharedBase, "Seed shared candidate source");
            CreateWorktreeCandidate(repo, ids[0], SharedPath, SharedChange);
            for (var index = 1; index < ids.Length; index++)
                CreateWorktreeCandidate(repo, ids[index], $"tests/Mcg.AgentOrchestrator.{projects[index]}.Tests/Candidate{index}.cs",
                    $"public class Candidate{index}Tests {{ }}");
        });
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = copy.GoalIds.Select((_, index) =>
            {
                var goal = copy.CreateCompletedGoal(kernel, index, $"Train member {index}");
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                    { AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"] });
                return goal;
            }).ToArray();
            var passed = new AcceptanceCheckResult("train", true, 0, null);
            var red = new AcceptanceVerificationResult(false, false, 1, "launch bound",
                Checks: [passed, new(LaunchCheck, false, 1, "launches 4468 > 4357")],
                TestResultPaths: [WritePassingTrx(copy.Repo, "launch-bound.trx")]);
            var green = new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [passed], TestResultPaths: [WritePassingTrx(copy.Repo, "passed.trx")]);
            var verifier = new SequenceAcceptanceVerifier([red, green, red]);
            var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
            var now = DateTimeOffset.UtcNow;
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: CreateIsolatedCleanupContext(workspace.ExecutionDirectory).Hooks, utcNow: () => now);
            var projections = goals.Select(goal => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                driver.ProjectGateReadyCandidate(goal, Policy)).Projection).ToArray();

            var first = RunNonTestFailure(driver, goals, projections, [0, 1, 2]);
            Assert.Empty(driver.ReadTrainImplicatedMemberKeys());
            Assert.Empty(IsolationEvents(workspace));
            now = now.AddSeconds(1);
            var passing = Assert.IsType<MergeTrainReceipt>(driver.RunMergeTrain(
                new([projections[1], projections[3]]), goals, Policy, gateOnly: true).Receipt);
            Assert.Equal(MergeTrainGateOutcome.Passed, passing.Outcome);
            Assert.DoesNotContain(passing.Identity.Members, member => member.GoalId == projections[0].GoalId);
            now = now.AddSeconds(1);
            var second = RunNonTestFailure(driver, goals, projections, [0, 3, 4]);
            Assert.NotEqual(first.Identity.Value, second.Identity.Value);
            Assert.Equal(projections[0].GoalId, Assert.Single(first.Identity.Members.Select(member => member.GoalId)
                .Intersect(second.Identity.Members.Select(member => member.GoalId))));
            verify(new(workspace, driver, verifier, goals, projections, first, second));
            AssertNoMergeTrainWorkspaces(copy.Repo);
        }
        finally { DeleteDirectory(copy.Repo); }
    }

    private static MergeTrainReceipt RunNonTestFailure(ConductorDriver driver, Goal[] goals,
        GateReadyCandidateProjection[] projections, int[] indices)
    {
        var result = driver.RunMergeTrain(new(indices.Select(index => projections[index]).ToArray()), goals, Policy, gateOnly: true);
        Assert.Equal($"outcome=Failed attempts=1 failed_checks=[\"{LaunchCheck}\"] fallback=ordinary reason=inconclusive", result.Detail);
        Assert.Empty(result.Ejections);
        var receipt = Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt);
        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        Assert.Equal([LaunchCheck], receipt.FailedChecks);
        var evidence = Assert.Single(receipt.FailedCheckEvidence ?? []);
        Assert.Equal(LaunchCheck, evidence.CheckName);
        Assert.False(evidence.ExplainedByFatalTrx);
        Assert.Empty(evidence.FatalTestIdentities);
        Assert.NotEmpty(receipt.GateTestResultPaths);
        Assert.Empty(MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths));
        return receipt;
    }

    private static string AssertImplicationKeys(Scenario scenario)
    {
        var shared = scenario.Projections[0];
        var key = ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(shared.GoalId, Assert.IsType<string>(shared.OwnChangeIdentity));
        Assert.Equal(new[] { key, ConductorAcceptanceCohortAttributedMembers.Key(shared.GoalId, shared.CandidateRevision) }.Order(StringComparer.Ordinal),
            scenario.Driver.ReadTrainImplicatedMemberKeys().Order(StringComparer.Ordinal));
        return key;
    }

    private static IEnumerable<ConductEventRecord> IsolationEvents(OrchestratorWorkspace workspace) =>
        File.ReadLines(workspace.ConductEventsLogPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Where(record => record.Detail.StartsWith("TRAIN_NONTEST_SIGNATURE_ISOLATED ", StringComparison.Ordinal));

    private static void RemoveImplicationRows(OrchestratorWorkspace workspace)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM merge_train_implicated_candidates;";
        Assert.Equal(2, command.ExecuteNonQuery());
    }

    private static void CommitSharedSource(string repo, string contents, string message)
    {
        var file = Path.Combine(repo, SharedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
        RunGit(repo, "add", SharedPath);
        RunGit(repo, "commit", "-m", message);
    }

    private static GateReadyCandidateProjection[] ProjectForAdmission(Scenario scenario) => scenario.Goals
        .Select(goal => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
            scenario.Driver.ProjectGroupedAdmissionCandidate(goal, Policy, kernelArgument: null)).Projection).ToArray();

    private static ConductorSpeculativeAcceptanceCandidate Candidate(GateReadyCandidateProjection projection) =>
        new(projection.GoalId, new GateReadyCandidateProjectionResult.Ready(projection));

    private static MergeTrainMemberBinding[] CreateReceiptMembers() => MergeTrainPrefixBisectionTests.Members(5)
        .Select((member, index) =>
        {
            var revision = new string((char)('1' + index), 40);
            return (member with { BranchRevision = revision, CandidateRevision = revision, OwnChangeIdentity = revision })
                .WithRebasedHead(revision);
        }).ToArray();

    private static MergeTrainReceipt Receipt(string name, MergeTrainMemberBinding[] members, int[] indices, params string[] checks) =>
        WithChecks(new(name, MergeTrainIdentity.Create(indices.Select(index => members[index]).ToArray(),
            new string('a', 40), new string('b', 40), "manifest"), MergeTrainGateOutcome.Failed, DateTimeOffset.UnixEpoch, 0, [], 1, []), checks);

    private static MergeTrainReceipt WithChecks(MergeTrainReceipt receipt, params string[] checks) => receipt with
    {
        FailedChecks = checks, FailedCheckEvidence = checks.Select(check => new MergeTrainFailedCheckEvidence(check, false, [])).ToArray()
    };

    private static MergeTrainReceipt[] HistoryFor(GoalId goal, MergeTrainReceipt[] history) =>
        history.Where(receipt => receipt.Identity.Members.Any(member => member.GoalId == goal)).ToArray();

    private sealed record Scenario(OrchestratorWorkspace Workspace, ConductorDriver Driver, SequenceAcceptanceVerifier Verifier,
        Goal[] Goals, GateReadyCandidateProjection[] Projections, MergeTrainReceipt First, MergeTrainReceipt Second);
}
