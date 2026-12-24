using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairCheckoutLayout
{
    public const int MaxFullPathLength = 259;
    internal const string LocalPurpose = "solo-repair-worktrees";
    internal const string RemotePrefix = "solo-repair-";

    internal static string ShortKey(string statePath, string key) =>
        SoloBaselineRepairStore.Key(statePath, key)[..8];

    internal static string LocalPath(string purposeDirectory, string statePath, string key) =>
        Path.Combine(purposeDirectory, ShortKey(statePath, key));

    internal static string RemotePath(string hostStateRoot, string statePath, string key) =>
        Path.Combine(hostStateRoot, GoalWorktrees.DirectoryName, RemotePrefix + ShortKey(statePath, key));
}
