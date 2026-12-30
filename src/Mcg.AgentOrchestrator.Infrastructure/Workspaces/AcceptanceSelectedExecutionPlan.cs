using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceSelectedLaneCostInputs(IReadOnlyDictionary<string, double> ClassMedians,
    Func<AcceptanceTestLane, double> LaneLevelSeconds, AcceptanceBalancedLanePoolSettings? Pool = null)
{
    internal Func<IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>>? ModelInputs { get; init; }
}

// A complete, translated candidate plan, or a full-gate decision. Never a partial selection.
internal sealed record AcceptanceSelectedExecutionPlan(
    ReverseDependencySelectionOutcome Outcome, string? FullGateReason,
    IReadOnlyList<AcceptanceTestLane> ExecutionLanes,
    IReadOnlyList<AcceptanceSelectedExecutionLane> Lanes,
    IReadOnlyList<string> FloorLanes, IReadOnlyList<string> GuardClasses, IReadOnlyList<string> ObligationClasses)
{
    public IReadOnlyList<AcceptanceSelectedExecutionMethodFormResolution> MethodFormResolutions { get; init; } = [];
    public IReadOnlyList<AcceptanceUnresolvedObligationSelector> UnresolvedObligationSelectors { get; init; } = [];
    public IReadOnlyList<AcceptanceSelectedExecutionCheckCoverage> WholeProjectCoverage { get; init; } = [];
    public IReadOnlyList<AcceptanceSelectedExecutionProjectCheckEntry> ProjectChecks { get; init; } = [];
    public IReadOnlyList<AssemblyScanningGuardTestClasses.SelectionReason>? AssemblyScanReasons { get; init; }
    public IReadOnlyList<ImpactReplayChangedSupportFileSummary>? SupportSelections { get; init; }
    internal IReadOnlyList<string> RepackedSourceLanes { get; init; } = [];
    internal IReadOnlyList<AcceptanceSelectedExecutionLanePrediction> SelectedLanePredictions { get; init; } = [];

    internal bool HasPlan => Outcome == ReverseDependencySelectionOutcome.Resolved;

    internal static AcceptanceSelectedExecutionPlan Create(IReadOnlyList<string>? changedFiles,
        ReverseDependencyTestSelection selection, IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes, IReadOnlyList<string> floorLanes,
        IReadOnlyList<string> guardClasses, IReadOnlyList<string>? obligationSelectors = null,
        Func<IReadOnlyList<AcceptanceWholeProjectCheckInventory>>? wholeProjectChecks = null,
        bool projectReachAvailable = true,
        Func<IReadOnlyList<AcceptanceWholeProjectCheckInventory>>? selectableProjectChecks = null,
        IReadOnlySet<string>? changedTestProjects = null,
        IReadOnlyList<AssemblyScanningGuardTestClasses.SelectionReason>? assemblyScanReasons = null,
        IReadOnlyList<ImpactReplayChangedSupportFileSummary>? supportSelections = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? supportProjectClasses = null,
        AcceptanceSelectedLaneCostInputs? costInputs = null,
        IReadOnlyList<AcceptanceTestLane>? buildSystemSkippedLanes = null)
    {
        var obligations = new HashSet<string>(StringComparer.Ordinal);
        var methodFormResolutions = new List<AcceptanceSelectedExecutionMethodFormResolution>();
        var coverage = new List<AcceptanceSelectedExecutionCheckCoverage>();
        IReadOnlyList<AcceptanceWholeProjectCheckInventory>? projectInventories = null;
        var fallbacks = (supportSelections ?? []).Where(item => item.FullRunTriggered)
            .OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();
        var forcedProjects = fallbacks.SelectMany(item => item.AffectedProjects).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainInfrastructure = forcedProjects.Contains(AcceptancePolicyShardPlanner.InfrastructureTestsProject);
        var supportReason = fallbacks.Length == 0 ? null :
            string.Join("; ", fallbacks.Select(item => $"{item.Path}: {string.Join(", ", item.Reasons)}"));
        string WithSupportReason(string reason) => supportReason is null ? reason : reason + "; " + supportReason;
        AcceptanceSelectedExecutionPlan Full(ReverseDependencySelectionOutcome outcome, string? reason) =>
            new(outcome, WithSupportReason(reason ?? outcome.ToString()), lanes, [], floorLanes, guardClasses,
                obligations.Order(StringComparer.Ordinal).ToArray())
            {
                MethodFormResolutions = methodFormResolutions.ToArray(), WholeProjectCoverage = coverage.ToArray(),
                AssemblyScanReasons = assemblyScanReasons, SupportSelections = supportSelections
            };
        if (changedFiles is null || !changedFiles.Any())
            return Full(ReverseDependencySelectionOutcome.Unavailable, "Candidate changes are unavailable.");
        if (selection.Outcome != ReverseDependencySelectionOutcome.Resolved)
            return Full(selection.Outcome, selection.Reason);
        if (fallbacks.Any(item => item.AffectedProjects.Count == 0))
            return Full(ReverseDependencySelectionOutcome.Abandoned, "Affected test projects are unavailable.");
        if (!classes.Any())
            return Full(ReverseDependencySelectionOutcome.Unavailable, "Candidate test-class inventory is unavailable.");

        var membership = lanes.ToDictionary(lane => lane.Name, AcceptanceLaneMembership.CreateClassMatcher, StringComparer.Ordinal);
        AcceptanceTestClassDescriptor[] Resolve(string selector, IEnumerable<AcceptanceTestClassDescriptor>? inventory = null) =>
            (inventory ?? classes).Where(item => selector.Contains('.') || selector.Contains('+')
            ? item.FullName == selector : item.FullName.Split('.', '+').Last() == selector).ToArray();
        var laneClasses = classes.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        bool InLane(AcceptanceTestClassDescriptor item) => laneClasses.Contains(item.FullName) &&
            membership.Values.Any(includes => includes(item.FullName));
        var unresolved = new List<(string Selector, bool WellFormed)>();
        var unresolvedSelectors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selector in obligationSelectors ?? [])
        {
            // Validate shape before matching: filters and paths must never certify a partial gate.
            var wellFormed = AcceptanceUnresolvedObligationSelector.IsWellFormed(selector);
            var matches = wellFormed ? Resolve(selector) : [];
            var methodForm = false;
            var separator = selector.LastIndexOf('.');
            // A final '.' introduces a method; '+' only separates nested types.
            if (wellFormed && matches.Length == 0 && separator > selector.LastIndexOf('+'))
            {
                matches = Resolve(selector[..separator]);
                methodForm = true;
            }
            if (wellFormed && wholeProjectChecks is not null && (matches.Length == 0 || matches.Any(item => !InLane(item))))
            {
                projectInventories ??= wholeProjectChecks();
                var inventory = classes.Concat(projectInventories.SelectMany(check => check.Classes)).ToArray();
                matches = Resolve(selector, inventory);
                methodForm = false;
                if (matches.Length == 0 && separator > selector.LastIndexOf('+'))
                {
                    matches = Resolve(selector[..separator], inventory);
                    methodForm = true;
                }
            }
            if (matches.Length == 0 || matches.Any(item => !InLane(item) &&
                !(projectInventories ?? []).Any(check => check.Classes.Any(candidate => candidate.FullName == item.FullName))))
            {
                if (unresolvedSelectors.Add(selector)) unresolved.Add((selector, wellFormed));
            }
            else
            {
                obligations.UnionWith(matches.Select(item => item.FullName));
                foreach (var check in projectInventories ?? [])
                    foreach (var name in matches.Where(item => !InLane(item) &&
                        check.Classes.Any(candidate => candidate.FullName == item.FullName))
                        .Select(item => item.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        var covered = new AcceptanceSelectedExecutionCheckCoverage(selector, name, check.CheckName);
                        if (!coverage.Contains(covered)) coverage.Add(covered);
                    }
                if (methodForm)
                    foreach (var name in matches.Select(item => item.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        var resolution = new AcceptanceSelectedExecutionMethodFormResolution(selector, name);
                        if (!methodFormResolutions.Contains(resolution)) methodFormResolutions.Add(resolution);
                    }
            }
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var guards = new HashSet<string>(StringComparer.Ordinal);
        // Only selectable projects need inventories for reach; other project scans remain obligation-driven.
        var selectableProjects = (selectableProjectChecks?.Invoke() ?? projectInventories ?? []).Where(check =>
            new AcceptanceWholeProjectCheck(check.CheckName, check.Project).SupportsSelectedExecution).ToArray();
        var selectableClasses = classes.Concat(selectableProjects.SelectMany(check => check.Classes)).ToArray();
        var gated = new AcceptanceBuildSystemGatedClasses(buildSystemSkippedLanes);
        foreach (var selector in selection.TestClassNames.Concat(guardClasses).Distinct(StringComparer.Ordinal))
        {
            var matches = Resolve(selector, selectableClasses);
            if (matches.Length == 0)
                return Full(ReverseDependencySelectionOutcome.Abandoned, "UnmappedTestClass: " + selector);
            foreach (var item in matches)
            {
                if (!InLane(item) && !selectableProjects.Any(check => check.Classes.Any(candidate => candidate.FullName == item.FullName)))
                {
                    if (gated.TryExclude(item.FullName)) continue;
                    return Full(ReverseDependencySelectionOutcome.Abandoned, "UnmappedTestClass: " + selector);
                }
                names.Add(item.FullName);
                if (guardClasses.Contains(selector, StringComparer.Ordinal)) guards.Add(item.FullName);
            }
        }
        names.UnionWith(obligations);
        IReadOnlyList<string> SupportClasses(string project) => supportProjectClasses?.FirstOrDefault(item =>
            AcceptancePolicyShardPlanner.ProjectMatches(project, item.Key)).Value ?? [];
        var infrastructureMatches = SupportClasses(AcceptancePolicyShardPlanner.InfrastructureTestsProject);
        var unmappedInfrastructure = retainInfrastructure ? null : infrastructureMatches.FirstOrDefault(name =>
            !laneClasses.Contains(name) || (!membership.Values.Any(includes => includes(name)) && !gated.TryExclude(name)));
        if (unmappedInfrastructure is not null)
            return Full(ReverseDependencySelectionOutcome.Abandoned, "UnmappedTestClass: " + unmappedInfrastructure);
        var infrastructureNames = names.Concat(infrastructureMatches).ToHashSet(StringComparer.Ordinal);

        var execution = new List<AcceptanceTestLane>();
        var records = new List<AcceptanceSelectedExecutionLane>();
        var descriptors = costInputs is null ? null : classes.DistinctBy(item => item.FullName)
            .ToDictionary(item => item.FullName, StringComparer.Ordinal);
        foreach (var lane in lanes)
        {
            var translated = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
            var eligible = classes.Where(item => membership[lane.Name](item.FullName))
                .Select(item => item.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var whole = retainInfrastructure || floorLanes.Contains(lane.Name, StringComparer.Ordinal) || !translated.Contains("--filter-class");
            var retained = whole ? eligible : eligible.Where(infrastructureNames.Contains).ToArray();
            var skipped = eligible.Except(retained, StringComparer.Ordinal).ToArray();
            var disposition = whole ? "retained" : retained.Length == 0 ? "skipped" : "narrowed";
            string? filter = null;
            if (whole || retained.Length > 0)
            {
                AcceptanceSelectedLaneCosts? selectedCosts = null;
                if (costInputs is not null && retained.Length > 0)
                {
                    var classSeconds = new Dictionary<string, double>(retained.Length, StringComparer.Ordinal);
                    var fallbackClasses = new HashSet<string>(StringComparer.Ordinal);
                    double? laneSeconds = null;
                    double LaneLevelSeconds() => laneSeconds ??= costInputs.LaneLevelSeconds(lane);
                    foreach (var name in retained)
                    {
                        classSeconds.Add(name, AcceptanceLaneSortEstimate.ResolveClassSeconds(
                            name, costInputs.ClassMedians, LaneLevelSeconds, eligible.Length, out var isFallback));
                        if (isFallback) fallbackClasses.Add(name);
                    }

                    var singleGroup = retained.Select(name => AcceptanceBalancedLanePacker.CollectionGroup(descriptors![name]))
                        .Distinct().Take(2).Count() == 1;
                    selectedCosts = new(classSeconds, singleGroup, fallbackClasses);
                }
                if (whole)
                    execution.Add(selectedCosts is null ? lane : lane with { SelectedCosts = selectedCosts });
                else
                {
                    // Membership has already intersected the original inclusion and class exclusions.
                    // Preserve every exclusion, including traits, in the executable filter as well.
                    filter = SelectionFilter(retained, Exclusions(lane.Filter));
                    execution.Add(lane with { Filter = filter, AllowsEmptySelection = true, SelectedCosts = selectedCosts });
                }
            }
            records.Add(new(lane.Name, disposition, retained, skipped, filter ?? (whole ? lane.Filter : null)));
        }
        (IReadOnlyList<string> repackedSourceLanes, IReadOnlyList<AcceptanceSelectedExecutionLanePrediction> selectedLanePredictions) =
            costInputs?.Pool is { } pool
            ? RepackSelectedPools(execution, lanes, records, descriptors!, pool, costInputs.ModelInputs)
            : ([], []);
        records.AddRange(gated.Records());
        return new(ReverseDependencySelectionOutcome.Resolved, supportReason, execution, records, floorLanes,
            guards.Order(StringComparer.Ordinal).ToArray(), obligations.Order(StringComparer.Ordinal).ToArray())
        {
            MethodFormResolutions = methodFormResolutions.ToArray(), WholeProjectCoverage = coverage.ToArray(),
            AssemblyScanReasons = assemblyScanReasons, SupportSelections = supportSelections,
            RepackedSourceLanes = repackedSourceLanes,
            SelectedLanePredictions = selectedLanePredictions,
            UnresolvedObligationSelectors = unresolved.Select(item =>
                AcceptanceUnresolvedObligationSelector.Create(item.Selector, classes, item.WellFormed)).ToArray(),
            ProjectChecks = selectableProjects.Select(CreateProjectEntry).ToArray()
        };

        AcceptanceSelectedExecutionProjectCheckEntry CreateProjectEntry(AcceptanceWholeProjectCheckInventory check)
        {
            var projectMatches = SupportClasses(check.Project);
            var requiredNames = projectMatches.Count > 0
                ? names.Concat(projectMatches).ToHashSet(StringComparer.Ordinal) : names;
            var whole = changedTestProjects?.Contains(check.Project) == true ||
                forcedProjects.Any(project => AcceptancePolicyShardPlanner.ProjectMatches(check.Project, project)) ||
                projectMatches.Except(check.Classes.Select(item => item.FullName), StringComparer.Ordinal).Any();
            return AcceptanceSelectedExecutionProjectCheckEntry.Create(check, requiredNames, floorLanes, projectReachAvailable, whole);
        }
    }

    private static IEnumerable<string> Exclusions(string filter) =>
        Regex.Split(filter, @"[&|]").Select(token => token.Trim().Trim('(', ')').Trim())
            .Where(token => token.Contains("!=", StringComparison.Ordinal) || token.Contains("!~", StringComparison.Ordinal));

    private static string SelectionFilter(IEnumerable<string> names, IEnumerable<string> exclusions)
    {
        var filter = "(" + string.Join('|', names.Select(name => "FullyQualifiedName=" + name)) + ")" +
            string.Concat(exclusions.Select(exclusion => "&" + exclusion));
        _ = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(filter).ToArray();
        return filter;
    }

    private static (IReadOnlyList<string> SourceLanes, IReadOnlyList<AcceptanceSelectedExecutionLanePrediction> Predictions)
        RepackSelectedPools(List<AcceptanceTestLane> execution, IReadOnlyList<AcceptanceTestLane> source,
            IReadOnlyList<AcceptanceSelectedExecutionLane> records, IReadOnlyDictionary<string, AcceptanceTestClassDescriptor> descriptors,
            AcceptanceBalancedLanePoolSettings pool, Func<IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>>? readModelInputs)
    {
        var names = source.Select(lane => lane.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var repacked = new List<string>();
        var predictions = new List<AcceptanceSelectedExecutionLanePrediction>();
        var wallInputs = new Lazy<(AcceptanceLaneWallModel Model, IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>? Inputs)>(() =>
        {
            var inputs = readModelInputs?.Invoke();
            var slots = inputs?.Values.Where(input => input.SlotCount is > 0)
                .Select(input => input.SlotCount!.Value).DefaultIfEmpty(1).Max() ?? 1;
            return (new AcceptanceLaneWallModel(slots), inputs);
        });
        Repack(pool.LaneNamePrefix, pool.LaneCount);
        foreach (var constraint in pool.IsolationConstraints ?? [])
            Repack(constraint.Name, constraint.LaneCount);
        return (repacked, predictions);

        void Repack(string prefix, int count)
        {
            var poolNames = Enumerable.Range(1, count).Select(index => $"{prefix} {index}").ToHashSet(StringComparer.Ordinal);
            var lanes = execution.Where(lane => poolNames.Contains(lane.Name)).ToArray();
            if (!lanes.Any(lane => lane.SelectedCosts?.Seconds > AcceptanceBalancedLanePacker.SelectedTargetSeconds) ||
                records.Any(record => record.Disposition == "retained" && poolNames.Contains(record.Name)))
                return;
            var exclusions = Exclusions(lanes[0].Filter).ToHashSet(StringComparer.Ordinal);
            if (lanes.Skip(1).Any(lane => !exclusions.SetEquals(Exclusions(lane.Filter))))
                return;
            var costs = lanes.SelectMany(lane => lane.SelectedCosts!.ClassSeconds).ToArray();
            if (costs.Any(item => descriptors[item.Key].CollectionUnknown) ||
                costs.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != costs.Length)
                return;

            var resourcesByClass = lanes.SelectMany(lane => lane.SelectedCosts!.ClassSeconds.Keys
                    .Select(name => (Name: name, Lane: lane)))
                .ToDictionary(item => item.Name, item => item.Lane, StringComparer.Ordinal);
            var fallbackClasses = lanes.SelectMany(lane => lane.SelectedCosts!.ClassSeconds.Keys.Where(lane.SelectedCosts.IsFallback))
                .ToHashSet(StringComparer.Ordinal);
            var packed = AcceptanceBalancedLanePacker.PackSelected(
                costs.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal), descriptors, lanes.Length, fallbackClasses);
            var insertAt = execution.IndexOf(lanes[0]);
            repacked.AddRange(lanes.Select(lane => lane.Name));
            execution.RemoveAll(lane => poolNames.Contains(lane.Name));
            var next = 1;
            foreach (var bin in packed)
            {
                string name;
                do { name = $"{prefix} selected {next++}"; } while (!names.Add(name));
                var sources = bin.ClassSeconds.Keys.Select(key => resourcesByClass[key]).Distinct().ToArray();
                execution.Insert(insertAt++, new(name,
                    SelectionFilter(bin.ClassSeconds.Keys.Order(StringComparer.Ordinal), exclusions), bin.Seconds)
                {
                    AllowsEmptySelection = true,
                    SelectedCosts = bin,
                    ExclusiveResourceKeys = sources.SelectMany(lane => lane.ExclusiveResourceKeys)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    RequiresBuildSystemChange = sources.Any(lane => lane.RequiresBuildSystemChange)
                });
                var (model, inputs) = wallInputs.Value;
                var units = bin.ClassSeconds.GroupBy(item => AcceptanceBalancedLanePacker.CollectionGroup(descriptors[item.Key]))
                    .Select(group => new AcceptanceLaneWallModel.Unit(group.Sum(item => item.Value),
                        group.Sum(item => SlotHeldSeconds(inputs?.GetValueOrDefault(item.Key), item.Value)),
                        group.Key.Collection is not null)).ToArray();
                // An out-of-range sum cannot be represented in the lane plan.
                if (units.Any(unit => !double.IsFinite(unit.SerialSeconds) || !double.IsFinite(unit.SlotHeldSeconds.GetValueOrDefault())))
                    continue;
                var predicted = model.Predict(units);
                if (double.IsFinite(predicted)) predictions.Add(new(name, predicted));
            }
        }
    }

    private static double SlotHeldSeconds(AcceptanceLaneWallModel.Input? input, double serialSeconds) =>
        input?.SlotHeldSeconds is { } held && double.IsFinite(held) && held >= 0 ? held : serialSeconds;

    internal static bool IsDefaultFloor(string name) =>
        name.StartsWith("ProcessSpawningSerialized ", StringComparison.Ordinal) ||
        name.StartsWith("ProcessSpawningHostBound ", StringComparison.Ordinal) ||
        name.StartsWith("ProcessSpawningProcessLocal ", StringComparison.Ordinal) ||
        name.StartsWith("MtpManagedProjectRebuild ", StringComparison.Ordinal) ||
        name.StartsWith("Process spawning", StringComparison.Ordinal) ||
        name.StartsWith("Isolated process spawning", StringComparison.Ordinal) ||
        name is "Chaos gate" or "Remainder merge train and ratchet";
}
