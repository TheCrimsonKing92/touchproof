using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairAdmissionPriority(SoloBaselineRepairStore? store = null)
{
    private SoloBaselineRepairStore? _store = store;

    internal IReadOnlyList<Goal> ForWalk(IReadOnlyList<Goal> ordered, OrchestratorWorkspace? workspace,
        IReadOnlySet<string> live, GoalId? retry, int tick, IEnumerable<Goal> dependents,
        GoalId? reserved, GoalId? senior, Action<string> progress)
    {
        SoloBaselineRepairStore? OpenStore()
        {
            if (workspace is null) return _store;
            var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
            return File.Exists(path) ? _store ??= new SoloBaselineRepairStore(path) : null;
        }

        var promotion = Apply(ordered, OpenStore, live, retry, tick, dependents, reserved, senior);
        foreach (var line in promotion.ProgressLines) progress(line);
        return promotion.Order;
    }

    internal static (IReadOnlyList<Goal> Order, IReadOnlyList<string> ProgressLines) Apply(
        IReadOnlyList<Goal> ordered, Func<SoloBaselineRepairStore?> openStore,
        IReadOnlySet<string> live, GoalId? retry, int tick, IEnumerable<Goal> dependents,
        GoalId? reserved = null, GoalId? senior = null)
    {
        bool Anchored(Goal goal) => live.Contains(goal.Id.Value) || goal.Id == reserved || goal.Id == senior;

        Dictionary<string, SortedSet<string>> classes = new(StringComparer.Ordinal);
        try
        {
            if (ordered.Count < 2 || openStore() is not { } store) return (ordered, []);
            var candidates = ordered.Where(goal => goal.Status == GoalStatus.Verified && !Anchored(goal))
                .Select(goal => goal.Id.Value).Where(store.IsCanonicalRepair).ToHashSet(StringComparer.Ordinal);
            if (candidates.Count == 0) return (ordered, []);

            // The store indexes failure signatures by dependent, including goals outside this walk.
            foreach (var dependent in dependents)
            foreach (var finding in store.ReadFindings(dependent.Id.Value).Where(row => row.Inherited))
            foreach (var group in store.ReadTestGroups(finding))
            {
                if (!group.SuppliesLandingEvidence || group.RepairGoal is not { } id || !candidates.Contains(id))
                    continue;
                if (!classes.TryGetValue(id, out var names))
                    classes[id] = names = new(StringComparer.Ordinal);
                var separator = finding.Identity.LastIndexOf('.');
                names.Add(finding.FailureSignature?.ClassName ??
                    (separator > 0 ? finding.Identity[..separator] : finding.Identity));
            }
        }
        catch (Exception)
        {
            // Optional priority must never block ordinary admission on a store failure.
            return (ordered, []);
        }

        if (classes.Count == 0) return (ordered, []);
        var repairs = new List<Goal>();
        var ordinary = new List<Goal>();
        var lines = new List<string>();
        var result = ordered.ToArray();
        var start = retry is null ? 0 : Array.FindIndex(result, goal => goal.Id == retry) + 1;
        for (var i = start; i < result.Length; i++)
        {
            var goal = result[i];
            if (Anchored(goal)) continue;
            if (!classes.TryGetValue(goal.Id.Value, out var names))
            {
                ordinary.Add(goal);
                continue;
            }

            repairs.Add(goal);
            if (ordinary.Count > 0)
                lines.Add($"ADMISSION tick={tick} result=prioritized reason=solo-baseline-repair-priority goal={goal.Id.Value[..8]} failing-class={string.Join(",", names)}");
        }

        if (lines.Count == 0) return (ordered, []);
        // Fill only movable positions so live attempts keep their indices.
        var movable = new Queue<Goal>(repairs.Concat(ordinary));
        for (var i = start; i < result.Length; i++)
        {
            if (!Anchored(result[i])) result[i] = movable.Dequeue();
        }
        return (result, lines);
    }
}
