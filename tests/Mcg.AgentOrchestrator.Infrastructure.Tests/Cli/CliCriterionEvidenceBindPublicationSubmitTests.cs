using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each case owns its SQLite databases and captures console output locally.
public sealed class CliCriterionEvidenceBindPublicationSubmitTests : CliTaskQueryTestSupport
{
    private const string Verb = "criterion-evidence-bind-publication";
    private const string ObligationId = "criterion-v1-0";
    private const string Reason = "Observe the landed service";
    private const string Key = "bind-landed-service";

    [Fact]
    public async Task Submit_ValidCommand_PersistsTargetReasonAndKey()
    {
        using var fixture = new Fixture();
        await fixture.SaveGoal();

        CaptureConsole(() => fixture.Submit([Reason]));

        var intent = Assert.Single(await fixture.Store.ListForGoalAsync(fixture.GoalId.Value));
        Assert.Equal(Verb, intent.Verb);
        Assert.Equal(fixture.GoalId.Value, intent.GoalId);
        Assert.Equal(Key, intent.IdempotencyKey);
        Assert.Equal(new CriterionEvidenceBindPublicationOperatorIntentPayload(ObligationId, Reason),
            JsonSerializer.Deserialize<CriterionEvidenceBindPublicationOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Submit_MissingOrBlankReason_ShowsUsageAndDoesNotEnqueue(string? reason)
    {
        using var fixture = new Fixture();
        await fixture.SaveGoal();

        var error = Assert.Throws<ArgumentException>(() => fixture.Submit(reason is null ? [] : [reason]));

        Assert.Equal(CliCommandHelp.CriterionEvidenceBindPublicationUsage, error.Message);
        Assert.Empty(await fixture.Store.ListForGoalAsync(fixture.GoalId.Value));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bind-publication-cli-").FullName;
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly SqliteOrchestratorStateRepository _repository;

        public Fixture()
        {
            _workspace = OrchestratorWorkspace.ForDirectory(_root);
            StateDbMigrations.EnsureUpToDate(_workspace.SqliteStatePath);
            _repository = new SqliteOrchestratorStateRepository(_workspace.SqliteStatePath);
            Store = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            GoalId = _kernel.CreateGoal("Observe the landed service").Id;
        }

        public GoalId GoalId { get; }
        public SqliteOperatorIntentStore Store { get; }

        public Task SaveGoal() => _repository.SaveAsync(_kernel);

        public void Submit(string[] reason)
        {
            var args = CliArgumentParser.NormalizeArgs([Verb, "--goal", GoalId.Value[..8], ObligationId, .. reason,
                "--idempotency-key", Key, "--operator-actor", "tester@example"]);
            CliCommandHelp.ThrowIfInvalidFlags(args);
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var workerProfiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            Assert.False(CliPersistentStateRunner.ExecuteCommand(args, _repository, _workspace,
                ref agents, new InMemoryModelProviderRegistry([]), ref workerProfiles, ref currentGoal));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
