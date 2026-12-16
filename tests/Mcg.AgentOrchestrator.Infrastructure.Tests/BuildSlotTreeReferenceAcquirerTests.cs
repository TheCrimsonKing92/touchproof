using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository and build storage.
public sealed class BuildSlotTreeReferenceAcquirerTests : AcceptanceCohortWorkflowTests
{
    private const string FocusedTest = "Fixture.Shared.FailsA";

    [Fact]
    public async Task WorkerBuild_RecordsTheInvocationsWorktreeDigest()
    {
        using var fixture = new WorkerBuildRequestFixture();
        using var current = Process.GetCurrentProcess();
        var response = await fixture.Host().ExecuteAsync(
            new WorkerBuildRequest(1, "tree-reference", [WorkerBuildRequestFixture.Project], "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(current), CancellationToken.None);

        Assert.Equal(WorkerBuildOutcome.Success, response.Outcome);
        var invocation = Assert.Single(fixture.ReadJournaledInvocations());
        Assert.Matches(@"\Awbc1:git-tree:[0-9a-f]{40}\z", invocation.TreeDigest);
        var journal = Assert.Single(Directory.EnumerateFiles(fixture.Storage.RootPath,
            BuildSlotHoldRecord.JournalFileName, SearchOption.AllDirectories));
        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=worker-build:", reason);
        Assert.EndsWith(" tree=" + invocation.TreeDigest, reason);
    }

    [Fact]
    public void MainFullVerification_RecordsTheReservedCommit()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace with { IntegrationBranch = "main" };
        var root = workspace.ExecutionDirectory;
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", executionDirectory: root, buildStorageRoot: new(Path.Combine(root, "build-storage")));
        var verifier = new MainFullVerificationConfirmationTests.RecordingVerifier(
            _ => throw new InvalidOperationException("Reservation should not execute verification."));
        var runner = new MainFullVerificationRunner(workspace, verifier, acceptance, new(events), new(events));
        var commit = new string('a', 40);

        var run = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(commit, CancellationToken.None));
        string journal;
        using (var lease = Assert.IsType<DotnetBuildEnvironmentLease>(run.Lease))
        {
            Assert.Equal(commit, lease.Environment.TreeReference);
            journal = Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);
        }
        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=main-full-verification:", reason);
        Assert.EndsWith(" head=" + commit, reason);
    }

    [Fact]
    public void MergeTrainRounds_RecordsTheBuiltCommit()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var root = workspace.ExecutionDirectory;
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", executionDirectory: root, buildStorageRoot: new(Path.Combine(root, "build-storage")));
        var commit = new string('b', 40);

        string journal;
        using (var lease = Assert.IsType<DotnetBuildEnvironmentLease>(acceptance.AcquireCohortStableSlotLeaseInRounds(
            "train-id", "merge-train:k", 1, CancellationToken.None, treeReference: commit)))
        {
            Assert.Equal(commit, lease.Environment.TreeReference);
            journal = Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);
        }
        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=merge-train:", reason);
        Assert.EndsWith(" head=" + commit, reason);
    }

    [Fact]
    public void Rounds_WithoutTreeReference_RecordsNoHeadOrTree()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var root = workspace.ExecutionDirectory;
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", executionDirectory: root, buildStorageRoot: new(Path.Combine(root, "build-storage")));

        string journal;
        using (var lease = Assert.IsType<DotnetBuildEnvironmentLease>(acceptance.AcquireCohortStableSlotLeaseInRounds(
            "train-id", "merge-train:k", 1, CancellationToken.None)))
        {
            journal = Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);
        }
        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=merge-train:", reason);
        Assert.DoesNotContain(" head=", reason);
        Assert.DoesNotContain(" tree=", reason);
    }

    [Fact]
    public void SoloRepairCheck_SingleRequest_RecordsTheCheckoutCommit()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var storageRoot = new DotnetBuildStorageRoot(Path.Combine(workspace.ExecutionDirectory, "build-storage-single"));
        var request = new SoloRepairCheckRequest("single", SoloRepairReplayTests.Finding(), new string('a', 40),
            new string('b', 40), RunBaseline: false, AllowCandidatePass: false, ProofIdentity: "proof-single");
        var attempt = new SoloRepairCheckAttempt(Guid.NewGuid(), request, workspace.OrchestratorDirectory,
            workspace.ExecutionDirectory, "main", null);

        string journal;
        using (var lease = SoloRepairCheckAttemptCoordinator.AcquireRepairCheckSlot(attempt, request.Key, storageRoot,
            CancellationToken.None))
        {
            journal = Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);
        }

        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=solo-repair-check:" + request.Key + " ", reason);
        Assert.EndsWith(" head=" + request.CheckoutSha, reason);
    }

    [Fact]
    public void SoloRepairCheck_Batch_RecordsTheFirstMembersCheckoutCommit()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var storageRoot = new DotnetBuildStorageRoot(Path.Combine(workspace.ExecutionDirectory, "build-storage-batch"));
        var request = new SoloRepairCheckRequest("attempt", SoloRepairReplayTests.Finding(), new string('c', 40),
            new string('b', 40), RunBaseline: false, AllowCandidatePass: false, ProofIdentity: "proof-attempt");
        var first = request with { Key = "first", CheckoutSha = new string('d', 40), ProofIdentity = "proof-first" };
        var second = request with { Key = "second", CheckoutSha = new string('e', 40), ProofIdentity = "proof-second" };
        var batch = new SoloRepairCheckBatch("goal", [new(first, "Sample.Tests", []), new(second, "Sample.Tests", [])]);
        var attempt = new SoloRepairCheckAttempt(Guid.NewGuid(), request, workspace.OrchestratorDirectory,
            workspace.ExecutionDirectory, "main", null) { Batch = batch };

        string journal;
        using (var lease = SoloRepairCheckAttemptCoordinator.AcquireRepairCheckSlot(attempt, batch.Key, storageRoot,
            CancellationToken.None))
        {
            journal = Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);
        }

        var reason = ReadHoldReason(journal);
        Assert.StartsWith("holder=solo-repair-check:" + batch.Key + " ", reason);
        Assert.EndsWith(" head=" + first.CheckoutSha, reason);
    }

    [Fact]
    public void ParallelAcceptanceAttempt_RecordsTheCandidateBranchHead()
    {
        var head = new string('c', 40);
        var hold = ReadAttemptHold(head);

        Assert.StartsWith("holder=parallel-acceptance:", hold.Reason);
        Assert.EndsWith(" head=" + head, hold.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParallelAcceptanceAttempt_WithoutBranchHead_RecordsNoHeadOrTree(string? head)
    {
        var knownHead = new string('c', 40);
        Assert.EndsWith(" head=" + knownHead, ReadAttemptHold(knownHead).Reason);

        var hold = ReadAttemptHold(head);

        Assert.StartsWith("holder=parallel-acceptance:", hold.Reason);
        Assert.Null(hold.TreeReference);
        Assert.DoesNotContain(" head=", hold.Reason);
        Assert.DoesNotContain(" tree=", hold.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeTrainPartitionRunners_ForwardThePartitionTreeRevision(bool memberRecheck)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            var hold = ReadPartitionHold(repo, memberRecheck);

            Assert.Equal(hold.PartitionTree, hold.ForwardedTree);
            Assert.StartsWith("holder=unlabeled ", hold.Reason);
            Assert.EndsWith(" head=" + hold.PartitionTree, hold.Reason);
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public async Task MainSuspectReleaseProbe_RecordsTheMainTip()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var tip = RunGitOutput(repo, "rev-parse", "main").Trim();

            var reason = await ReadReleaseProbeHoldAsync(repo, tip);

            Assert.StartsWith("holder=unlabeled ", reason);
            Assert.EndsWith(" head=" + tip, reason);
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public async Task BuildAttribution_ResolvesEveryReferencedConsumerClass()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var tip = RunGitOutput(repo, "rev-parse", "main").Trim();
            var mainTree = RunGitOutput(repo, "rev-parse", "main^{tree}").Trim();
            var workerTree = new string('1', 40);
            var fullVerificationHead = new string('a', 40);
            var trainHead = new string('b', 40);
            var attemptHead = new string('c', 40);
            var repairHead = new string('d', 40);
            var partition = ReadPartitionHold(repo, memberRecheck: false);
            var at = DateTimeOffset.UnixEpoch;
            string FormatHold(string holder, string reference) =>
                new BuildSlotHoldRecord(holder, at, at, [], reference).FormatDetails();

            // The four existing acquirers have their own journal tests. Use real hold details
            // from the newly wired paths so a missing reference also fails this report test.
            string[] reasons =
            [
                FormatHold("worker-build:invocation", "wbc1:git-tree:" + workerTree),
                FormatHold("main-full-verification:main", fullVerificationHead),
                FormatHold("merge-train:train", trainHead),
                FormatHold("solo-repair-check:repair", repairHead),
                ReadAttemptHold(attemptHead).Reason,
                partition.Reason,
                await ReadReleaseProbeHoldAsync(repo, tip)
            ];
            var treesByHead = new Dictionary<string, string>
            {
                [fullVerificationHead] = new string('2', 40),
                [trainHead] = new string('3', 40),
                [repairHead] = new string('4', 40),
                [attemptHead] = new string('5', 40),
                [partition.PartitionTree] = partition.PartitionTree,
                [tip] = mainTree
            };
            var records = reasons.Select((reason, index) =>
                new BuildAttributionJournalRecord("LEASE_HELD", at, 1, $"slot-{index}", "released", reason, "")).ToArray();
            var report = BuildAttributionReport.Build(new(records, [], []), at, at.AddDays(1),
                head => treesByHead.GetValueOrDefault(head));

            Assert.Equal(7, report.Summary.Holds);
            Assert.Equal(0, report.Summary.UnresolvedTreeHolds);
            Assert.Equal(treesByHead.Values.Append(workerTree).Order(StringComparer.Ordinal),
                report.Trees.Select(row => row.Tree).Order(StringComparer.Ordinal));
        }
        finally { DeleteDirectory(repo); }
    }

    private static (string Reason, string? TreeReference) ReadAttemptHold(string? head)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        using var snapshot = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            new ProcessCommandLineSnapshot(new Dictionary<int, string>()));
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", runInline: true, executionDirectory: workspace.ExecutionDirectory,
            buildStorageRoot: new(Path.Combine(workspace.ExecutionDirectory, "build-storage")));
        var goal = new AgentOrchestratorKernel().CreateGoal("Gate member",
            [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Member.cs"], head, "main");
        DotnetBuildEnvironmentLease? acquired = null;

        coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Permissive,
            (current, _, lease, _, _) =>
            {
                acquired = lease;
                return ConductorParallelAcceptanceRunResult.Accepted(current,
                    AcceptanceVerificationSummary.PassedWithNoUnmetCriteria);
            });

        Assert.NotNull(acquired);
        return (ReadHoldReason(HoldJournal(acquired)), acquired.Environment.TreeReference);
    }

    private (string Reason, string PartitionTree, string? ForwardedTree) ReadPartitionHold(string repo, bool memberRecheck)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var cleanup = CreateIsolatedCleanupContext(repo);
        var main = RunGitOutput(repo, "rev-parse", "main").Trim();
        const string path = "member.txt";
        var candidate = CreateCandidate(repo, "11111111000000000000000000000000", path, "member content");
        var member = TrainBind(candidate.GoalId, candidate.Revision, path, "member-resource");
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            workspace.IntegrationBranch, executionDirectory: repo,
            buildStorageRoot: new(Path.Combine(workspace.OrchestratorDirectory, "partition-build-storage")));
        var verifier = new FocusedVerifier((_, _) => throw new InvalidOperationException("Unexpected focused verification."));
        var stopAfterLease = new InvalidOperationException("Hold recorded.");
        string? partitionTree = null;
        string? forwardedTree = null;
        string? journal = null;

        DotnetBuildEnvironmentLease RecordLease(string runId, string? treeReference, CancellationToken token)
        {
            forwardedTree = treeReference;
            var checkout = Assert.Single(Directory.EnumerateDirectories(Path.Combine(repo, GoalWorktrees.DirectoryName), "p-*"));
            partitionTree = RunGitOutput(checkout, "rev-parse", "HEAD^{tree}").Trim();
            using var lease = coordinator.AcquireCohortStableSlotLease(runId, token, treeReference: treeReference);
            journal = HoldJournal(lease);
            throw stopAfterLease;
        }

        if (memberRecheck)
        {
            var run = MergeTrainMemberRecheckRunner.Create(verifier, workspace, cleanup.Hooks, RecordLease);
            var selection = new ConductorCohortFocusedSelection("FullyQualifiedName~" + FocusedTest, [FocusedTest]);
            Assert.Throws<MergeTrainMemberRecheckUnavailableException>(() => run(member, main, selection, CancellationToken.None));
        }
        else
        {
            var run = MergeTrainPrefixRunner.Create(workspace, verifier, cleanup.Hooks, member.GoalId, RecordLease);
            Assert.Same(stopAfterLease, Assert.Throws<InvalidOperationException>(() =>
                run([member], main, [FocusedTest], CancellationToken.None)));
        }

        Assert.NotNull(partitionTree);
        Assert.NotEqual(RunGitOutput(repo, "rev-parse", "main^{tree}").Trim(), partitionTree);
        Assert.NotNull(journal);
        return (ReadHoldReason(journal), partitionTree, forwardedTree);
    }

    private async Task<string> ReadReleaseProbeHoldAsync(string repo, string tip)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        string? journal = null;
        var verifier = new FocusedVerifier((checkout, lease) =>
        {
            Assert.True(lease.IsExecutionLockHeld);
            Assert.Equal(tip, RunGitOutput(checkout, "rev-parse", "HEAD").Trim());
            journal = HoldJournal(lease);
        });
        var driver = new ConductorDriver(new AgentOrchestratorKernel(), workspace, verifier,
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
            cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);

        var result = await driver.CreateMainSuspectReleaseProbe().RunAsync(tip, [FocusedTest], CancellationToken.None);

        Assert.Equal(MainSuspectReleaseProbeOutcome.Passed, result.Outcome);
        Assert.NotNull(journal);
        return ReadHoldReason(journal);
    }

    private sealed class FocusedVerifier(Action<string, DotnetBuildEnvironmentLease> observe) : IGoalAcceptanceVerifier
    {
        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Expected focused verification.");

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            observe(worktreePath, Assert.IsType<DotnetBuildEnvironmentLease>(stableSlotLease));
            return Task.FromResult(new FocusedEvidenceRunResult(request, true, true, "passed",
                [new AcceptanceCheckResult("focused", true, 0, "passed", ExecutedTestCount: 1)]));
        }
    }

    private static string HoldJournal(DotnetBuildEnvironmentLease lease) =>
        Path.Combine(Path.GetDirectoryName(lease.Environment.ExecutionLockPath)!, BuildSlotHoldRecord.JournalFileName);

    private static string ReadHoldReason(string journal)
    {
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(journal)));
        Assert.Equal("LEASE_HELD", entry.RootElement.GetProperty("event").GetString());
        return entry.RootElement.GetProperty("reason").GetString()!;
    }
}
