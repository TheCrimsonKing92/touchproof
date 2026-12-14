using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairOperatorResolutionCarryForward
{
    internal enum Decision { NotApplicable, Decline, Recheck, Carry }

    internal static bool IsMainMove(SoloRepairFinding finding, string? candidate, string? main) =>
        FindMove(finding, candidate, main) == Decision.Recheck;

    internal static Decision Decide(SoloRepairFinding finding, string candidate, string main,
        IReadOnlyDictionary<string, IReadOnlyList<string>> testSources, IReadOnlyList<string>? changedPaths)
    {
        var move = FindMove(finding, candidate, main);
        if (move != Decision.Recheck) return move;
        if (changedPaths is null) return Decision.Recheck;

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity);
        var separator = selector.LastIndexOf('.');
        if (separator <= 0 || !testSources.TryGetValue(selector[..separator], out var files) ||
            files.Count == 0 || files.Any(string.IsNullOrWhiteSpace))
            return Decision.Recheck;

        var changed = changedPaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Any(path => changed.Contains(NormalizePath(path))) ? Decision.Recheck : Decision.Carry;
    }

    private static Decision FindMove(SoloRepairFinding finding, string? candidate, string? main)
    {
        if (finding is not { OperatorAttributionPair: { } source, Reason: null } || candidate is null || main is null)
            return Decision.NotApplicable;
        if (source.Candidate != candidate) return Decision.Decline;
        return source.Main == main ? Decision.NotApplicable : Decision.Recheck;
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
