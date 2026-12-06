using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its temporary attempt store, process stubs, and diagnostic sink.
public sealed class AcceptanceCensusMissingHolderTests
{
    [Fact]
    public void ReconciledGateAttemptWithoutHolderFileReservesNoCapacity()
    {
        using var store = new AttemptStore();
        var attempt = store.WriteAttempt(reconciled: true);
        var originalMetadata = File.ReadAllText(attempt.MetadataPath);
        var binding = AcceptanceHolderBinding.For(attempt);
        Assert.False(File.Exists(binding.LeasePath));

        var census = ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]);

        Assert.Null(census.Failure);
        Assert.Empty(census.Attempts);
        Assert.Empty(census.StableSlotIndexes);
        Assert.False(store.Coordinator.ReservesCapacityReadOnly(attempt));
        Assert.False(store.Coordinator.OwnsWorkspaceReadOnly(attempt));

        var candidate = ConductorParallelAcceptanceCandidate.Create(store.Goal, attempt.SlotIndex, [],
            attempt.BranchHeadSha, attempt.MainHeadSha);
        var observation = store.Coordinator.ObserveExistingAttempt(attempt, candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, observation.Kind);
        Assert.Equal(attempt.AttemptId, observation.Attempt.AttemptId);
        Assert.Null(observation.Run);
        Assert.False(File.Exists(binding.LeasePath));
        Assert.False(File.Exists(binding.LeasePath + ".lock"));
        Assert.Equal(originalMetadata, File.ReadAllText(attempt.MetadataPath));
    }

    [Fact]
    public void ReconciledStaleAttemptWithoutHolderFileStillFencesLiveOwner()
    {
        using var store = new AttemptStore(ownerIsAlive: true);
        var attempt = store.WriteAttempt(reconciled: true) with
        {
            Outcome = ConductorParallelAcceptanceAttemptOutcome.StaleCandidate
        };
        store.PersistAttempt(attempt);
        Assert.False(File.Exists(AcceptanceHolderBinding.For(attempt).LeasePath));

        var census = ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]);

        Assert.Null(census.Failure);
        Assert.Empty(census.Attempts);
        Assert.True(store.Coordinator.TryGetLiveInvalidatedAttempt(store.Goal.Id.Value, out var liveAttempt));
        Assert.Equal(attempt.AttemptId, liveAttempt.AttemptId);
    }

    [Fact]
    public void UnreconciledAttemptWithoutHolderFileRetainsCapacity()
    {
        using var store = new AttemptStore();
        var attempt = store.WriteAttempt(reconciled: false);
        Assert.False(File.Exists(AcceptanceHolderBinding.For(attempt).LeasePath));

        var census = ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]);

        Assert.Null(census.Failure);
        Assert.Equal(attempt.AttemptId, Assert.Single(census.Attempts).AttemptId);
        Assert.Equal(attempt.SlotIndex, Assert.Single(census.StableSlotIndexes));
        Assert.True(store.Coordinator.ReservesCapacityReadOnly(attempt));
        Assert.True(store.Coordinator.OwnsWorkspaceReadOnly(attempt));
    }

    [Fact]
    public void UnreconciledOverdueCancellationWithoutHolderFileRetainsCapacity()
    {
        using var store = new AttemptStore();
        var attempt = store.WriteAttempt(reconciled: false) with
        {
            Kind = ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind,
            Outcome = ConductorParallelAcceptanceAttemptOutcome.Cancelled,
            Detail = FocusedEvidenceAttemptDeadline.OverdueDetailPrefix
        };
        store.PersistAttempt(attempt);

        var census = ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]);

        Assert.Null(census.Failure);
        Assert.Equal(attempt.AttemptId, Assert.Single(census.Attempts).AttemptId);
        Assert.False(File.Exists(attempt.ExitCodePath));
    }

    [Fact]
    public void CensusReadFailureLogsOneLiveAcceptanceCensusFailedLine()
    {
        using var store = new AttemptStore();
        store.WriteAttempt(reconciled: false, metadataFileName: "unexpected.attempt.json");
        var lines = new List<string>();
        var tick = new ConductorTickStepLedger(() => TimeSpan.Zero);
        store.Coordinator.ReportAdmissionCensusFailure =
            ConductorBatchLoop.CreateAdmissionCensusFailureReporter(() => tick, lines.Add);

        var census = ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]);

        var failure = Assert.IsType<InvalidDataException>(census.Failure);
        var line = Assert.Single(lines);
        Assert.StartsWith("LIVE_ACCEPTANCE_CENSUS_FAILED type=System.IO.InvalidDataException message=", line);
        Assert.Contains("is_not_canonical_for_attempt", line);
        Assert.Contains(ConductorBatchLoop.SanitizeReason(failure.Message), line);
        Assert.Empty(census.Attempts);

        var fallback = ConductorBatchLoop.DecideFallbackAcceptanceAdmission(
            store.Coordinator, [store.Goal], new([]), store.Goal.Id.Value, width: 1, tick: 1);
        Assert.False(fallback.IsAdmitted);
        Assert.Single(lines);

        tick = new ConductorTickStepLedger(() => TimeSpan.Zero);
        Assert.IsType<InvalidDataException>(
            ConductorBatchLoop.BuildActiveParallelAcceptanceReservations(store.Coordinator, [store.Goal]).Failure);
        Assert.Equal(new[] { line, line }, lines);
    }

    private sealed class AttemptStore : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("acceptance-census-").FullName;
        private readonly SpawnProcessIdentity _holder = new(222, DateTimeOffset.UnixEpoch, "dotnet.exe");

        internal AttemptStore(bool ownerIsAlive = false)
        {
            Coordinator = new(_root, "integration", isProcessAlive: pid => ownerIsAlive && pid == _holder.ProcessId,
                utcNow: () => DateTimeOffset.UnixEpoch,
                holderLease: new AcceptanceHolderLease(),
                generationIdentity: new SpawnProcessIdentity(111, DateTimeOffset.UnixEpoch, "conductor.exe"));
        }

        internal Goal Goal { get; } = new AgentOrchestratorKernel().CreateGoal("Acceptance census");
        internal ConductorParallelAcceptanceAttemptCoordinator Coordinator { get; }

        internal ConductorParallelAcceptanceAttempt WriteAttempt(bool reconciled, string metadataFileName = "attempt.attempt.json")
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, Goal.Id.Value)).FullName;
            var attempt = new ConductorParallelAcceptanceAttempt("attempt", Goal.Id.Value, Goal.Id.Value[..8], 0,
                "branch", "main", _holder.StartedAt, _holder.StartedAt, _holder.ProcessId,
                reconciled ? ConductorParallelAcceptanceAttemptOutcome.Passed : ConductorParallelAcceptanceAttemptOutcome.Running,
                Path.Combine(directory, "out"), Path.Combine(directory, "err"), Path.Combine(directory, "exit"),
                Path.Combine(directory, "heartbeat"), Path.Combine(directory, "result"), Path.Combine(directory, metadataFileName),
                ReconciledAt: reconciled ? _holder.StartedAt : null)
            {
                HolderContractVersion = 1,
                OwnerProcessStartedAt = _holder.StartedAt,
                OwnerExecutablePath = _holder.ImagePath
            };
            PersistAttempt(attempt);
            return attempt;
        }

        internal void PersistAttempt(ConductorParallelAcceptanceAttempt attempt) =>
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
