using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class BuildSlotTreeReferenceAcquirerTests
{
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

    private static string ReadHoldReason(string journal)
    {
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(journal)));
        Assert.Equal("LEASE_HELD", entry.RootElement.GetProperty("event").GetString());
        return entry.RootElement.GetProperty("reason").GetString()!;
    }
}
