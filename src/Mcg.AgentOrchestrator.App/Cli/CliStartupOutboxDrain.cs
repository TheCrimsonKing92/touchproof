using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed class CliStartupOutboxDrain
{
    private readonly ITransactionalOrchestratorStateRepository _repository;
    private readonly OrchestratorWorkspace _workspace;
    private readonly bool _deferUntilAfterCreation;

    internal CliStartupOutboxDrain(
        IReadOnlyList<string> args, ITransactionalOrchestratorStateRepository repository, OrchestratorWorkspace workspace)
    {
        _repository = repository;
        _workspace = workspace;
        _deferUntilAfterCreation = EpicAtCreation.IsCreationCommand(args);
        if (!_deferUntilAfterCreation && !CliShadowStartCommand.IsNoDispatch(args))
            Drain();
    }

    internal bool AfterCreation(bool changed)
    {
        if (_deferUntilAfterCreation)
            Drain();
        return changed;
    }

    private void Drain()
    {
        CliPersistentStateRunner.DrainAcceptanceRetryAuditOutbox(_repository, _workspace);
        CliPersistentStateRunner.DrainGoalLifecycleEventOutbox(_repository, _workspace);
    }
}
