using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Uncertain refs yield null unless the caller supplies a fallback. Never launch Git.
internal static class OwnerConsoleCandidateRevision
{
    internal static string? Read(string directory, GoalId goal,
        Func<string, string, string?>? fallback = null)
    {
        var reference = $"refs/heads/{GoalWorktrees.BranchName(goal)}";
        if (GitRefFileResolver.TryResolve(directory, reference, out var revision)) return revision;
        return fallback?.Invoke(directory, reference);
    }
}
