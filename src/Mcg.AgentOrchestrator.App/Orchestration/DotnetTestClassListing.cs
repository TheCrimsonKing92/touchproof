using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class DotnetTestClassListing
{
    internal static IReadOnlyList<string>? Read(Goal _, TaskSpec task)
    {
        if (task.LastDispatch is not { } dispatch || !Directory.Exists(dispatch.WorkingDirectory)) return null;
        try
        {
            var inventory = GateObligationSelectorPreAdmissionClassifier.ReadDeclaredInventory(dispatch.WorkingDirectory);
            return inventory.Count == 0 ? null : inventory.Select(item => item.FullName).ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
