using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class WorkerBuildBudgetSizing
{
    internal const double HeadroomFactor = 1.5;
    internal static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(60);

    internal sealed record Result(TimeSpan Budget, string Derivation, int RowsUsed,
        IReadOnlyList<(string Project, double MeanMilliseconds, bool Observed)> Estimates);

    internal static Result Override(TimeSpan budget) =>
        new(budget, $"applied={budget:c} branch=override (explicit constructor override)", 0, []);

    internal static Result Size(IReadOnlyList<string> requiredProjects, IEnumerable<string> ledgerLines,
        TimeSpan floor, TimeSpan ceiling)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(floor, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, floor);

        var projectMeans = requiredProjects.Select(NormalizeProject).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(project => project, _ => (double?)null, StringComparer.OrdinalIgnoreCase);
        var rowsUsed = 0;
        var largestMean = 0d;
        foreach (var line in ledgerLines)
        {
            if (!BuildReceipt.TryParse(line, out var row) || row is not
                { Origin: "worker-check", Cache: not "hit", Projects.Length: > 0 }) continue;

            rowsUsed++;
            var mean = row.WallMs / row.Projects.Length;
            largestMean = Math.Max(largestMean, mean);
            foreach (var path in row.Projects)
            {
                var project = NormalizeProject(path);
                if (projectMeans.TryGetValue(project, out var previous) && (previous is null || mean > previous.Value))
                    projectMeans[project] = mean;
            }
        }

        if (projectMeans.Count == 0 || rowsUsed == 0)
        {
            var reason = projectMeans.Count == 0 ? "no required projects" : "no usable history";
            return new(floor, FormattableString.Invariant(
                $"projects={projectMeans.Count} rows={rowsUsed} estimates=[] sum=0ms factor={HeadroomFactor} applied={floor:c} branch=floor ({reason})"), rowsUsed, []);
        }

        var estimates = projectMeans.Select(entry =>
            (Project: entry.Key, MeanMilliseconds: entry.Value ?? largestMean, Observed: entry.Value.HasValue)).ToArray();
        var sum = estimates.Sum(estimate => estimate.MeanMilliseconds);
        var sizedTicks = Math.Ceiling(sum * HeadroomFactor * TimeSpan.TicksPerMillisecond);
        // Clamp before converting to integral ticks, including oversized but valid wall times.
        var applied = sizedTicks <= floor.Ticks ? floor : sizedTicks >= ceiling.Ticks ? ceiling : TimeSpan.FromTicks((long)sizedTicks);
        var branch = applied == floor ? "floor" : applied == ceiling ? "ceiling" : "sized";
        var details = string.Join(", ", estimates.Select(estimate => FormattableString.Invariant(
            $"{estimate.Project.ReplaceLineEndings("\\n")}={estimate.MeanMilliseconds:R}ms{(estimate.Observed ? "" : " (unseen)")}")));
        var derivation = FormattableString.Invariant(
            $"projects={projectMeans.Count} rows={rowsUsed} estimates=[{details}] sum={sum:R}ms factor={HeadroomFactor} applied={applied:c} branch={branch}");
        return new(applied, derivation, rowsUsed, estimates);
    }

    private static string NormalizeProject(string project) => project.Replace('\\', '/');
}
