using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using static RemoteLaneCostTestFixture;

public sealed class RemoteLaneMemoryAdmissionTests
{
    private const string ExecutorId = "executor";
    private const int BytesPerMb = 1_048_576;

    [Fact]
    public async Task BudgetRefusesThirdLaneWithExecutorBusyUntilPeerReleases()
    {
        using var fixture = new Fixture();
        SeedThreeLanes(fixture);

        Assert.NotNull(await fixture.Claim("Balanced 1"));
        Assert.NotNull(await fixture.Claim("Balanced 2"));
        Assert.Null(await fixture.Claim("Balanced 3"));

        var refusal = Assert.Single(RemoteExecutorHealthLedger.ReadAll(fixture.Ledger), row => row.GateAttemptId == "attempt");
        Assert.Equal(RemoteLaneOutcomeCode.ExecutorBusy, refusal.Outcome);
        Assert.Equal(Lane("Balanced 3").Name, refusal.Lane);
        Assert.Equal(ExecutorId, refusal.ExecutorId);
        Assert.Null(refusal.FaultOwner);
        var admission = Assert.IsType<RemoteLaneAdmissionRecord>(refusal.Admission);
        Assert.Equal(8000d, admission.ReservedMemoryMb);
        Assert.Equal(9000, admission.MemoryBudgetMb);
        Assert.Equal(2000d, admission.MemoryEstimateMb);

        fixture.Coordinator.Release(ExecutorId, Lane("Balanced 2").Name);
        Assert.NotNull(await fixture.Claim("Balanced 3"));
    }

    [Fact]
    public async Task GateCountsFocusedEvidenceMemoryUntilItsSlotReleases()
    {
        using var fixture = new Fixture(slots: 2);
        using var focused = fixture.CreateCoordinator("focused", RemoteExecutorClaimClass.FocusedEvidence);
        fixture.Append(Peak("Balanced 1", 5000));

        Assert.NotNull(focused.TryClaimIdleExecutor());
        Assert.Null(await fixture.Claim("Balanced 1"));

        var refusal = Assert.Single(RemoteExecutorHealthLedger.ReadAll(fixture.Ledger), row => row.GateAttemptId == "attempt");
        Assert.Equal(RemoteLaneOutcomeCode.ExecutorBusy, refusal.Outcome);
        var admission = Assert.IsType<RemoteLaneAdmissionRecord>(refusal.Admission);
        Assert.Equal(5000d, admission.ReservedMemoryMb);
        Assert.Equal(9000, admission.MemoryBudgetMb);

        focused.Release(ExecutorId);
        Assert.NotNull(await fixture.Claim("Balanced 1"));
    }

    [Fact]
    public async Task LaneWithoutHistoryReservesExecutorBalancedP90()
    {
        using var fixture = new Fixture();
        // An unseen lane with no available history uses the whole budget until it releases.
        Assert.NotNull(await fixture.Claim("Balanced 8"));
        Assert.Null(await fixture.Claim("Balanced 9"));
        fixture.Coordinator.Release(ExecutorId, Lane("Balanced 8").Name);

        // Ten Balanced measurements on this executor. The ninth is a failed run one byte above 5000 MB.
        for (var index = 0; index < 8; index++)
            fixture.Append(Peak("Balanced 1", 4000));
        fixture.Append(Peak("Balanced 2", 5000, extraBytes: 1) with { Outcome = RemoteLaneOutcomeCode.RemoteRed });
        fixture.Append(Peak("Balanced 2", 8000));
        fixture.Append(Peak("Exclusive 1", 8999));
        fixture.Append(Peak("Balanced 7", 1000, executor: "other"));
        fixture.Append(Peak("Balanced 7", 0));
        File.AppendAllText(fixture.Ledger, "{malformed\n");

        var entry = Assert.IsType<RemoteLaneExecutorEntry>(await fixture.Claim("Balanced 7"));
        var outcome = await fixture.Run("Balanced 7", entry);
        Assert.NotNull(outcome.Accepted);
        var admission = Assert.IsType<RemoteLaneAdmissionRecord>(outcome.Admission);
        Assert.Equal(5001d, admission.MemoryEstimateMb);
        Assert.Equal(10, admission.MemorySamples);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "memoryBudgetMb": null""")]
    public async Task MissingMemoryBudgetAdmitsThirdLaneAsToday(string budgetProperty)
    {
        using var fixture = new Fixture(budgetProperty);
        SeedThreeLanes(fixture);

        Assert.NotNull(await fixture.Claim("Balanced 1"));
        Assert.NotNull(await fixture.Claim("Balanced 2"));
        var entry = Assert.IsType<RemoteLaneExecutorEntry>(await fixture.Claim("Balanced 3"));
        var outcome = await fixture.Run("Balanced 3", entry);
        Assert.NotNull(outcome.Accepted);
        var admission = Assert.IsType<RemoteLaneAdmissionRecord>(outcome.Admission);
        Assert.Null(admission.MemoryEstimateMb);
        Assert.Null(admission.MemorySamples);
        using var json = JsonDocument.Parse(File.ReadLines(fixture.Ledger).Last());
        var recorded = json.RootElement.GetProperty("admission");
        Assert.Equal(JsonValueKind.Null, recorded.GetProperty("reserved_memory_mb").ValueKind);
        Assert.Equal(JsonValueKind.Null, recorded.GetProperty("memory_budget_mb").ValueKind);
    }

    [Fact]
    public async Task AdmissionRecordCarriesReservedMemoryAndBudget()
    {
        using var fixture = new Fixture();
        fixture.Append(Peak("Balanced 1", 4000));
        fixture.Append(Peak("Balanced 2", 5000));
        Assert.NotNull(await fixture.Claim("Balanced 1"));
        // The next admission uses fresh history. Balanced 1 keeps its original 4000 MB reservation.
        fixture.Append(Peak("Balanced 1", 6000));

        var entry = Assert.IsType<RemoteLaneExecutorEntry>(await fixture.Claim("Balanced 2"));
        var outcome = await fixture.Run("Balanced 2", entry);
        Assert.NotNull(outcome.Accepted);
        using var json = JsonDocument.Parse(File.ReadLines(fixture.Ledger).Last());
        var recorded = json.RootElement.GetProperty("admission");
        Assert.Equal(4000, recorded.GetProperty("reserved_memory_mb").GetInt32());
        Assert.Equal(9000, recorded.GetProperty("memory_budget_mb").GetInt32());

        // Balanced 1 can use the refreshed 6000 MB estimate once its original reservation releases.
        fixture.Coordinator.Release(ExecutorId, Lane("Balanced 1").Name);
        entry = Assert.IsType<RemoteLaneExecutorEntry>(await fixture.Claim("Balanced 1"));
        outcome = await fixture.Run("Balanced 1", entry);
        Assert.NotNull(outcome.Accepted);
        Assert.Equal(6000d, Assert.IsType<RemoteLaneAdmissionRecord>(outcome.Admission).MemoryEstimateMb);
    }

    private static void SeedThreeLanes(Fixture fixture)
    {
        fixture.Append(Peak("Balanced 1", 4000));
        fixture.Append(Peak("Balanced 2", 4000));
        fixture.Append(Peak("Balanced 3", 2000));
    }

    private static RemoteExecutorHealthRecord Peak(string lane, int mb, int extraBytes = 0, string executor = ExecutorId)
        => Sample(lane, executor: executor) with { RemoteTestHostPeakWorkingSetBytes = (long)mb * BytesPerMb + extraBytes };

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "remote-memory-" + Guid.NewGuid().ToString("N"));
        private readonly RemoteLaneExecutorConfiguration _configuration;
        private readonly ManualRemoteLaneClock _clock = new();
        private readonly FakeRemoteLaneExecutor _executor;
        internal string Ledger => RemoteExecutorHealthLedger.ResolveStorePath(_root);
        internal RemoteLaneCoordinator Coordinator { get; }

        internal Fixture(string budgetProperty = """, "memoryBudgetMb": 9000""", int slots = 3)
        {
            Directory.CreateDirectory(_root);
            var configPath = Path.Combine(_root, "executors.json");
            File.WriteAllText(configPath,
                $$"""{"executors":[{"id":"executor","slots":{{slots}}{{budgetProperty}} }],"lanes":["*"]}""");
            _configuration = RemoteLaneExecutorConfiguration.Load(configPath);
            Assert.True(_configuration.Enabled, _configuration.DisabledReason);
            var trx = Path.Combine(_root, "remote.trx");
            File.WriteAllText(trx, """
                <TestRun><Times start="2026-10-30T00:00:00Z" finish="2026-10-30T00:01:40Z" />
                <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>
                """);
            _executor = new FakeRemoteLaneExecutor
            {
                Submit = (request, _) =>
                {
                    var handle = new FakeRemoteLaneExecutor.Handle(_clock.GetUtcNow());
                    handle.Publish(new(request.ExecutorId, request.Lane, request.FilterHash, request.VerifyingCommitSha,
                        request.CandidateTreeSha, request.MainSha, request.ManifestIdentity, 0, [trx]));
                    return Task.FromResult(new RemoteLaneSubmission(handle));
                }
            };
            Coordinator = CreateCoordinator("attempt", RemoteExecutorClaimClass.Gate);
        }

        internal RemoteLaneCoordinator CreateCoordinator(string attempt, RemoteExecutorClaimClass claimClass) => new(_configuration,
            new RemoteLaneCandidateIdentity(attempt, "goal", "commit", "tree", "main", "manifest"),
            _root, Path.Combine(_root, "artifacts", attempt), _executor, _clock, TimeSpan.FromMilliseconds(1), null, claimClass: claimClass);

        internal void Append(RemoteExecutorHealthRecord sample) => RemoteExecutorHealthLedger.Append(Ledger, sample);

        internal Task<RemoteLaneExecutorEntry?> Claim(string lane) => Coordinator.ClaimForGateAsync(Lane(lane), default);

        internal Task<RemoteLaneOutcome> Run(string lane, RemoteLaneExecutorEntry entry) => Coordinator.RunRemoteAsync(
            Lane(lane), entry, TimeSpan.FromSeconds(2400), TimeSpan.FromSeconds(1200), default);

        public void Dispose()
        {
            Coordinator.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
