using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliPersistentStateRunner
{
    internal static bool IsIntentOnlyAttentionCommand(IReadOnlyList<string> args) =>
        args.Count >= 2 &&
        args[0].Equals("attention", StringComparison.OrdinalIgnoreCase) &&
        (args[1].Equals("answer", StringComparison.OrdinalIgnoreCase) ||
         args[1].Equals("dismiss", StringComparison.OrdinalIgnoreCase));

    private static bool ExecuteIntentOnlyAttentionCommand(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal) =>
        IntentOnlyAttentionRoute.Execute(args, stateRepository, workspace, ref agents, providers,
            ref workerProfiles, ref currentGoal, ResolveCurrentGoal,
            () => stateRepository.LoadAsync().GetAwaiter().GetResult());
}
