namespace Mcg.AgentOrchestrator.Infrastructure;

// Deterministic minimax wall-model packing. Unknown units follow known units so adding an
// unknown class cannot rearrange the measured layout. A shared collection is indivisible.
internal static class AcceptanceBalancedLanePacker
{
    internal const double SelectedTargetSeconds = 360;

    internal static (string? Project, string? Collection, string? ClassName) CollectionGroup(
        AcceptanceTestClassDescriptor item)
    {
        if (item.Collection is null) return (null, null, item.FullName);

        // xUnit collections are scoped to their test assembly.
        var project = OperatingSystem.IsWindows() ? item.TestProjectPath?.ToUpperInvariant() : item.TestProjectPath;
        return (project, item.Collection, null);
    }

    internal static AcceptanceBalancedLaneLayout Pack(IReadOnlyList<AcceptanceTestClassDescriptor> classes,
        IReadOnlyDictionary<string, double> medians, AcceptanceBalancedLanePoolSettings settings,
        IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>? modelInputs = null)
    {
        settings.Validate([]);
        var known = medians.Where(pair => double.IsFinite(pair.Value) && pair.Value >= 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var estimate = known.Count == 0 ? settings.DefaultClassSecondsWhenNoHistory : Median(known.Values);
        // Never derive capacity from the replay host. Older history conservatively uses one slot.
        var slots = modelInputs?.Values.Where(input => input.SlotCount is > 0)
            .Select(input => input.SlotCount!.Value).DefaultIfEmpty(1).Max() ?? 1;
        var model = new AcceptanceLaneWallModel(slots);
        var units = classes.DistinctBy(item => item.FullName)
            .OrderBy(item => item.FullName, StringComparer.Ordinal)
            .GroupBy(CollectionGroup)
            .Select(group => new
            {
                Name = group.First().Collection ?? group.First().FullName,
                Members = group.Select(item => item.FullName).Order(StringComparer.Ordinal).ToArray(),
                Known = group.All(item => known.ContainsKey(item.FullName)),
                Seconds = group.Sum(item => known.GetValueOrDefault(item.FullName, estimate)),
                Wall = new AcceptanceLaneWallModel.Unit(
                    group.Sum(item => known.GetValueOrDefault(item.FullName, estimate)),
                    group.Sum(item => modelInputs?.GetValueOrDefault(item.FullName)?.SlotHeldSeconds ??
                        known.GetValueOrDefault(item.FullName, estimate)), group.First().Collection is not null)
            }).ToArray();
        var members = Enumerable.Range(0, Math.Min(settings.LaneCount, units.Length)).Select(_ => new List<string>()).ToArray();
        var totals = new double[members.Length];
        var walls = members.Select(_ => new List<AcceptanceLaneWallModel.Unit>()).ToArray();
        var recordedUnits = members.Select(_ => new List<AcceptanceBalancedLaneUnit>()).ToArray();
        var wallPredictions = new double[members.Length];
        var knownLaneCount = Math.Min(settings.LaneCount, units.Count(unit => unit.Known));
        foreach (var unit in units.OrderByDescending(item => item.Known)
                     .ThenByDescending(item => item.Known ? model.Predict([item.Wall]) : 0)
                     .ThenBy(item => item.Members[0], StringComparer.Ordinal))
        {
            var currentMax = wallPredictions.DefaultIfEmpty(0).Max();
            var index = unit.Known
                ? Enumerable.Range(0, knownLaneCount)
                    .OrderBy(candidate => Math.Max(currentMax, model.Predict(walls[candidate].Append(unit.Wall))))
                    .ThenBy(candidate => totals[candidate]).ThenBy(candidate => candidate).First()
                : Enumerable.Range(0, members.Length).OrderBy(lane => totals[lane]).ThenBy(lane => lane).First();
            members[index].AddRange(unit.Members);
            totals[index] += unit.Seconds;
            walls[index].Add(unit.Wall);
            recordedUnits[index].Add(new(unit.Name, unit.Wall.RunsAlone ? "collection" : "class",
                unit.Members, unit.Seconds, model.Predict([unit.Wall])));
            wallPredictions[index] = model.Predict(walls[index]);
        }
        return new(settings.HistoryWindow, estimate, members.Select((list, index) =>
            new AcceptanceBalancedLanePrediction($"{settings.LaneNamePrefix} {index + 1}", totals[index], list.ToArray())
            {
                PredictedWallSeconds = model.Predict(walls[index]),
                Units = recordedUnits[index].OrderByDescending(unit => unit.PredictedSeconds)
                    .ThenBy(unit => unit.Name, StringComparer.Ordinal).ThenBy(unit => unit.Kind, StringComparer.Ordinal).ToArray()
            }).ToArray(),
            settings.ResidualLaneName, []);
    }

    internal static IReadOnlyList<AcceptanceSelectedLaneCosts> PackSelected(
        IReadOnlyDictionary<string, double> costs, IReadOnlyDictionary<string, AcceptanceTestClassDescriptor> classes,
        int minimumLanes, IReadOnlySet<string> fallbackClasses)
    {
        var groups = costs.OrderBy(item => item.Key, StringComparer.Ordinal)
            .GroupBy(item => CollectionGroup(classes[item.Key]))
            .Select(group => (Members: group.ToArray(), Seconds: group.Sum(item => item.Value)))
            .OrderByDescending(group => group.Seconds).ThenBy(group => group.Members[0].Key, StringComparer.Ordinal);
        var bins = Enumerable.Range(0, minimumLanes)
            .Select(_ => (Members: new List<KeyValuePair<string, double>>(), Seconds: 0d, SingleGroup: false)).ToList();
        foreach (var group in groups)
        {
            var best = -1;
            for (var index = 0; index < bins.Count; index++)
            {
                if (bins[index].Seconds + group.Seconds <= SelectedTargetSeconds &&
                    (best < 0 || bins[index].Seconds < bins[best].Seconds))
                    best = index;
            }
            if (best < 0)
                bins.Add((group.Members.ToList(), group.Seconds, true));
            else
            {
                var bin = bins[best];
                var singleGroup = bin.Members.Count == 0;
                bin.Members.AddRange(group.Members);
                bins[best] = (bin.Members, bin.Seconds + group.Seconds, singleGroup);
            }
        }
        return bins.Where(bin => bin.Members.Count > 0).Select(bin => new AcceptanceSelectedLaneCosts(
            bin.Members.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal), bin.SingleGroup,
            bin.Members.Select(item => item.Key).Where(fallbackClasses.Contains).ToHashSet(StringComparer.Ordinal))).ToArray();
    }

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) throw new ArgumentException("A median requires observations.", nameof(values));
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0 ? sorted[middle - 1] / 2 + sorted[middle] / 2 : sorted[middle];
    }
}
