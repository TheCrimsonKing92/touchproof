using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CheckpointConflictEvidenceTests : IDisposable
{
    private readonly string _root = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public async Task RejectedLargeCheckpointKeepsBothSnapshotsInItsReferencedEvidenceFile()
    {
        var directory = Path.Combine(_root, ".orchestrator");
        var dbPath = Path.Combine(directory, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        var repository = new SqliteOrchestratorStateRepository(dbPath);
        var kernel = new AgentOrchestratorKernel();
        var objective = "original-objective " + new string('a', 1_100_000);
        var goal = kernel.CreateGoal(objective, [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        await repository.SaveAsync(kernel);
        var checkpoint = new CliOwnedGoalCheckpoint(repository, kernel);

        var storedObjective = "updated-objective " + new string('b', 1_100_000);
        await repository.TransactGoalStateAsync(goal.Id, (state, _) =>
        {
            var updated = state! with { Goal = state.Goal with { Objective = storedObjective } };
            return Task.FromResult<(bool, GoalStateSnapshot?, bool)>((true, updated, true));
        });
        kernel.CancelGoal(goal.Id, "Startup cleanup terminalized the stale snapshot.");
        CliPersistentStateRunner.PersistSweepChanges(kernel, checkpoint, directory);

        var item = Assert.Single(await CollaborationItemStore.ForDirectory(directory).ListAsync(goal.Id.Value));
        Assert.Equal($"startup-checkpoint-conflict:{goal.Id.Value}", item.CorrelationKey);
        Assert.InRange(Encoding.UTF8.GetByteCount(item.Body), 1, 4095);
        Assert.Contains(goal.Id.Value, item.Body);
        Assert.Contains("rejected stale tick snapshot", item.Body);
        Assert.DoesNotContain("original-objective", item.Body);
        Assert.DoesNotContain("updated-objective", item.Body);
        Assert.DoesNotContain("\"Tasks\"", item.Body);
        var pointer = Assert.Single(item.Body.Split('\n').Where(line => line.StartsWith("evidence=", StringComparison.Ordinal)))["evidence=".Length..];
        Assert.StartsWith(".orchestrator/operator-evidence/checkpoint-conflicts/", pointer);
        var file = Path.Combine(_root, pointer);
        Assert.True(File.Exists(file), pointer);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(file)!));

        using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
        var record = evidence.RootElement;
        Assert.Equal(1, record.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(goal.Id.Value, record.GetProperty("goalId").GetString());
        Assert.Equal(objective, record.GetProperty("submitted").GetProperty("Goal").GetProperty("Objective").GetString());
        Assert.Equal(storedObjective, record.GetProperty("stored").GetProperty("Goal").GetProperty("Objective").GetString());
        Assert.Equal(GoalStatus.Cancelled, record.GetProperty("submitted").GetProperty("Goal").GetProperty("Status").Deserialize<GoalStatus>());
        Assert.Equal(GoalStatus.Active, record.GetProperty("stored").GetProperty("Goal").GetProperty("Status").Deserialize<GoalStatus>());
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
