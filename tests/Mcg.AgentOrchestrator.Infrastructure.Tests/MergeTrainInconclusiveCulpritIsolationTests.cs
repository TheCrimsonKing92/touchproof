using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using ReachFixture = RepositoryTestReachTests.RepositoryFixture;

public sealed class MergeTrainInconclusiveCulpritIsolationTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    private const string FailingTest = "UnownedTests.Fails";
    private const string ReachFailingTest = "IsolationReachTests.Fails";
    private const string ReachOtherSource = "src/Mcg.AgentOrchestrator.Core/Domain/OtherReachSource.cs";
    private const string RemovedSource = "src/Mcg.AgentOrchestrator.App/Orchestration/RemovedReachSource.cs";
    private const string OtherTest = "UnownedTests.Other";
    private const string Inconclusive = "outcome=Failed attempts=1 fallback=ordinary reason=inconclusive";
    private const string SharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/Candidate0.cs";
    private const string RenamedSharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/RenamedCandidate0.cs";
    private const string DuplicateSharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/TwinCandidate0.cs";
    private const string MovedSharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/Z/Candidate0.cs";
    private const string MovedDuplicateSharedPath = "tests/Mcg.AgentOrchestrator.Core.Tests/A/RenamedTwinCandidate0.cs";
    private const string SharedBase = "public class Candidate0Tests {\n    // Main original\n    // Separator\n    // Goal original\n}\n";
    private static readonly string SharedMainChange = SharedBase.Replace("Main original", "Main change", StringComparison.Ordinal);
    private static readonly string SharedChange = SharedBase.Replace("Goal original", "Goal change", StringComparison.Ordinal);
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public void Find_EqualSetsWithDifferentOrderAndDuplicates_ReturnsSharedMember()
    {
        using var fixture = new ReceiptFixture();
        var current = fixture.Receipt("current", [0, 1, 2], OtherTest, FailingTest);
        var prior = fixture.Receipt("prior", [0, 3, 4], FailingTest, OtherTest, FailingTest);
        var another = fixture.Receipt("another", [0, 2, 4], FailingTest);
        var supporting = fixture.Receipt("supporting", [0, 4, 3], OtherTest, FailingTest);

        var evidence = Assert.IsType<MergeTrainInconclusiveCulpritIsolation.Evidence>(
            Find(current, [prior, prior, another, supporting]));
        Assert.Equal(fixture.Members[0], evidence.Member);
        var expectedIds = new[] { prior.Identity.Value, supporting.Identity.Value }.Order(StringComparer.Ordinal);
        Assert.Equal(expectedIds.Prepend(current.Identity.Value), evidence.FailedTrainIds);
        Assert.Equal([FailingTest, OtherTest], evidence.FailingIdentities);
    }

    [Fact]
    public void Find_OverlappingButUnequalSets_ReturnsNothing()
    {
        using var fixture = new ReceiptFixture();
        var current = fixture.Receipt("current", [0, 1, 2], FailingTest);
        var prior = fixture.Receipt("prior", [0, 3, 4], FailingTest, OtherTest);

        Assert.Null(Find(current, [prior]));
    }

    [Fact]
    public void Find_TwoQualifyingMembers_ReturnsNothing()
    {
        using var fixture = new ReceiptFixture();
        var current = fixture.Receipt("current", [0, 1, 2], FailingTest);
        var prior = fixture.Receipt("prior", [0, 1, 3], FailingTest);

        Assert.Null(Find(current, [prior]));
    }

    [Fact]
    public void Find_SingleTrainRepeatedInHistory_ReturnsNothing()
    {
        using var fixture = new ReceiptFixture();
        var current = fixture.Receipt("current", [0, 1, 2], FailingTest);

        Assert.Null(Find(current, []));
        Assert.Null(Find(current, [current, current]));
    }

    [Fact]
    public void Find_OnlyCountsRecordedInconclusiveFailuresOnTheSameRevision()
    {
        using var fixture = new ReceiptFixture();
        var current = fixture.Receipt("current", [0, 1, 2], FailingTest);
        var prior = fixture.Receipt("prior", [0, 3, 4], FailingTest);
        var passing = prior with { Outcome = MergeTrainGateOutcome.Passed };
        var empty = fixture.Receipt("empty", [0, 3, 4]);
        var shared = fixture.Members[0];
        fixture.Members[0] = shared with { OwnChangeIdentity = new string('e', 40) };
        var differentChange = fixture.Receipt("different-change", [0, 3, 4], FailingTest);
        fixture.Members[0] = shared with { OwnChangeIdentity = null };
        var legacy = fixture.Receipt("legacy", [0, 3, 4], FailingTest);
        fixture.Members[0] = shared with { CandidateRevision = new string('f', 40) };
        var sameChangeNewRevision = fixture.Receipt("new-revision", [0, 3, 4], FailingTest);

        Assert.Null(Find(current, [prior], _ => false));
        Assert.Null(Find(current, [passing, empty, differentChange, legacy]));
        Assert.Null(Find(legacy, [current]));
        Assert.Null(Find(empty, [current with { GateTestResultPaths = empty.GateTestResultPaths }]));
        var evidence = Assert.IsType<MergeTrainInconclusiveCulpritIsolation.Evidence>(Find(current, [sameChangeNewRevision]));
        Assert.Equal(shared, evidence.Member);
        Assert.Equal([current.Identity.Value, sameChangeNewRevision.Identity.Value], evidence.FailedTrainIds);
    }

    [Fact]
    public void FindReach_RequiresEveryFailingClassAndAnOwnChangeIdentity()
    {
        using var repository = new ReachFixture();
        using var receipts = new ReceiptFixture();
        repository.Write(ReachFixture.TestDirectory + "/IsolationReachTests.cs",
            "public class IsolationReachTests { private ChangedSource first; private OtherSource second; [Xunit.Fact] public void Fails() { } }");
        repository.Write(ReachFixture.TestDirectory + "/SecondReachTests.cs",
            "public class SecondReachTests { private ChangedSource first; [Xunit.Fact] public void Fails() { } }");
        receipts.Members[0] = receipts.Members[0] with { LandingPaths = [ReachFixture.Source] };
        receipts.Members[1] = receipts.Members[1] with { LandingPaths = [ReachFixture.Other] };
        receipts.Members[2] = receipts.Members[2] with { LandingPaths = [ReachFixture.Source, RemovedSource] };
        receipts.Members[3] = receipts.Members[3] with { LandingPaths = [ReachFixture.Source], OwnChangeIdentity = null };

        var receipt = receipts.Receipt("both", [0, 1, 2], ReachFailingTest, "SecondReachTests.Fails");
        var evidence = Assert.Single(MergeTrainInconclusiveReachImplication.Find(receipt, repository.Root, receipt.Identity.Members));
        Assert.Same(receipts.Members[0], evidence.Member);
        Assert.Equal(new[] { "IsolationReachTests:reach", "SecondReachTests:reach" }, evidence.Reach);

        var noOwnChange = receipts.Receipt("no-own-change", [3, 1, 2], ReachFailingTest, "SecondReachTests.Fails");
        Assert.Empty(MergeTrainInconclusiveReachImplication.Find(noOwnChange, repository.Root, noOwnChange.Identity.Members));

        var unknownClass = receipts.Receipt("unknown-class", [0, 1, 2], ReachFailingTest, "MissingReachTests.Fails");
        Assert.Empty(MergeTrainInconclusiveReachImplication.Find(
            unknownClass, repository.Root, unknownClass.Identity.Members));
        File.WriteAllText(receipt.GateTestResultPaths[0], "<TestRun");
        Assert.Empty(MergeTrainInconclusiveReachImplication.Find(receipt, repository.Root, receipt.Identity.Members));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NextAdmission_OneInconclusiveFailure_ExcludesEveryReachingMember(bool bothReach)
    {
        WithInconclusiveReachFailure(bothReach, scenario =>
        {
            var implicated = scenario.Projections.Take(bothReach ? 2 : 1).ToArray();
            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            Assert.Equal(implicated.SelectMany(member => new[] { MemberKey(member),
                    ConductorAcceptanceCohortAttributedMembers.Key(member.GoalId, member.CandidateRevision) }).Order(StringComparer.Ordinal),
                keys.Order(StringComparer.Ordinal));
            var records = ReachEvents(scenario.Workspace).ToArray();
            Assert.Equal(implicated.Length, records.Length);
            foreach (var member in implicated)
                AssertReachEvent(scenario.Receipt, member, Assert.Single(records, record => record.GoalId == member.GoalId.Value));
            AssertReachAdmission(scenario.Projections, keys, implicated.Select(member => member.GoalId).ToArray());
        });
    }

    [Fact]
    public void NextAdmission_AfterOneInconclusiveFailure_FollowsOwnChangeAcrossRevisions()
    {
        WithInconclusiveReachFailure(bothReach: false, scenario =>
        {
            var repo = scenario.Workspace.ExecutionDirectory;
            var original = scenario.Projections[0];
            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            AssertImplicationKeys(original, keys);

            File.WriteAllText(Path.Combine(repo, "MainIntegration.txt"), "Unrelated main change");
            RunGit(repo, "add", "MainIntegration.txt");
            RunGit(repo, "commit", "-m", "Advance main without changing the candidate patch");
            var worktree = Assert.IsType<string>(GoalWorktrees.TryResolve(repo, original.GoalId));
            RunGit(worktree, "merge", "--no-edit", "main");

            var afterIntegration = ProjectForAdmission(scenario.Driver, scenario.Goals);
            Assert.NotEqual(original.CandidateRevision, afterIntegration[0].CandidateRevision);
            Assert.NotEqual(original.MainRevision, afterIntegration[0].MainRevision);
            Assert.Equal(original.OwnChangeIdentity, afterIntegration[0].OwnChangeIdentity);
            AssertReachAdmission(afterIntegration, keys, [original.GoalId]);

            CreateWorktreeCandidate(repo, original.GoalId, ReachFixture.Source,
                "public class ChangedSource { public int Value => 2; }");
            var afterOwnChange = ProjectForAdmission(scenario.Driver, scenario.Goals);
            Assert.NotEqual(original.OwnChangeIdentity, Assert.IsType<string>(afterOwnChange[0].OwnChangeIdentity));
            AssertReachAdmission(afterOwnChange, keys, []);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunMergeTrain_ReplayCompletesReachImplicationWithOneAuditEvent(bool eventWritten)
    {
        WithInconclusiveReachFailure(bothReach: false, scenario =>
        {
            var member = scenario.Projections[0];
            Assert.Empty(scenario.Driver.ReadTrainImplicatedMemberKeys());
            if (eventWritten)
            {
                AssertReachEvent(scenario.Receipt, member, Assert.Single(ReachEvents(scenario.Workspace)));
                ExecuteImplicationSql(scenario.Workspace, "DROP TRIGGER block_reach_implication;");
            }
            else
            {
                Assert.Empty(ReachEvents(scenario.Workspace));
                File.Delete(PendingEventsPath(scenario.Workspace));
            }

            var replayed = RunInconclusive(scenario.Driver, scenario.Goals, scenario.Projections, [0, 1, 2]);
            Assert.Equal(scenario.Receipt.ReceiptId, replayed.ReceiptId);
            AssertImplicationKeys(member, scenario.Driver.ReadTrainImplicatedMemberKeys());
            AssertReachEvent(replayed, member, Assert.Single(ReachEvents(scenario.Workspace)));

            RunInconclusive(scenario.Driver, scenario.Goals, scenario.Projections, [0, 1, 2]);
            AssertImplicationKeys(member, scenario.Driver.ReadTrainImplicatedMemberKeys());
            Assert.Single(ReachEvents(scenario.Workspace));
            Assert.Equal(1, scenario.Verifier.RunCount);
        }, beforeFailure: workspace =>
        {
            if (eventWritten)
                ExecuteImplicationSql(workspace, """
                    CREATE TRIGGER block_reach_implication BEFORE INSERT ON merge_train_implicated_candidates
                    BEGIN SELECT RAISE(ABORT, 'Block implication after audit append'); END;
                    """);
            else
            {
                var pending = PendingEventsPath(workspace);
                Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
                if (Directory.Exists(pending)) Directory.Delete(pending);
                File.WriteAllText(pending, "Block creation of the pending events directory");
            }
        }, expectImplicationStoreFailure: eventWritten);
    }

    [Fact]
    public void RunMergeTrain_SecondInconclusiveFailure_ExcludesOnlySharedRevision()
    {
        WithTwoInconclusiveFailures(includePassingTrain: true, scenario =>
        {
            var shared = scenario.Shared;
            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            AssertImplicationKeys(shared, keys);
            var record = Assert.Single(IsolationEvents(scenario.Workspace));
            Assert.Equal("train-attribution", record.EventKind);
            Assert.Equal(shared.GoalId.Value, record.GoalId);
            Assert.Equal($"TRAIN_INCONCLUSIVE_ISOLATED train={scenario.Second.Identity.Value} member={shared.GoalId.Value} " +
                $"candidate_revision={shared.CandidateRevision} failed_trains={scenario.Second.Identity.Value},{scenario.First.Identity.Value} " +
                $"failing_tests={FailingTest} passing_train={scenario.Passing!.Identity.Value}", record.Detail);

            Assert.Empty(scenario.Driver.ReconcileAttributedTrainFailures(Policy));
            Assert.Equal(GoalStatus.Verified, scenario.Goals[0].Status);
            var candidates = scenario.Projections.Take(4).Select(Candidate).ToArray();
            var withoutKeys = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(candidates));
            Assert.Contains(withoutKeys.Members, member => member.GoalId == shared.GoalId);
            var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                candidates, trainImplicatedMemberKeys: keys, onSkipped: (goal, reason) => skipped.Add((goal, reason))));
            Assert.Equal((shared.GoalId, ConductorMergeTrainSkipReason.TrainImplicatedMember), Assert.Single(skipped));
            Assert.Equal(scenario.Goals.Skip(1).Take(3).Select(goal => goal.Id), selection.Members.Select(member => member.GoalId));

            var pair = ConductorAcceptanceCohortSelector.Select(candidates.Take(2).ToArray(), trainImplicatedMemberKeys: keys);
            Assert.Null(pair.Selection);
            Assert.Contains(pair.Exclusions, exclusion => exclusion.FirstGoalId == shared.GoalId &&
                exclusion.Reason == ConductorAcceptanceCohortPairExclusionReason.TrainImplicatedMember);

            var replayed = RunInconclusive(scenario.Driver, scenario.Goals, scenario.Projections, [0, 3, 4]);
            Assert.Equal(scenario.Second.ReceiptId, replayed.ReceiptId);
            Assert.Single(IsolationEvents(scenario.Workspace));
            Assert.Equal(3, scenario.Verifier.RunCount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunMergeTrain_EventStagingFails_ReplayRecordsImplicationAndOneEvent(bool tornPendingFile)
    {
        WithTwoInconclusiveFailures(includePassingTrain: false, scenario =>
        {
            Assert.Empty(scenario.Driver.ReadTrainImplicatedMemberKeys());
            Assert.Empty(IsolationEvents(scenario.Workspace));
            var pendingDirectory = PendingEventsPath(scenario.Workspace);
            File.Delete(pendingDirectory);
            var eventId = $"train-inconclusive-isolated:{MemberKey(scenario.Shared)}";
            if (tornPendingFile)
            {
                Directory.CreateDirectory(pendingDirectory);
                var eventHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventId)));
                var pendingPath = Path.Combine(pendingDirectory,
                    $"{Path.GetFileName(scenario.Workspace.ConductEventsLogPath)}.pending-{eventHash}.jsonl");
                File.WriteAllText(pendingPath, "{\"eventKind\":\"train-attrib");
            }

            var replayed = RunInconclusive(scenario.Driver, scenario.Goals, scenario.Projections, [0, 3, 4]);
            Assert.Equal(scenario.Second.ReceiptId, replayed.ReceiptId);
            AssertImplicationKeys(scenario.Shared, scenario.Driver.ReadTrainImplicatedMemberKeys());
            var record = Assert.Single(IsolationEvents(scenario.Workspace));
            Assert.Equal(eventId, record.EventId);
            Assert.Contains($"failed_trains={scenario.Second.Identity.Value},{scenario.First.Identity.Value} ", record.Detail);
            Assert.Contains($"failing_tests={FailingTest}", record.Detail);

            RunInconclusive(scenario.Driver, scenario.Goals, scenario.Projections, [0, 3, 4]);
            Assert.Single(IsolationEvents(scenario.Workspace));
            Assert.Equal(2, scenario.Verifier.RunCount);
        }, beforeSecondFailure: workspace =>
        {
            var pendingPath = PendingEventsPath(workspace);
            Directory.Delete(pendingPath);
            File.WriteAllText(pendingPath, "Block creation of the pending events directory");
        });
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    public void ThirdAdmission_MainIntegrationOnlyRevisionChange_KeepsSharedMemberOutOfTrain(
        int renamedFileCount, bool resolveDuplicateByBasename, bool convergeRenameSources)
    {
        WithTwoInconclusiveFailures(includePassingTrain: false, scenario =>
        {
            var repo = scenario.Workspace.ExecutionDirectory;
            // This edit falls inside the old patch ID's diff context but merges cleanly.
            var mainChange = SharedMainChange;
            CommitSharedSource(repo, mainChange, "Edit nearby lines on main");
            var worktree = Assert.IsType<string>(GoalWorktrees.TryResolve(repo, scenario.Shared.GoalId));
            if (renamedFileCount == 2 && !convergeRenameSources)
            {
                // The original files were identical. Exercise both ways a merge
                // can carry the same main edit across their moves.
                RunGit(worktree, "merge", "--no-commit", "main");
                var edited = resolveDuplicateByBasename ? MovedSharedPath : MovedDuplicateSharedPath;
                var unedited = resolveDuplicateByBasename ? MovedDuplicateSharedPath : MovedSharedPath;
                File.WriteAllText(Path.Combine(worktree, edited), mainChange);
                File.WriteAllText(Path.Combine(worktree, unedited), SharedBase);
                RunGit(worktree, "add", MovedSharedPath, MovedDuplicateSharedPath);
                RunGit(worktree, "commit", "--no-edit");
                Assert.Equal(mainChange, File.ReadAllText(Path.Combine(worktree, edited)));
                Assert.Equal(SharedBase, File.ReadAllText(Path.Combine(worktree, unedited)));
                Assert.False(File.Exists(Path.Combine(worktree, DuplicateSharedPath)));
            }
            else
            {
                RunGit(worktree, "merge", "--no-edit", "main");
            }
            if (renamedFileCount == 1)
                Assert.Equal(mainChange, File.ReadAllText(Path.Combine(worktree, RenamedSharedPath)));
            if (convergeRenameSources)
            {
                Assert.Equal(mainChange, File.ReadAllText(Path.Combine(repo, DuplicateSharedPath)));
                Assert.Equal(mainChange, File.ReadAllText(Path.Combine(worktree, MovedSharedPath)));
                Assert.Equal(mainChange, File.ReadAllText(Path.Combine(worktree, MovedDuplicateSharedPath)));
                Assert.False(File.Exists(Path.Combine(worktree, DuplicateSharedPath)));
            }
            if (renamedFileCount > 0)
                Assert.False(File.Exists(Path.Combine(worktree, SharedPath)));
            RunGit(repo, "repack", "-a", "-d");

            var projections = ProjectForAdmission(scenario.Driver, scenario.Goals);
            var shared = projections[0];
            string identity;
            using (var launches = LaunchLockTelemetry.BeginCapture())
            {
                identity = Assert.IsType<string>(shared.OwnChangeIdentity);
                Assert.Equal(0, launches.Snapshot().Launches);
            }
            Assert.NotEqual(scenario.Shared.CandidateRevision, shared.CandidateRevision);
            Assert.NotEqual(scenario.Shared.MainRevision, shared.MainRevision);
            var failedTrains = scenario.Driver.MergeTrainReceiptStore!.ReadReceiptsForGoal(shared.GoalId);
            Assert.Equal(2, failedTrains.Count);
            Assert.All(failedTrains, train => Assert.Equal(identity,
                Assert.Single(train.Identity.Members, member => member.GoalId == shared.GoalId).OwnChangeIdentity));

            var handoff = JsonSerializer.Serialize(ConductorGroupedGateMember.From(shared));
            var childMember = Assert.IsType<ConductorGroupedGateMember>(JsonSerializer.Deserialize<ConductorGroupedGateMember>(handoff));
            Assert.Equal(identity, childMember.ToProjection(shared.MainRevision).OwnChangeIdentity);

            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            Assert.DoesNotContain(ConductorAcceptanceCohortAttributedMembers.Key(shared.GoalId, shared.CandidateRevision), keys);
            var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                projections.Select(Candidate).ToArray(), trainImplicatedMemberKeys: keys,
                onSkipped: (goal, reason) => skipped.Add((goal, reason))));
            Assert.Equal((shared.GoalId, ConductorMergeTrainSkipReason.TrainImplicatedMember), Assert.Single(skipped));
            Assert.Equal(projections.Skip(1).Take(3).Select(member => member.GoalId), selection.Members.Select(member => member.GoalId));
        }, renamedFileCount: renamedFileCount, convergeRenameSources: convergeRenameSources);
    }

    [Fact]
    public void ThirdAdmission_ChangedOwnChange_ReadmitsSharedMember()
    {
        WithTwoInconclusiveFailures(includePassingTrain: false, scenario =>
        {
            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            AssertImplicationKeys(scenario.Shared, keys);
            CreateWorktreeCandidate(scenario.Workspace.ExecutionDirectory, scenario.Shared.GoalId, SharedPath,
                SharedChange.Replace("Goal change", "Goal revised", StringComparison.Ordinal));

            var projections = ProjectForAdmission(scenario.Driver, scenario.Goals);
            var shared = projections[0];
            Assert.NotEqual(scenario.Shared.OwnChangeIdentity, Assert.IsType<string>(shared.OwnChangeIdentity));
            var selection = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                projections.Select(Candidate).ToArray(), trainImplicatedMemberKeys: keys));
            Assert.Same(shared, selection.Members[0]);
        });
    }

    [Fact]
    public void ReadImplication_OwnChangeSurvivesExactRevisionExpiry()
    {
        using var fixture = new ReceiptFixture();
        var database = Path.Combine(fixture.DirectoryPath, "train.db");
        var clock = new AcceptanceLaneWaitTestClock();
        var store = new MergeTrainAcceptanceStore(database, clock);
        var member = fixture.Members[0];
        var identity = Assert.IsType<string>(member.OwnChangeIdentity);
        store.RecordTrainImplicatedOwnChange(member.GoalId, identity, member.CandidateRevision, "train", new string('c', 40));

        clock.Utc = clock.Utc.AddDays(8);
        var reopened = new MergeTrainAcceptanceStore(database, clock);
        Assert.Equal(ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(member.GoalId, identity),
            Assert.Single(reopened.ReadTrainImplicatedCandidateKeys()));
    }

    [Fact]
    public void CompleteSoloFailure_PreservesExclusionUntilCandidateRevisionChanges()
    {
        WithTwoInconclusiveFailures(includePassingTrain: false, scenario =>
        {
            var shared = scenario.Shared;
            var goal = scenario.Goals[0];
            Assert.DoesNotContain("passing_train=", Assert.Single(IsolationEvents(scenario.Workspace)).Detail);
            var solo = new ConductorParallelAcceptanceCandidate(goal, 0, shared.LandingPaths, shared.ResourceKeys,
                shared.LandingPaths, [], shared.BranchRevision, shared.MainRevision);
            var failure = new AcceptanceVerificationSummary(false, [], FailureDetail: "Solo acceptance failed",
                FailedChecks: ["solo"], BranchHeadSha: shared.BranchRevision, MainHeadSha: shared.MainRevision,
                AttemptId: "fixture-solo-attempt", RequiresSoloFailureReceipt: true);

            var result = scenario.Driver.CompleteParallelLandingAcceptance(solo, Policy, failure, out var leaseHeld);
            Assert.False(leaseHeld);
            Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            var recorded = Assert.IsType<AcceptanceFailureSummary>(goal.LatestAcceptanceFailure);
            Assert.Equal(shared.BranchRevision, recorded.BranchHeadSha);
            Assert.Equal(shared.MainRevision, recorded.MainHeadSha);
            Assert.Equal("solo", Assert.Single(recorded.FailedChecks));
            Assert.Equal(failure.AttemptId, recorded.AttemptId);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);

            var keys = scenario.Driver.ReadTrainImplicatedMemberKeys();
            AssertImplicationKeys(shared, keys);
            var partners = scenario.Projections.Skip(1).Take(2).Select(Candidate).ToArray();
            var unchanged = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                [Candidate(shared), .. partners], trainImplicatedMemberKeys: keys));
            Assert.Equal(partners.Select(partner => partner.GoalId), unchanged.Members.Select(member => member.GoalId));

            var revision = CreateWorktreeCandidate(scenario.Workspace.ExecutionDirectory, goal.Id, shared.LandingPaths[0],
                "public class RevisedCandidateTests { }");
            var changed = new GateReadyCandidateProjection(shared.GoalId, shared.LifecycleState, shared.VerificationState,
                shared.ChangeRiskTier, shared.AutoPromotionDisposition, shared.LandingPaths, shared.ResourceKeys,
                shared.MergeEvidence with { BranchRevision = revision });
            Assert.NotEqual(shared.CandidateRevision, changed.CandidateRevision);
            var identity = Assert.IsType<string>(new MergeTrainOwnChangeIdentityResolver().Resolve(
                scenario.Workspace.ExecutionDirectory, changed));
            Assert.NotEqual(shared.OwnChangeIdentity, identity);
            changed = changed.WithOwnChangeIdentity(() => identity);
            var eligible = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
                [Candidate(changed), .. partners], trainImplicatedMemberKeys: keys));
            Assert.Same(changed, eligible.Members[0]);
        });
    }

    private void WithInconclusiveReachFailure(bool bothReach, Action<ReachScenario> verify,
        Action<OrchestratorWorkspace>? beforeFailure = null, bool expectImplicationStoreFailure = false)
    {
        var copy = template.Copy(bothReach ? "two-inconclusive-reachers" : "one-inconclusive-reacher", 4, (repo, ids) =>
        {
            RunGit(repo, "config", "--local", "core.autocrlf", "false");
            AddAcceptanceManifest(repo);
            ReachFixture.Populate(repo);
            ReachFixture.WriteAt(repo, ReachOtherSource, "public class OtherReachSource { }");
            ReachFixture.WriteAt(repo, RemovedSource, "public class RemovedReachSource { }");
            var otherType = bothReach ? "private OtherReachSource second;" : "";
            ReachFixture.WriteAt(repo, ReachFixture.TestDirectory + "/IsolationReachTests.cs",
                $"public class IsolationReachTests {{ private ChangedSource first; {otherType} [Xunit.Fact] public void Fails() {{ }} }}");
            RunGit(repo, "add", "src", "tests");
            RunGit(repo, "commit", "-m", "Seed reach attribution sources");

            CreateWorktreeCandidate(repo, ids[0], ReachFixture.Source, "public class ChangedSource { public int Value => 1; }");
            CreateWorktreeCandidate(repo, ids[1], ReachOtherSource, "public class OtherReachSource { public int Value => 1; }");
            var unresolved = GoalWorktrees.Ensure(repo, ids[2]);
            RunGit(unresolved, "rm", RemovedSource);
            // Broad impact from this project edit leaves earlier impact attribution inconclusive.
            CreateWorktreeCandidate(repo, ids[2], "src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>");
            CreateWorktreeCandidate(repo, ids[3], "tests/Mcg.AgentOrchestrator.Dashboard.Tests/ReserveCandidate.cs",
                "public class ReserveCandidateTests { }");
        });
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = CreateTrainGoals(copy, kernel);
            var redTrx = MergeTrainFocusedRecheckTests.WriteTrx(copy.Repo, "reach-red.trx", [(ReachFailingTest, "Failed")]);
            var verifier = new SequenceAcceptanceVerifier([new(false, false, 1, "train failed",
                Checks: [new AcceptanceCheckResult("train", false, 1, "train failed")], TestResultPaths: [redTrx])]);
            var soloTrx = MergeTrainFocusedRecheckTests.WriteTrx(copy.Repo, "reach-solo.trx", [(ReachFailingTest, "Passed")]);
            var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
            var driver = CreateInconclusiveDriver(kernel, workspace, verifier, soloTrx);
            var projections = ProjectForAdmission(driver, goals);
            AssertReachAdmission(projections, driver.ReadTrainImplicatedMemberKeys(), []);
            Assert.Contains(RemovedSource, projections[2].LandingPaths);

            beforeFailure?.Invoke(workspace);
            MergeTrainReceipt receipt;
            if (expectImplicationStoreFailure)
            {
                var error = Assert.Throws<SqliteException>(() =>
                {
                    RunInconclusive(driver, goals, projections, [0, 1, 2]);
                });
                Assert.Contains("Block implication after audit append", error.Message);
                receipt = Assert.Single(driver.MergeTrainReceiptStore!.ReadReceiptsForGoal(goals[0].Id));
                Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
            }
            else
            {
                receipt = RunInconclusive(driver, goals, projections, [0, 1, 2]);
            }
            Assert.Equal(1, verifier.RunCount);
            verify(new(workspace, driver, verifier, goals, projections, receipt));
            AssertNoMergeTrainWorkspaces(copy.Repo);
        }
        finally { DeleteDirectory(copy.Repo); }
    }

    private void WithTwoInconclusiveFailures(bool includePassingTrain, Action<Scenario> verify,
        Action<OrchestratorWorkspace>? beforeSecondFailure = null, int renamedFileCount = 0,
        bool convergeRenameSources = false)
    {
        string[] projects = ["Core", "Infrastructure", "Dashboard", "Execution", "Domain"];
        var recipe = renamedFileCount switch
        {
            0 => "inconclusive-isolation",
            1 => "inconclusive-isolation-rename",
            2 when convergeRenameSources => "inconclusive-isolation-converging-renames",
            _ => "inconclusive-isolation-duplicate-renames"
        };
        var copy = template.Copy(recipe, projects.Length, (repo, ids) =>
        {
            // Keep checkout bytes consistent with the template's hermetic index refresh.
            RunGit(repo, "config", "--local", "core.autocrlf", "false");
            AddAcceptanceManifest(repo);
            CommitSharedSource(repo, SharedBase, "Seed shared candidate source");
            if (renamedFileCount == 2)
            {
                File.WriteAllText(Path.Combine(repo, DuplicateSharedPath), convergeRenameSources ? SharedMainChange : SharedBase);
                RunGit(repo, "add", DuplicateSharedPath);
                RunGit(repo, "commit", "-m", "Seed duplicate shared candidate source");
            }
            if (renamedFileCount > 0)
            {
                var worktree = GoalWorktrees.Ensure(repo, ids[0]);
                if (renamedFileCount == 2)
                {
                    // Cross the basenames in the convergence case so the
                    // basename heuristic disagrees with the original moves.
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(worktree, MovedSharedPath))!);
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(worktree, MovedDuplicateSharedPath))!);
                    RunGit(worktree, "mv", SharedPath, convergeRenameSources ? MovedDuplicateSharedPath : MovedSharedPath);
                    RunGit(worktree, "mv", DuplicateSharedPath, convergeRenameSources ? MovedSharedPath : MovedDuplicateSharedPath);
                }
                else
                {
                    RunGit(worktree, "mv", SharedPath, RenamedSharedPath);
                }
                RunGit(worktree, "commit", "-m", "Rename shared candidate source");
            }
            else
            {
                CreateWorktreeCandidate(repo, ids[0], SharedPath, SharedChange);
            }
            for (var index = 1; index < ids.Length; index++)
                CreateWorktreeCandidate(repo, ids[index], $"tests/Mcg.AgentOrchestrator.{projects[index]}.Tests/Candidate{index}.cs",
                    $"public class Candidate{index}Tests {{ }}");
        });
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = CreateTrainGoals(copy, kernel);
            var redTrx = MergeTrainFocusedRecheckTests.WriteTrx(copy.Repo, "red.trx", [(FailingTest, "Failed")]);
            var red = new AcceptanceVerificationResult(false, false, 1, "train failed",
                Checks: [new AcceptanceCheckResult("train", false, 1, "train failed")], TestResultPaths: [redTrx]);
            var green = new AcceptanceVerificationResult(true, false, 0, null,
                Checks: [new AcceptanceCheckResult("train", true, 0, null)],
                TestResultPaths: [WritePassingTrx(copy.Repo, "passed.trx")]);
            var soloTrx = MergeTrainFocusedRecheckTests.WriteTrx(copy.Repo, "member-pass.trx", [(FailingTest, "Passed")]);
            var verifier = new SequenceAcceptanceVerifier(includePassingTrain ? [red, green, red] : [red, red]);
            var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
            var driver = CreateInconclusiveDriver(kernel, workspace, verifier, soloTrx);
            var projections = goals.Select(goal => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
                driver.ProjectGateReadyCandidate(goal, Policy)).Projection).ToArray();
            var first = RunInconclusive(driver, goals, projections, [0, 1, 2]);
            Assert.Empty(driver.ReadTrainImplicatedMemberKeys());
            Assert.Empty(IsolationEvents(workspace));

            MergeTrainReceipt? passing = null;
            if (includePassingTrain)
            {
                var run = driver.RunMergeTrain(new([projections[1], projections[3]]), goals, Policy, gateOnly: true);
                passing = Assert.IsType<MergeTrainReceipt>(run.Receipt);
                Assert.Equal(MergeTrainGateOutcome.Passed, passing.Outcome);
            }

            beforeSecondFailure?.Invoke(workspace);
            var second = RunInconclusive(driver, goals, projections, [0, 3, 4]);
            Assert.NotEqual(first.Identity.Value, second.Identity.Value);
            verify(new(workspace, driver, verifier, goals, projections, first, second, passing));
            AssertNoMergeTrainWorkspaces(copy.Repo);
        }
        finally { DeleteDirectory(copy.Repo); }
    }

    private static Goal[] CreateTrainGoals(CohortCandidateTemplate.PreparedRepository copy, AgentOrchestratorKernel kernel) =>
        copy.GoalIds.Select((_, index) =>
        {
            var goal = copy.CreateCompletedGoal(kernel, index, $"Train member {index}");
            kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                { AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"] });
            return goal;
        }).ToArray();

    private static ConductorDriver CreateInconclusiveDriver(AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace,
        SequenceAcceptanceVerifier verifier, string soloTrx) =>
        new(kernel, workspace, verifier, AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
            cleanupHooks: CreateIsolatedCleanupContext(workspace.ExecutionDirectory).Hooks)
        {
            MergeTrainBisectionRunner = (_, _, _, _) => null,
            MergeTrainMemberRunner = (_, main, _, _) => new("member-pass", main,
                new(ConductorCohortFocusedPassKind.Executed, [], [], 1, true, [soloTrx], new string('b', 40)))
        };

    private static void CommitSharedSource(string repo, string contents, string message)
    {
        var file = Path.Combine(repo, SharedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
        RunGit(repo, "add", SharedPath);
        RunGit(repo, "commit", "-m", message);
    }

    private static GateReadyCandidateProjection[] ProjectForAdmission(ConductorDriver driver, Goal[] goals) => goals
        .Select(goal => Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
            driver.ProjectGroupedAdmissionCandidate(goal, Policy, kernelArgument: null)).Projection).ToArray();

    private static void AssertReachAdmission(GateReadyCandidateProjection[] projections, IReadOnlySet<string> keys,
        GoalId[] excluded)
    {
        var skipped = new List<(GoalId, ConductorMergeTrainSkipReason)>();
        var next = Assert.IsType<ConductorMergeTrainSelection>(ConductorMergeTrainSelector.Select(
            projections.Select(Candidate).ToArray(), trainImplicatedMemberKeys: keys,
            onSkipped: (goal, reason) => skipped.Add((goal, reason))));
        Assert.Equal(excluded.Select(goal => (goal, ConductorMergeTrainSkipReason.TrainImplicatedMember)), skipped);
        Assert.Equal(projections.Select(member => member.GoalId).Except(excluded).Take(ConductorMergeTrainSelector.MaximumMembers),
            next.Members.Select(member => member.GoalId));
    }

    private static void AssertReachEvent(MergeTrainReceipt receipt, GateReadyCandidateProjection member, ConductEventRecord record)
    {
        Assert.Equal("train-attribution", record.EventKind);
        Assert.Equal(member.GoalId.Value, record.GoalId);
        Assert.Equal($"train-inconclusive-reach:{receipt.Identity.Value}:{MemberKey(member)}", record.EventId);
        Assert.Contains($"train={receipt.Identity.Value} member={member.GoalId.Value} ", record.Detail);
        Assert.Contains($"candidate_revision={member.CandidateRevision} own_change={member.OwnChangeIdentity} ", record.Detail);
        Assert.Contains($"failing_tests={ReachFailingTest} failing_classes=IsolationReachTests reach=IsolationReachTests:reach", record.Detail);
    }

    private static void ExecuteImplicationSql(OrchestratorWorkspace workspace, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static MergeTrainReceipt RunInconclusive(ConductorDriver driver, Goal[] goals,
        GateReadyCandidateProjection[] projections, int[] indices)
    {
        var result = driver.RunMergeTrain(new(indices.Select(index => projections[index]).ToArray()), goals, Policy, gateOnly: true);
        Assert.Equal(Inconclusive, result.Detail);
        Assert.Empty(result.Ejections);
        var receipt = Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt);
        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        return receipt;
    }

    private static IEnumerable<ConductEventRecord> IsolationEvents(OrchestratorWorkspace workspace) =>
        AttributionEvents(workspace, "TRAIN_INCONCLUSIVE_ISOLATED ");

    private static IEnumerable<ConductEventRecord> ReachEvents(OrchestratorWorkspace workspace) =>
        AttributionEvents(workspace, "TRAIN_INCONCLUSIVE_REACH_IMPLICATED ");

    private static IEnumerable<ConductEventRecord> AttributionEvents(OrchestratorWorkspace workspace, string prefix)
    {
        var path = workspace.ConductEventsLogPath;
        if (!File.Exists(path)) return [];

        return File.ReadLines(path)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Where(record => record.Detail.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static string PendingEventsPath(OrchestratorWorkspace workspace) =>
        Path.Combine(Path.GetDirectoryName(workspace.ConductEventsLogPath)!, ConductEventLogWriter.PendingEventsDirectoryName);

    private static string MemberKey(GateReadyCandidateProjection projection) =>
        ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(projection.GoalId, Assert.IsType<string>(projection.OwnChangeIdentity));

    private static void AssertImplicationKeys(GateReadyCandidateProjection projection, IReadOnlySet<string> keys) =>
        Assert.Equal(new[] { ConductorAcceptanceCohortAttributedMembers.Key(projection.GoalId, projection.CandidateRevision), MemberKey(projection) }
            .Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));

    private static ConductorSpeculativeAcceptanceCandidate Candidate(GateReadyCandidateProjection projection) =>
        new(projection.GoalId, new GateReadyCandidateProjectionResult.Ready(projection));

    private static MergeTrainInconclusiveCulpritIsolation.Evidence? Find(MergeTrainReceipt current,
        MergeTrainReceipt[] history, Func<MergeTrainReceipt, bool>? wasInconclusive = null) =>
        MergeTrainInconclusiveCulpritIsolation.Find(current,
            goalId => history.Where(receipt => receipt.Identity.Members.Any(member => member.GoalId == goalId)).ToArray(),
            wasInconclusive ?? (_ => true));

    private sealed record Scenario(OrchestratorWorkspace Workspace, ConductorDriver Driver,
        SequenceAcceptanceVerifier Verifier, Goal[] Goals, GateReadyCandidateProjection[] Projections,
        MergeTrainReceipt First, MergeTrainReceipt Second, MergeTrainReceipt? Passing)
    {
        internal GateReadyCandidateProjection Shared => Projections[0];
    }

    private sealed record ReachScenario(OrchestratorWorkspace Workspace, ConductorDriver Driver,
        SequenceAcceptanceVerifier Verifier, Goal[] Goals, GateReadyCandidateProjection[] Projections, MergeTrainReceipt Receipt);

    private sealed class ReceiptFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("train-isolation-");
        internal string DirectoryPath => _directory.FullName;
        internal MergeTrainMemberBinding[] Members { get; } = MergeTrainPrefixBisectionTests.Members(5)
            .Select((member, index) =>
            {
                var revision = new string((char)('1' + index), 40);
                return (member with { BranchRevision = revision, CandidateRevision = revision, OwnChangeIdentity = revision })
                    .WithRebasedHead(revision);
            }).ToArray();

        internal MergeTrainReceipt Receipt(string name, int[] indices, params string[] failing)
        {
            var identity = MergeTrainIdentity.Create(indices.Select(index => Members[index]).ToArray(),
                new string('a', 40), new string('b', 40), "manifest");
            var trx = MergeTrainFocusedRecheckTests.WriteTrx(_directory.FullName, name + ".trx",
                failing.Select(test => (test, "Failed")).ToArray());
            return new(name, identity, MergeTrainGateOutcome.Failed, DateTimeOffset.UnixEpoch, 0, ["train"], 1, [trx]);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
