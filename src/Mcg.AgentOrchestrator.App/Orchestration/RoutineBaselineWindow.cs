using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RoutineBaselineWindow
{
    internal static EpicOutcomeDefinition Fill(EpicOutcomeDefinition definition, string orchestratorDirectory,
        string? repositoryDirectory, DateTimeOffset instant, Action<string> warn)
    {
        // All windows share the same newest readable gates. Read summaries only as far as needed.
        var gates = new List<RoutineGateLaunchWindow.RoutineGate>();
        using var history = ReadHistory(orchestratorDirectory, repositoryDirectory, instant).GetEnumerator();
        string? failure = null;
        var requirements = definition.Requirements.ToArray();
        for (var i = 0; i < requirements.Length; i++)
        {
            var requirement = requirements[i];
            if (requirement.GateEvidence is not { MetricName: EpicOutcomeContract.RoutineGateGitLaunchesMetric,
                Baseline: null, WindowSize: int size } gate) continue;

            try
            {
                while (gates.Count < size && history.MoveNext())
                    gates.Add(history.Current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failure = ex.Message.ReplaceLineEndings(" ");
            }
            if (gates.Count < size)
            {
                warn($"WARNING: outcome-baseline-unavailable requirement={requirement.Id} readable={gates.Count} window={size} {failure}".TrimEnd());
                continue;
            }

            var window = gates.Take(size).Reverse().ToArray();
            var median = RoutineGateLaunchWindow.Median(window.Select(item => item.Launches.Git!.Value).Order().ToArray());
            var baseline = new EpicOutcomeBaseline(median!.Value, size, window[0].StartedAt, window[^1].StartedAt,
                window.Select(item => item.Identity).ToArray(), instant);
            requirements[i] = requirement with { GateEvidence = gate with { Baseline = baseline } };
        }
        return definition with { Requirements = requirements };
    }

    private static IEnumerable<RoutineGateLaunchWindow.RoutineGate> ReadHistory(string orchestratorDirectory,
        string? repositoryDirectory, DateTimeOffset instant)
    {
        var roots = GateLaunchSummaryTotals.SummaryRoots(orchestratorDirectory, repositoryDirectory);
        var candidates = RoutineGateLaunchWindow.ReadCandidates(orchestratorDirectory, roots, null, (_, _) => { })
            .Where(candidate => candidate.StartedAt < instant)
            .OrderByDescending(candidate => candidate.StartedAt)
            .ThenByDescending(candidate => candidate.Identity, StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            var gate = RoutineGateLaunchWindow.ReadGate(candidate, (_, _) => { });
            if (gate.Launches.Git.HasValue) yield return gate;
        }
    }
}
