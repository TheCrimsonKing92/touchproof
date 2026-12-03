// Parallel-safe: no. The collection and private-byte measurements are process-wide.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(nameof(ConductorStartupMemoryReleaseTests))]
[LiveTreeStructural]
public sealed class ConductorStartupMemoryReleaseTests
{
    private const string ReceiptPrefix = "STARTUP_COMPLETE phase=startup-memory-release ";
    private const string WarningPrefix = "STARTUP_WARNING phase=startup-memory-release ";
    private const string TickLine = "LOOP_TICK fixture";

    [Fact]
    public void Release_UnreferencedLargeArray_PrivateBytesDoNotIncreaseAndReceiptIsExact()
    {
        var lines = new List<string>();
        AllocateAndTouchLargeArray();

        var result = ConductorStartupMemoryRelease.Release(lines.Add);

        var measurements = AssertReceipt(lines, result);
        Assert.True(measurements.PrivateBytesAfter <= measurements.PrivateBytesBefore,
            $"Private bytes increased from {measurements.PrivateBytesBefore} to {measurements.PrivateBytesAfter}.");
        if (!OperatingSystem.IsWindows())
            Assert.Equal(WarningPrefix + "step=trim-working-set error=unsupported", Assert.Single(Warnings(lines)));
    }

    [Fact]
    public void PreLoopStartup_SeveralGoals_KernelUnchangedAndReceiptBetweenSeedAndTick()
    {
        var baselineLines = new List<string>();
        var baseline = RunStartup(baselineLines.Add);
        Assert.Empty(Receipts(baselineLines));
        var lines = new List<string>();
        var kernel = RunStartup(lines.Add);
        var release = ConductorStartupMemoryRelease.Release(lines.Add);
        lines.Add(TickLine);

        var baselineGoals = DescribeGoals(baseline);
        Assert.Equal(new[] { ("goal-1", GoalStatus.Draft, 1), ("goal-2", GoalStatus.Parked, 2),
            ("goal-3", GoalStatus.Cancelled, 3) }, baselineGoals);
        Assert.Equal(baselineGoals, DescribeGoals(kernel));
        AssertReceipt(lines, release);
        var seed = Assert.Single(lines.Where(line =>
            line.StartsWith(ProviderHoldHistoryStartupSeed.CompletedLinePrefix, StringComparison.Ordinal)));
        var receipt = Assert.Single(Receipts(lines));
        Assert.True(lines.IndexOf(seed) < lines.IndexOf(receipt));
        Assert.True(lines.IndexOf(receipt) < lines.IndexOf(TickLine));
    }

    [Fact]
    public void ConductLoopSource_ReleaseFollowsStartupOnceBeforeFirstTick()
    {
        var source = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(),
            "src/Mcg.AgentOrchestrator.App/Cli/CliPersistentStateRunner.cs"));
        const string releaseCall = "ConductorStartupMemoryRelease.Release(Console.WriteLine)";
        const string sweepArgument = "RunStartupSweep);";

        var startup = source.IndexOf("var kernel = RunConductPreLoopStartup(", StringComparison.Ordinal);
        Assert.True(startup >= 0, "Conduct startup call is missing.");
        var sweepEnd = source.IndexOf(sweepArgument, startup, StringComparison.Ordinal);
        Assert.True(sweepEnd > startup, "Conduct startup sweep callback is missing.");
        var release = source.IndexOf(releaseCall, StringComparison.Ordinal);
        Assert.True(release >= sweepEnd + sweepArgument.Length, "Memory release must follow conduct startup.");
        Assert.Equal("_ =", source[(sweepEnd + sweepArgument.Length)..release].Trim());
        Assert.Equal(release, source.LastIndexOf(releaseCall, StringComparison.Ordinal));
        var setup = source.IndexOf("var loopCurrentGoal = ResolveCurrentGoal(", startup, StringComparison.Ordinal);
        var dispatch = source.IndexOf("CliCommandDispatcher.ExecuteCommand(", startup, StringComparison.Ordinal);
        Assert.True(release < setup && setup < dispatch, "Memory release must precede loop setup and tick dispatch.");
        Assert.Contains("ProviderHoldHistoryStartupSeed.ApplyRequired(startupKernel, stateRepository, Console.WriteLine, heartbeat)",
            source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Release_SamplingThrows_WarnsWithoutReceiptAndStartupReachesTick(int failingSample)
    {
        var lines = new List<string>();
        var samples = 0;
        _ = RunStartup(lines.Add);
        var result = ConductorStartupMemoryRelease.Release(lines.Add,
            readPrivateBytes: () => ++samples == failingSample ? throw new IOException("sample failed") : 123,
            trimWorkingSet: () => null);
        lines.Add(TickLine);

        Assert.Null(result);
        Assert.Equal(failingSample, samples);
        Assert.Empty(Receipts(lines));
        var warning = Assert.Single(Warnings(lines));
        Assert.Equal(WarningPrefix + "step=sample-private-bytes exception=IOException", warning);
        Assert.Equal(warning, lines[^2]);
        Assert.Equal(TickLine, lines[^1]);
    }

    [Fact]
    public void Release_TrimFails_EmitsExactReceiptAndOneWarning()
    {
        var lines = new List<string>();
        var samples = new Queue<long>([123, 45]);
        var result = ConductorStartupMemoryRelease.Release(lines.Add, samples.Dequeue, () => "win32_error=5");

        Assert.Empty(samples);
        Assert.Equal((123L, 45L), AssertReceipt(lines, result));
        Assert.Equal(WarningPrefix + "step=trim-working-set win32_error=5", Assert.Single(Warnings(lines)));
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public void Release_AnyOs_RunsBlockingCompactingFullCollection()
    {
        var lines = new List<string>();
        var priorIndex = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;

        var result = ConductorStartupMemoryRelease.Release(lines.Add, readPrivateBytes: () => 123);

        var collection = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        Assert.True(collection.Index > priorIndex, "A blocking full collection must run during release.");
        Assert.Equal(GC.MaxGeneration, collection.Generation);
        Assert.True(collection.Compacted);
        AssertReceipt(lines, result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndTouchLargeArray()
    {
        var bytes = new byte[256 * 1024 * 1024];
        for (var offset = 0; offset < bytes.Length; offset += 4096)
            bytes[offset] = 1;
        GC.KeepAlive(bytes);
    }

    private static string[] Receipts(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith(ReceiptPrefix, StringComparison.Ordinal)).ToArray();

    private static string[] Warnings(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith(WarningPrefix, StringComparison.Ordinal)).ToArray();

    private static (long PrivateBytesBefore, long PrivateBytesAfter) AssertReceipt(IEnumerable<string> lines,
        (long PrivateBytesBefore, long PrivateBytesAfter)? result)
    {
        var receipt = Assert.Single(Receipts(lines));
        var match = Regex.Match(receipt,
            @"\ASTARTUP_COMPLETE phase=startup-memory-release private_bytes_before=([0-9]+) private_bytes_after=([0-9]+) elapsed_ms=([0-9]+)\z");
        Assert.True(match.Success, $"Unexpected receipt: {receipt}");
        var before = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var after = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var elapsed = long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        Assert.True(elapsed >= 0);
        Assert.True(result.HasValue);
        Assert.Equal((before, after), result.Value);
        return result.Value;
    }

    private static AgentOrchestratorKernel RunStartup(Action<string> emit)
    {
        var kernel = new AgentOrchestratorKernel();
        for (var count = 1; count <= 3; count++)
        {
            var tasks = Enumerable.Range(1, count).Select(index =>
                new TaskSpec(new TaskId($"task-{count}-{index}"), $"Fixture task {index}", AgentRole.Tester)).ToArray();
            kernel.CreateGoal(new GoalId($"goal-{count}"), $"Fixture goal {count}", tasks);
        }
        kernel.ParkGoal(new GoalId("goal-2"), "Parked fixture.");
        kernel.CancelGoal(new GoalId("goal-3"), "Cancelled fixture.");

        var progressGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeat = new ConductorStartupHeartbeat(emit, () => DateTimeOffset.UnixEpoch,
            (_, token) => progressGate.Task.WaitAsync(token));
        return CliPersistentStateRunner.RunConductPreLoopStartup(
            () => true, () => kernel, _ => "LOOP_READY fixture", emit,
            state => ProviderHoldHistoryStartupSeed.ApplyRequired(state, new EmptyHistoryRepository(), emit, heartbeat));
    }

    private static (string Id, GoalStatus Status, int TaskCount)[] DescribeGoals(AgentOrchestratorKernel kernel) =>
        kernel.Goals.OrderBy(goal => goal.Id.Value, StringComparer.Ordinal)
            .Select(goal => (goal.Id.Value, goal.Status, goal.Tasks.Count)).ToArray();

    [CollectionDefinition(nameof(ConductorStartupMemoryReleaseTests), DisableParallelization = true)]
    [ProcessLocalTestCollection("Private-byte measurements and forced collections are scoped to this test process.")]
    public sealed class ProcessMemoryCollection;

    private sealed class EmptyHistoryRepository : IOrchestratorStateRepository
    {
        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModelFitHistoryRow>>([]);

        public Task<IReadOnlyList<ProviderUsageGoalEvidence>?> ReadProviderHoldSeedEvidenceAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ProviderUsageGoalEvidence>?>([]);

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) => Task.FromResult(new AgentOrchestratorKernel());

        public Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
