using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliDriverSessionLabelDefault
{
    internal static string? Find(OrchestratorWorkspace workspace, DateTimeOffset at)
    {
        try
        {
            var store = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
            string? label = null;
            foreach (var association in store.ListAssociations().Values)
            {
                if (at < association.Interval.From || at >= association.Interval.To)
                    continue;

                if (label is not null && !StringComparer.Ordinal.Equals(label, association.DriverSessionId))
                    return null;

                label = association.DriverSessionId;
            }

            return label;
        }
        catch (Exception)
        {
            // A failed read cannot establish that exactly one label matches.
            return null;
        }
    }
}
