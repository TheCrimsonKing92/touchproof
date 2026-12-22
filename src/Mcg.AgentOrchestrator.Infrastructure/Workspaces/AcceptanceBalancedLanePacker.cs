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
        IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>? modelInputs = null,
        AcceptanceClassLaunchCosts? launchCosts = null)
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
                Launches = launchCosts is null ? 0 : group.Sum(item => launchCosts.LaunchesFor(item.FullName)),
                SerializedLaunchSeconds = launchCosts is null ? 0 :
                    group.Sum(item => launchCosts.SerializedLaunchSecondsFor(item.FullName)),
                Wall = new AcceptanceLaneWallModel.Unit(
                    group.Sum(item => known.GetValueOrDefault(item.FullName, estimate)),
                    group.Sum(item => modelInputs?.GetValueOrDefault(item.FullName)?.SlotHeldSeconds ??
                        known.GetValueOrDefault(item.FullName, estimate)), group.First().Collection is not null)
            }).ToArray();
        var members = Enumerable.Range(0, Math.Min(settings.LaneCount, units.Length)).Select(_ => new List<string>()).ToArray();
        var totals = new double[members.Length];
        var launchTotals = new decimal[members.Length];
        var serializedLaunchSeconds = new double[members.Length];
        var launchCap = launchCosts is null || members.Length == 0 ? 0 : Math.Max(
            1.25m * units.Sum(unit => unit.Launches) / members.Length, units.Max(unit => unit.Launches));
        var walls = members.Select(_ => new List<AcceptanceLaneWallModel.Unit>()).ToArray();
        var recordedUnits = members.Select(_ => new List<AcceptanceBalancedLaneUnit>()).ToArray();
        var wallPredictions = new double[members.Length];
        var knownLaneCount = Math.Min(settings.LaneCount, units.Count(unit => unit.Known));
        foreach (var unit in units.OrderByDescending(item => item.Known)
                     .ThenByDescending(item => item.Known ? model.Predict([item.Wall]) : 0)
                     .ThenBy(item => item.Members[0], StringComparer.Ordinal))
        {
            var currentMax = wallPredictions.DefaultIfEmpty(0).Max();
            int index;
            if (unit.Known)
            {
                var candidates = Enumerable.Range(0, knownLaneCount);
                if (launchCap > 0)
                {
                    var withinCap = candidates.Where(candidate => launchTotals[candidate] + unit.Launches <= launchCap).ToArray();
                    if (withinCap.Length < knownLaneCount &&
                        withinCap.Any(candidate => PredictLaneWall(model, walls[candidate].Append(unit.Wall),
                            serializedLaunchSeconds[candidate] + unit.SerializedLaunchSeconds) <= currentMax))
                        candidates = withinCap;
                }
                index = candidates
                    .OrderBy(candidate => Math.Max(currentMax, PredictLaneWall(model, walls[candidate].Append(unit.Wall),
                        serializedLaunchSeconds[candidate] + unit.SerializedLaunchSeconds)))
                    .ThenBy(candidate => totals[candidate]).ThenBy(candidate => candidate).First();
            }
            else
            {
                index = Enumerable.Range(0, members.Length).OrderBy(lane => totals[lane]).ThenBy(lane => lane).First();
            }
            members[index].AddRange(unit.Members);
            totals[index] += unit.Seconds;
            launchTotals[index] += unit.Launches;
            serializedLaunchSeconds[index] += unit.SerializedLaunchSeconds;
            walls[index].Add(unit.Wall);
            recordedUnits[index].Add(new(unit.Name, unit.Wall.RunsAlone ? "collection" : "class",
                unit.Members, unit.Seconds, model.Predict([unit.Wall])));
            wallPredictions[index] = PredictLaneWall(model, walls[index], serializedLaunchSeconds[index]);
        }
        return new(settings.HistoryWindow, estimate, members.Select((list, index) =>
            new AcceptanceBalancedLanePrediction($"{settings.LaneNamePrefix} {index + 1}", totals[index], list.ToArray())
            {
                PredictedWallSeconds = wallPredictions[index],
                Units = recordedUnits[index].OrderByDescending(unit => unit.PredictedSeconds)
                    .ThenBy(unit => unit.Name, StringComparer.Ordinal).ThenBy(unit => unit.Kind, StringComparer.Ordinal).ToArray()
            }).ToArray(),
            settings.ResidualLaneName, []);
    }

    private static double PredictLaneWall(AcceptanceLaneWallModel model,
        IEnumerable<AcceptanceLaneWallModel.Unit> walls, double serializedLaunchSeconds) =>
        Math.Max(model.Predict(walls), serializedLaunchSeconds);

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
