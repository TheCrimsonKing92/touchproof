using System.Globalization;
using System.Text;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: private SQLite stores and AsyncLocal console capture.
public sealed class CliAttentionShowTextGoalScopedReadTests : CliTaskQueryTestSupport
{
    private const string Target = "abcdef01aaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Parked = "fffffffeaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string TargetVariant = Target[..8].ToUpperInvariant() + Target[8..];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedShowReadsOnlyMatchedGoalAndMatchesWriter(bool explicitGoal)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var statePath = Path.Combine(root, "injected-state.db");
            StateDbMigrations.EnsureUpToDate(statePath);
            var repository = new SqliteOrchestratorStateRepository(statePath);
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var kernel = new AgentOrchestratorKernel(new FutureClock());
            var agents = AgentCatalog.Default().Agents;
            foreach (var id in new[] { Target, Parked }.Concat(
                Enumerable.Range(1, 62).Select(index => $"{index:x8}bbbbbbbbbbbbbbbbbbbbbbbb")))
            {
                var goal = kernel.CreateGoal(new GoalId(id), $"Goal {id[..8]}");
                kernel.ActivateGoal(goal.Id, agents);
                if (id != Target)
                    await store.RaiseAsync(CollaborationItemType.Decision, id, "Unrelated decision", "Unrelated body",
                        cancellationToken: cancellation);
            }
            kernel.ParkGoal(new GoalId(Parked), "Parked with an open decision");
            kernel.RequestHumanInput(new GoalId(Target), null, "Can we proceed?", kind: HumanWaitKind.Other);
            await repository.SaveAsync(kernel, cancellation);

            var raised = await store.RaiseAsync(CollaborationItemType.Decision, Target, "Raised decision", "",
                "raised-decision", cancellation);
            var delivered = await store.RaiseAsync(CollaborationItemType.Decision, TargetVariant, "Delivered decision", "",
                "delivered-decision", cancellation);
            Assert.True(await store.TryMarkDeliveredAsync(delivered.CorrelationKey!, cancellation));
            var variant = await store.RaiseAsync(CollaborationItemType.Decision, TargetVariant, "Case-variant decision", "",
                cancellationToken: cancellation);
            await SetSameRaisedTime(workspace, raised.Id, delivered.Id, variant.Id, cancellation);
            var resolved = await store.RaiseAsync(CollaborationItemType.Clarification, TargetVariant, "Old clarification",
                "Already answered", $"spec-clarification:{Target}:previous:read-contract", cancellation);
            Assert.True(await store.TryResolveByIdAsync(resolved.Id, "Answered", cancellation));
            await store.RaiseAsync(CollaborationItemType.Clarification, Target, "Current clarification",
                "Question body", $"spec-clarification:{Target}:read-contract", cancellation);
            await store.RaiseAsync(CollaborationItemType.Verify, Target, "Verify result", "Result body",
                cancellationToken: cancellation);
            await store.RaiseAsync(CollaborationItemType.Notice, Target, "Notice excluded from attention", "",
                cancellationToken: cancellation);

            string[] args = explicitGoal ? ["attention", "show", "--goal", "ABCDEF01"] : ["attention", "show", "ABCDEF01"];
            var fullKernel = await repository.LoadAsync(cancellation);
            Assert.Equal(64, fullKernel.Goals.Count);
            var expected = WriterOutput(args, fullKernel, workspace);
            Assert.Contains("Can we proceed?", expected);
            Assert.Contains("Case-variant decision", expected);
            Assert.Contains($"[spec-clarification:{Target}:read-contract] Current clarification", expected);
            Assert.Contains("Verify result", expected);
            Assert.DoesNotContain("Notice excluded from attention", expected);

            Assert.False(File.Exists(workspace.SqliteStatePath));
            var reads = new List<GoalSnapshotReadObservation>();
            var queries = SqliteOrchestratorStateRepository.OpenReadOnly(statePath, reads.Add);
            var countedStore = new CliAttentionShowJsonGoalScopedReadTests.CountingStore(store);
            using var invocation = CliInvocationPhases.Begin(() => 0UL);
            var actual = ReadAttention(args, queries, workspace, countedStore);

            Assert.Equal(Target, Assert.Single(reads, read => read.Operation == "requested").GoalId);
            Assert.Equal(Target, Assert.Single(reads, read => read.Operation == "hot-attempt").GoalId);
            Assert.DoesNotContain(reads, read => read.Operation == "metadata" ||
                read.Operation.StartsWith("attention-", StringComparison.Ordinal));
            Assert.Equal(new[] { "goal-prefix-resolution", "gate-obligation-goal-ids", "goal-load", "collaboration-goal-items" },
                invocation.Snapshot().Select(phase => phase.Name));
            Assert.Equal(0, countedStore.WholeStoreReads);
            Assert.Equal(0, countedStore.QueueReads);
            Assert.Equal(new[] { TargetVariant, Target }, countedStore.GoalReads.Order(StringComparer.Ordinal));
            Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ScopedShowUsesSuppliedQueriesWithDifferentWorkspaceState()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var workspaceKernel = new AgentOrchestratorKernel();
            workspaceKernel.CreateGoal(new GoalId(Parked), "Workspace goal");
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(workspaceKernel, cancellation);

            var kernel = new AgentOrchestratorKernel();
            kernel.CreateGoal(new GoalId(Target), "Supplied goal");
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            await store.RaiseAsync(CollaborationItemType.Decision, Target, "Supplied decision", "",
                cancellationToken: cancellation);

            string[] args = ["attention", "show", "ABCDEF01"];
            var queries = new ProbeStateRepository(kernel) { ThrowOnOutbox = true };
            var output = ReadAttention(args, queries, workspace, store);

            Assert.Equal(Target, Assert.Single(queries.LoadedGoalIds));
            Assert.Contains("Supplied decision", output);
            Assert.Equal(WriterOutput(args, kernel, workspace), output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static string ReadAttention(string[] args, IOrchestratorStateQueries queries,
        OrchestratorWorkspace workspace, ICollaborationItemStore? store = null)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        return CaptureConsole(() => Assert.True(CliAttentionQueryCommand.TryExecute(args, queries, workspace,
            new InMemoryModelProviderRegistry([]), ref agents, ref profiles, ref currentGoal, store)));
    }

    private static string WriterOutput(string[] args, AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        return CaptureConsole(() => Assert.False(CliCommandDispatcher.ExecuteCommand(args, kernel, workspace,
            ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref currentGoal)));
    }

    private static async Task SetSameRaisedTime(OrchestratorWorkspace workspace, string firstId, string secondId, string thirdId,
        CancellationToken cancellation)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellation);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE collaboration_items SET raised_at = $at WHERE id IN ($first, $second, $third)";
        command.Parameters.AddWithValue("$at", DateTimeOffset.UnixEpoch.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$first", firstId);
        command.Parameters.AddWithValue("$second", secondId);
        command.Parameters.AddWithValue("$third", thirdId);
        Assert.Equal(3, await command.ExecuteNonQueryAsync(cancellation));
    }

    private sealed class FutureClock : IClock
    {
        public DateTimeOffset UtcNow => new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
