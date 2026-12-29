using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

// One attempt owns one computation. Identity calculation and Off execution never read selection inputs.
internal sealed class AcceptanceSelectedExecutionSession(
    AcceptanceSelectedExecutionMode mode, string worktreePath, IReadOnlyList<string>? changedFiles,
    bool attributionScoped = false,
    Func<string, IReadOnlyList<string>, AcceptanceSelectedExecutionInput>? read = null,
    AcceptanceGateEngineSettings? engineSettings = null,
    AcceptanceSelectedExecutionSessionSuspension? suspension = null,
    IReadOnlyList<string>? obligationSelectors = null,
    string? integrationBranch = null)
{
    internal const string SelectionReadPart = "selected-execution-selection";

    private readonly AcceptanceSelectedExecutionMode _effectiveMode = mode == AcceptanceSelectedExecutionMode.Enforce && suspension is not null
        ? AcceptanceSelectedExecutionMode.Shadow : mode;
    private readonly Stopwatch _inputTimer = new();
    private readonly SelectionSourceTexts _sourceTexts = new();
    private AcceptanceSelectedExecutionInput? _input;
    private AcceptanceSelectedExecutionPlan? _plan;
    private IReadOnlyDictionary<string, double>? _selectedClassMedians;
    private IReadOnlyList<AcceptanceTestClassDescriptor> _classes = [];
    private IReadOnlyList<AcceptanceTestLane> _actual = [];
    private readonly List<AcceptanceClassOverlapRemoval> _overlapRemovals = [];
    private readonly List<Check> _emptiedChecks = [];
    private readonly Dictionary<string, HashSet<string>> _treeReusedClassesByProject = new(StringComparer.OrdinalIgnoreCase);
    private double _milliseconds;

    internal static async Task<AcceptanceSelectedExecutionSession> CreateAsync(
        AcceptanceGateEngineSettings settings, string worktreePath, IReadOnlyList<string>? changedFiles,
        bool attributionScoped, GoalAcceptanceVerifierTestOverrides testOverrides,
        string? projectHomeDirectory, IReadOnlyList<string>? obligationSelectors = null, string? integrationBranch = null)
    {
        var suspension = settings.SelectedExecutionMode == AcceptanceSelectedExecutionMode.Enforce
            ? await AcceptanceSelectedExecutionSessionSuspension.ReadAsync(worktreePath, projectHomeDirectory).ConfigureAwait(false)
            : null;
        return new(settings.SelectedExecutionMode, worktreePath, changedFiles, attributionScoped,
            testOverrides.ReadSelectedExecutionForTests, settings, suspension, obligationSelectors, integrationBranch);
    }

    internal bool Applied => _effectiveMode == AcceptanceSelectedExecutionMode.Enforce && _plan?.HasPlan == true;
    internal Func<IReadOnlyList<AcceptanceTestLane>, IReadOnlyList<AcceptanceTestLane>>? LaneTransform =>
        mode == AcceptanceSelectedExecutionMode.Off ? null : Transform;
    internal delegate IReadOnlyList<AcceptanceTestLane> GateLaneTransform(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceWholeProjectCheck> checks, Func<AcceptanceSelectedLaneCostInputs?>? readCosts = null);

    internal GateLaneTransform? GateTransform =>
        mode == AcceptanceSelectedExecutionMode.Off ? null : Transform;
    internal Func<IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck>, IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck>>? ProjectCheckTransform =>
        mode == AcceptanceSelectedExecutionMode.Off ? null : TransformProjectChecks;
    internal IReadOnlyList<AcceptanceSelectedExecutionProjectCheckEntry> ProjectChecks => _plan?.ProjectChecks ?? [];

    internal IReadOnlyList<ImpactReplayChangedSupportFileSummary> ReadSupportFallbacks() =>
        (ReadEnforcedInput()?.SupportSelections ?? []).Where(item => item.FullRunTriggered).ToArray();

    private AcceptanceSelectedExecutionInput? ReadEnforcedInput() =>
        _effectiveMode == AcceptanceSelectedExecutionMode.Enforce && !attributionScoped && changedFiles is { Count: > 0 }
            ? ReadInput(changedFiles) : null;

    internal IReadOnlyList<Check> IncludeSupportInFocusedPolicyChecks(IReadOnlyList<Check> policyChecks)
    {
        var support = ReadEnforcedInput()?.SupportProjectClasses;
        if (support is not { Count: > 0 }) return policyChecks;

        // A generated focused policy check can replace the broad manifest check for this project.
        return policyChecks.Select(check =>
        {
            if (!IsFocusedProjectDotnetCheck(check) ||
                support.FirstOrDefault(item => ProjectMatches(check.Project!, item.Key)).Value is not { Count: > 0 } classes)
                return check;

            var arguments = check.Arguments.ToArray();
            var index = Array.FindIndex(arguments, argument =>
                argument.Equals("--filter", StringComparison.OrdinalIgnoreCase)) + 1;
            var filter = arguments[index];
            var additionalSelectors = classes.Select(name => "FullyQualifiedName~" + name)
                .Except(filter.Split('|'), StringComparer.OrdinalIgnoreCase).ToArray();
            if (additionalSelectors.Length == 0) return check;

            arguments[index] = filter + "|" + string.Join('|', additionalSelectors);
            return new Check
            {
                Name = check.Name, Type = check.Type, Project = check.Project,
                Arguments = arguments, Runner = check.Runner
            };
        }).ToArray();
    }

    private AcceptanceSelectedExecutionInput ReadInput(IReadOnlyList<string> changes)
    {
        if (_input is not null) return _input;
        _inputTimer.Start();
        try
        {
            return _input = read is null ? SelectionFileReadProbe.InPart(SelectionReadPart, () =>
                AcceptanceImpactSelectionReader.ReadLive(worktreePath, changes, engineSettings, integrationBranch, _sourceTexts))
                : read(worktreePath, changes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return _input = new(ReverseDependencyTestSelection.Unreadable($"{ex.GetType().Name}: {ex.Message}"), [], [], []);
        }
        finally { _inputTimer.Stop(); }
    }

    internal IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> TransformProjectChecks(
        IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> checks)
    {
        if (!Applied) return checks;
        return checks.SelectMany(check =>
        {
            var entry = ProjectChecks.FirstOrDefault(item => item.Matches(check));
            return entry?.Lane.Disposition == "skipped" ? Array.Empty<GoalAcceptanceVerifier.AcceptanceManifestCheck>() :
                new[] { entry?.Apply(check) ?? check };
        }).ToArray();
    }

    internal IEnumerable<(string Name, bool IsFallback)> ReadSelectedProjectClassCosts(IEnumerable<Check> checks)
    {
        if (!Applied || ProjectChecks.Count == 0) yield break;

        foreach (var check in checks)
        {
            if (!check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) ||
                check.Project is not { } project) continue;
            var entry = ProjectChecks.FirstOrDefault(item => item.Name == check.Name &&
                ProjectMatches(project, item.Project));
            if (entry is null || entry.Lane.SelectedClasses.Count == 0 ||
                ClassSelection.TryCreate(check) is not { } selection) continue;

            var medians = _selectedClassMedians ??= AcceptanceClassDurationHistoryStore.ReadMedians(
                worktreePath, (engineSettings?.BalancedLanePool ?? new AcceptanceBalancedLanePoolSettings()).HistoryWindow);
            foreach (var name in entry.Lane.SelectedClasses.Where(selection.Includes))
                yield return (name, !AcceptanceLaneSortEstimate.TryGetClassMedian(name, medians, out _));
        }
    }

    internal IReadOnlyList<AcceptanceTestLane> Transform(IReadOnlyList<AcceptanceTestLane> lanes) => Transform(lanes, []);

    internal IReadOnlyList<AcceptanceTestLane> Transform(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceWholeProjectCheck> wholeProjectChecks,
        Func<AcceptanceSelectedLaneCostInputs?>? readCosts = null)
    {
        if (mode == AcceptanceSelectedExecutionMode.Off) return lanes;
        _actual = lanes;
        var priorInputMilliseconds = _inputTimer.Elapsed.TotalMilliseconds;
        var timer = Stopwatch.StartNew();
        try
        {
            if (attributionScoped || changedFiles is null || !changedFiles.Any())
                _plan = new(ReverseDependencySelectionOutcome.Unavailable,
                    attributionScoped ? "Attribution-scoped attempt." : "Candidate changes are unavailable.", lanes, [], [], [], []);
            else
            {
                var input = ReadInput(changedFiles);
                _classes = input.Classes;
                var targets = wholeProjectChecks.Where(check => check.SupportsSelectedExecution).ToArray();
                var inventories = new Dictionary<AcceptanceWholeProjectCheck, AcceptanceWholeProjectCheckInventory>();
                AcceptanceWholeProjectCheckInventory Inventory(AcceptanceWholeProjectCheck check)
                {
                    if (!inventories.TryGetValue(check, out var inventory))
                        inventories.Add(check, inventory = new(check.Name, check.Project, ReadProject(check.Project)));
                    return inventory;
                }
                IReadOnlyList<AcceptanceWholeProjectCheckInventory> Inventories() => wholeProjectChecks.Select(Inventory).ToArray();
                IReadOnlyList<AcceptanceWholeProjectCheckInventory> SelectableInventories() => targets.Select(Inventory).ToArray();
                var projectReachAvailable = true;
                IReadOnlySet<string>? wholeChangedTestProjects = null;
                if (read is null && input.Selection.Outcome == ReverseDependencySelectionOutcome.Resolved && targets.Length > 0)
                {
                    var routing = new ImpactReplayChangedSourceRouting(worktreePath);
                    var changedPaths = changedFiles.Select(path => Path.GetFullPath(path, worktreePath)).ToArray();
                    var seeds = AcceptanceChangedTestClassSeeds.Classify(worktreePath, routing, changedPaths, targets, Inventory);
                    var productionSources = changedFiles.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                        !routing.IsTestSource(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (productionSources.Length > 0)
                    {
                        var reach = SelectionFileReadProbe.InPart(SelectionReadPart, () =>
                            ReverseDependencyTestImpactReader.Read(worktreePath, productionSources,
                                propagateShippingSourceReach: true, sourceTexts: _sourceTexts,
                                additionalTargetTestProjects: targets.Select(check => check.Project)
                                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
                        projectReachAvailable = reach.Outcome == ReverseDependencySelectionOutcome.Resolved;
                        if (projectReachAvailable)
                        {
                            var projectClasses = SelectableInventories().SelectMany(check => check.Classes).ToArray();
                            var reached = reach.TestClassNames.Where(name => projectClasses.Any(item =>
                                name.Contains('.') || name.Contains('+') ? item.FullName == name : item.FullName.Split('.', '+').Last() == name));
                            input = input with { Selection = input.Selection with { TestClassNames = input.Selection.TestClassNames
                                .Concat(reached).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() } };
                        }
                    }
                    if (seeds.MappedSources.Count > 0)
                    {
                        ReverseDependencyTestSelection? testReach = null;
                        try
                        {
                            testReach = SelectionFileReadProbe.InPart(SelectionReadPart, () =>
                                ReverseDependencyTestImpactReader.Read(worktreePath, seeds.MappedSources.ToArray(),
                                    propagateShippingSourceReach: true, sourceTexts: _sourceTexts,
                                    additionalTargetTestProjects: targets.Select(check => check.Project)
                                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Without test reach the changed projects keep their original checks.
                        }

                        if (testReach?.Outcome == ReverseDependencySelectionOutcome.Resolved)
                        {
                            var inventory = input.Classes.Concat(SelectableInventories().SelectMany(check => check.Classes)).ToArray();
                            var reached = testReach.TestClassNames.Where(name => inventory.Any(item =>
                                name.Contains('.') || name.Contains('+') ? item.FullName == name : item.FullName.Split('.', '+').Last() == name));
                            input = input with { Selection = input.Selection with { TestClassNames = input.Selection.TestClassNames
                                .Concat(seeds.DeclaredClassesByProject.Values.SelectMany(names => names)).Concat(reached)
                                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() } };
                        }
                        else
                        {
                            seeds.WholeProjects.UnionWith(seeds.DeclaredClassesByProject.Keys);
                            seeds.WholeProjects.UnionWith(seeds.HelperOnlyProjects);
                        }
                    }
                    wholeChangedTestProjects = seeds.WholeProjects;
                }
                var costInputs = _effectiveMode == AcceptanceSelectedExecutionMode.Enforce &&
                    input.Selection.Outcome == ReverseDependencySelectionOutcome.Resolved && lanes.Count > 0
                        ? readCosts?.Invoke() : null;
                if (costInputs is { Pool: { } pool, ModelInputs: null })
                    costInputs = costInputs with
                    {
                        ModelInputs = () => AcceptanceClassDurationHistoryStore.ReadModelInputs(worktreePath, pool.HistoryWindow, out _)
                    };
                _selectedClassMedians = costInputs?.ClassMedians;
                _plan = AcceptanceSelectedExecutionPlan.Create(changedFiles, input.Selection, lanes, input.Classes,
                    lanes.Where(lane => AcceptanceSelectedExecutionPlan.IsDefaultFloor(lane.Name))
                        .Select(lane => lane.Name).ToArray(), input.GuardClasses,
                    obligationSelectors ?? input.ObligationSelectors, Inventories, projectReachAvailable, SelectableInventories,
                    wholeChangedTestProjects, input.AssemblyScanReasons, input.SupportSelections, input.SupportProjectClasses,
                    costInputs, AcceptanceBuildSystemGatedClasses.SkippedLanes(engineSettings, input.Classes, lanes, changedFiles));
                IReadOnlyList<AcceptanceTestClassDescriptor> ReadProject(string project)
                {
                    try { return input.ProjectClasses?.Invoke(project) ?? []; }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return []; }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _plan = new(ReverseDependencySelectionOutcome.Unreadable,
                $"{ex.GetType().Name}: {ex.Message}", lanes, [], [], [], []);
            _classes = []; // An incomplete inventory cannot certify counts.
        }
        finally { _milliseconds = priorInputMilliseconds + timer.Elapsed.TotalMilliseconds; }
        return _actual = Applied ? _plan!.ExecutionLanes : lanes;
    }

    internal bool ExcludesLane(string name) => Applied &&
        _plan!.Lanes.Any(lane => lane.Name == name && lane.Disposition == "skipped");

    internal bool RepackedLane(string name) => Applied && _plan!.RepackedSourceLanes.Contains(name, StringComparer.Ordinal);

    internal (IReadOnlyList<Check> Checks, IReadOnlyList<AcceptanceTestLane> Lanes, IReadOnlyList<Check> Advisory,
        bool StructuralCoverageApplies, bool ChecksRewritten)? PrepareDispatch(
        IReadOnlyList<Check> effective, IReadOnlyList<Check>? scoped, IReadOnlyList<Check> deferred,
        IReadOnlyList<AcceptanceTestLane> lanes, IReadOnlyList<Check> required, bool structuralCoverageApplies,
        AcceptanceAttemptExecutionOwner owner, Func<string, IReadOnlyList<Check>> loadAdvisory)
    {
        var scopedNames = scoped?.Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
        var scopedDispatch = scopedNames is null ? effective : effective.Where(check =>
            !check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) || scopedNames.Contains(check.Name)).ToArray();
        var deferredNames = deferred.Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
        var executable = deferredNames.Count == 0 ? scopedDispatch : scopedDispatch.Where(check => !deferredNames.Contains(check.Name)).ToArray();
        var (checks, dispatchedLanes) = RemoveClassOverlap(executable, lanes, required, structuralCoverageApplies, owner.MainTreeReuse);
        var advisory = loadAdvisory(worktreePath);
        if (owner.MainShardClasses is not { } classes)
            return (checks, dispatchedLanes, advisory, structuralCoverageApplies, !ReferenceEquals(checks, executable));

        if (deferred.Count > 0 || RestrictToMainShard(checks, dispatchedLanes, classes) is not { } shard ||
            RestrictToMainShard(advisory, [], classes) is not { } shardAdvisory)
            return null;

        // Whole-suite structural coverage requires classes outside this attempt. Main verification
        // proves the supplied shard's coverage from its executed TRX rows instead.
        return (shard.Checks, shard.Lanes, shardAdvisory.Checks, false, true);
    }

    internal (IReadOnlyList<Check> Checks, IReadOnlyList<AcceptanceTestLane> Lanes) RemoveClassOverlap(
        IReadOnlyList<Check> dispatched, IReadOnlyList<AcceptanceTestLane> lanes, IReadOnlyList<Check> required,
        bool structuralCoverageApplies = false, AcceptanceMainTreeReuse? reuse = null)
    {
        var rewrites = new Dictionary<Check, (Check? Check, string[] Removed)>();
        var projects = dispatched.Where(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
            check.Project?.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) == true &&
            AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check) && check.FocusedEvidenceTokens.Count == 0)
            .GroupBy(check => NormalizePath(check.Project)!, StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects.Where(group => group.Skip(1).Any()))
        {
            var selections = project.Select(ClassSelection.TryCreate).OfType<ClassSelection>().ToArray();
            if (selections.Length < 2) continue;

            var inventory = ReadOverlapInventory(project.Key).Concat(selections.SelectMany(item => item.ExactClasses))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var owners = new Dictionary<string, List<ClassSelection>>(StringComparer.Ordinal);
            foreach (var selection in selections.OrderBy(item => item.Check.Advisory)
                // Structural coverage reads receipts from the canonical infrastructure partitions.
                .ThenByDescending(item => structuralCoverageApplies &&
                    lanes.Any(lane => IsExecutionLane(item.Check, item.Filter, lane)))
                .ThenBy(item => item.ExcludedTraits.Count)
                .ThenByDescending(item => required.Any(check => IsFocusedProjectDotnetCheck(check) &&
                    ProjectMatches(item.Check.Project!, check.Project!) && (item.Check.Name == check.Name ||
                        (IsFocusedReverseDependentInfrastructureCheck(check) &&
                         item.Check.Name.StartsWith(FocusedReverseDependentLaneSplitter.ShardNamePrefix, StringComparison.Ordinal)))))
                .ThenByDescending(item => item.Filter is not null && !item.Check.IsResolvedInfrastructureLane))
            {
                var removed = new List<(string Name, ClassSelection Owner)>();
                foreach (var name in inventory.Where(selection.Includes))
                {
                    if (!owners.TryGetValue(name, out var prior)) owners.Add(name, prior = []);
                    // Only executions that retained this class and cover all its rows can own it.
                    var owner = prior.FirstOrDefault(item => item.ExcludedTraits.IsSubsetOf(selection.ExcludedTraits));
                    if (owner is null) prior.Add(selection);
                    else removed.Add((name, owner));
                }
                if (removed.Count == 0) continue;

                var names = removed.Select(item => item.Name).ToArray();
                Check? rewritten;
                try { rewritten = selection.Exclude(names); }
                catch (InvalidOperationException) { continue; }
                rewrites.Add(selection.Check, (rewritten, names));
                foreach (var owner in removed.Select(item => item.Owner.Check).Distinct())
                {
                    var retained = rewrites.TryGetValue(owner, out var change)
                        ? change.Check ?? throw new InvalidOperationException($"Overlap owner '{owner.Name}' was removed.")
                        : owner;
                    // Remote eligibility checks every resource key spelling and the build-system constraint.
                    var addedKeys = selection.Check.ExclusiveResourceKeys.Except(retained.ExclusiveResourceKeys,
                        StringComparer.Ordinal).ToArray();
                    var requiresBuildSystemChange = retained.RequiresBuildSystemChange || selection.Check.RequiresBuildSystemChange;
                    if (addedKeys.Length > 0 || requiresBuildSystemChange != retained.RequiresBuildSystemChange)
                        rewrites[owner] = (RewriteOverlapCheck(retained,
                            resourceKeys: [.. retained.ExclusiveResourceKeys, .. addedKeys],
                            requiresBuildSystemChange: requiresBuildSystemChange), change.Removed ?? []);
                }
                if (rewritten is null) _emptiedChecks.Add(selection.Check);
                _overlapRemovals.AddRange(removed.Select(item =>
                    new AcceptanceClassOverlapRemoval(selection.Check.Project!, item.Name, selection.Check.Name, item.Owner.Check.Name)));
            }
        }
        if (rewrites.Count == 0) return ExcludePassedTreeClasses(dispatched, lanes, reuse);

        var updatedLanes = new List<AcceptanceTestLane>();
        var laneSelections = new Dictionary<string, (Check? Check, string[] Removed)>(StringComparer.Ordinal);
        foreach (var lane in lanes)
        {
            var entry = rewrites.FirstOrDefault(item => IsExecutionLane(item.Key,
                AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(item.Key.Arguments, []), lane));
            if (entry.Key is null) updatedLanes.Add(lane);
            else
            {
                if (entry.Value.Removed.Length > 0) laneSelections.Add(lane.Name, entry.Value);
                if (entry.Value.Check is { } kept)
                    updatedLanes.Add(lane with
                    {
                        Filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(kept.Arguments, [])!,
                        ExclusiveResourceKeys = kept.ExclusiveResourceKeys,
                        RequiresBuildSystemChange = kept.RequiresBuildSystemChange,
                        SelectedCosts = kept.SelectedCosts
                    });
            }
        }
        if (Applied)
            _plan = _plan! with
            {
                ExecutionLanes = updatedLanes,
                Lanes = _plan!.Lanes.Select(lane => laneSelections.TryGetValue(lane.Name, out var change)
                    ? UpdateSelection(lane, change) : lane).ToArray(),
                ProjectChecks = ProjectChecks.Select(entry =>
                {
                    var rewrite = rewrites.FirstOrDefault(item => item.Key.Name == entry.Name && ProjectMatches(item.Key.Project!, entry.Project));
                    return rewrite.Key is null || rewrite.Value.Removed.Length == 0 ? entry
                        : entry with { Lane = UpdateSelection(entry.Lane, rewrite.Value) };
                }).ToArray()
            };
        _actual = updatedLanes;
        return ExcludePassedTreeClasses(dispatched.Select(check => rewrites.TryGetValue(check, out var rewrite) ? rewrite.Check : check)
            .OfType<Check>().ToArray(), updatedLanes, reuse);
    }

    private static bool IsExecutionLane(Check check, string? filter, AcceptanceTestLane lane) =>
        check.IsResolvedInfrastructureLane && ProjectMatches(check.Project!, InfrastructureTestsProject) &&
        check.Name.EndsWith(": " + lane.Name, StringComparison.Ordinal) &&
        !check.Name.StartsWith(FocusedReverseDependentLaneSplitter.ShardNamePrefix, StringComparison.Ordinal) &&
        filter == lane.Filter;

    private (IReadOnlyList<Check> Checks, IReadOnlyList<AcceptanceTestLane> Lanes) ExcludePassedTreeClasses(
        IReadOnlyList<Check> checks, IReadOnlyList<AcceptanceTestLane> lanes, AcceptanceMainTreeReuse? reuse)
    {
        if (reuse is null) return (checks, lanes);
        var projects = checks.Where(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase))
            .GroupBy(check => NormalizePath(check.Project), StringComparer.OrdinalIgnoreCase).ToArray();
        // A solution-level check can execute classes from any project.
        if (projects.Any(project => project.Key?.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) != true))
            return (checks, lanes);

        var inventories = projects.ToDictionary(project => project.Key!, project => ReadOverlapInventory(project.Key!)
            .Where(reuse.PassedClasses.ContainsKey).ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        var uniqueClasses = inventories.Values.SelectMany(names => names).GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var rewrites = new Dictionary<Check, Check>();
        var updatedLanes = lanes.ToDictionary(lane => lane.Name, StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var selections = project.Select(check => AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check) &&
                check.FocusedEvidenceTokens.Count == 0 ? ClassSelection.TryCreate(check) : null).ToArray();
            if (selections.Any(selection => selection is null)) continue;
            foreach (var selection in selections.OfType<ClassSelection>())
            {
                var removed = inventories[project.Key!].Where(name => uniqueClasses.Contains(name) && selection.Includes(name))
                    .Order(StringComparer.Ordinal).ToArray();
                if (removed.Length == 0) continue;
                var rewritten = selection.Exclude(removed, keepEmpty: true)
                    ?? throw new InvalidOperationException("A main verification partition must retain its check identity.");
                rewrites.Add(selection.Check, rewritten);
                if (!_treeReusedClassesByProject.TryGetValue(project.Key!, out var reused))
                    _treeReusedClassesByProject.Add(project.Key!, reused = new(StringComparer.Ordinal));
                reused.UnionWith(removed);
                foreach (var lane in lanes.Where(lane => IsExecutionLane(selection.Check, selection.Filter, lane)))
                    updatedLanes[lane.Name] = lane with
                    {
                        Filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(rewritten.Arguments, [])!,
                        SelectedCosts = rewritten.SelectedCosts
                    };
            }
        }

        if (rewrites.Count == 0) return (checks, lanes);
        reuse.RecordExclusions(_treeReusedClassesByProject.Values.SelectMany(names => names).ToHashSet(StringComparer.Ordinal));
        return (checks.Select(check => rewrites.GetValueOrDefault(check, check)).ToArray(),
            lanes.Select(lane => updatedLanes[lane.Name]).ToArray());
    }

    internal const string MainShardSelectionUnavailable = "shard-selection-unavailable";

    internal (IReadOnlyList<Check> Checks, IReadOnlyList<AcceptanceTestLane> Lanes)? RestrictToMainShard(
        IReadOnlyList<Check> checks, IReadOnlyList<AcceptanceTestLane> lanes, IReadOnlySet<string> classes)
    {
        if (classes.Count == 0) return null;
        var rewrites = new Dictionary<Check, Check>();
        var narrowedLanes = lanes.ToDictionary(lane => lane.Name, StringComparer.Ordinal);
        var orderedClasses = classes.Order(StringComparer.Ordinal).ToArray();
        try
        {
            // Each name must translate to one exact selector before it can enter a filter.
            if (orderedClasses.Any(name => !AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(
                    "FullyQualifiedName=" + name).SequenceEqual(["--filter-class", name], StringComparer.Ordinal)))
                return null;

            foreach (var check in checks)
            {
                if (check.Type.Equals("crosswalk-test", StringComparison.OrdinalIgnoreCase)) return null;
                if (!check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase)) continue;
                if (check.Project?.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) != true ||
                    !AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check) ||
                    check.FocusedEvidenceTokens.Count > 0 || ClassSelection.TryCreate(check) is not { } selection)
                    return null;

                var narrowed = selection.KeepShardClasses(orderedClasses);
                rewrites.Add(check, narrowed);
                foreach (var lane in lanes.Where(lane => IsExecutionLane(check, selection.Filter, lane)))
                    narrowedLanes[lane.Name] = lane with
                    {
                        Filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(narrowed.Arguments, [])!,
                        AllowsEmptySelection = narrowed.AllowsEmptySelection,
                        SelectedCosts = narrowed.SelectedCosts
                    };
            }
        }
        catch (InvalidOperationException) { return null; }

        return (checks.Select(check => rewrites.GetValueOrDefault(check, check)).ToArray(),
            lanes.Select(lane => narrowedLanes[lane.Name]).ToArray());
    }

    internal IReadOnlySet<string>? ReadTreeReusedClasses(string project) =>
        _treeReusedClassesByProject.GetValueOrDefault(NormalizePath(project)!);

    private IEnumerable<string> ReadOverlapInventory(string project)
    {
        try
        {
            var inventory = ProjectMatches(project, InfrastructureTestsProject) && _classes.Count > 0 ? _classes :
                _input?.ProjectClasses?.Invoke(project) ??
                FocusedReverseDependentLaneSplitter.ReadProjectInventory(worktreePath, project, _sourceTexts);
            return inventory.Select(item => item.FullName);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return []; }
    }

    private static AcceptanceSelectedExecutionLane UpdateSelection(AcceptanceSelectedExecutionLane lane,
        (Check? Check, string[] Removed) rewrite) => lane with
    {
        Disposition = rewrite.Check is null ? "skipped" : "narrowed",
        Filter = rewrite.Check is { } kept ? AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(kept.Arguments, []) : null,
        SelectedClasses = lane.SelectedClasses.Except(rewrite.Removed, StringComparer.Ordinal).ToArray()
    };

    private static Check RewriteOverlapCheck(Check check, IReadOnlyList<string>? narrowedArguments = null,
        IReadOnlyList<string>? resourceKeys = null, bool? requiresBuildSystemChange = null,
        IReadOnlyList<string>? removedClasses = null)
    {
        // Dotnet checks cannot declare an environment. An absent environment must stay unset.
        check.ValidateEnvironment();
        return new()
        {
            Name = check.Name, Type = check.Type, Command = check.Command, Project = check.Project,
            Arguments = narrowedArguments ?? check.Arguments, Reports = check.Reports,
            Pattern = check.Pattern, FilePath = check.FilePath, TimeoutMinutes = check.TimeoutMinutes,
            Advisory = check.Advisory, Runner = check.Runner, EstimatedSerialSeconds = check.EstimatedSerialSeconds,
            ExclusiveResourceKeys = resourceKeys ?? check.ExclusiveResourceKeys,
            RequiresBuildSystemChange = requiresBuildSystemChange ?? check.RequiresBuildSystemChange,
            IsResolvedInfrastructureLane = narrowedArguments is not null || check.IsResolvedInfrastructureLane,
            AllowsEmptySelection = narrowedArguments is not null || check.AllowsEmptySelection,
            SelectedCosts = check.SelectedCosts?.Without(removedClasses ?? []),
            IsFocusedEvidenceSelection = check.IsFocusedEvidenceSelection, FocusedEvidenceTokens = check.FocusedEvidenceTokens,
            FocusedEvidenceSelections = check.FocusedEvidenceSelections, FocusedEvidenceMatchedClasses = check.FocusedEvidenceMatchedClasses
        };
    }

    internal void AddOverlapCoverageResults(List<AcceptanceCheckResult> results)
    {
        foreach (var check in _emptiedChecks)
        {
            var retained = _overlapRemovals.Where(removal => removal.RemovedFrom == check.Name &&
                    ProjectMatches(removal.Project, check.Project!)).Select(removal => removal.RetainedIn)
                .Distinct(StringComparer.Ordinal).ToArray();
            var evidence = retained.Select(name => results.FirstOrDefault(result => result.Name == name)).ToArray();
            if (evidence.Any(result => result is null)) continue;
            var failed = evidence.FirstOrDefault(result => result?.Passed == false);
            results.Add(new(check.Name, failed is null, failed is null ? 0 : failed.ExitCode, failed?.OutputTail,
                ResultSummary: $"covered by: {string.Join(", ", retained)}", CoveredBy: retained, Advisory: check.Advisory));
        }
    }

    private sealed record ClassSelection(Check Check, string? Filter, Func<string, bool> Includes,
        IReadOnlySet<string> ExcludedTraits, string[] ExactClasses, bool ExactOnly)
    {
        internal static ClassSelection? TryCreate(Check check)
        {
            try
            {
                var filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(check.Arguments, []);
                var arguments = (check.IsResolvedInfrastructureLane
                    ? AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(filter ?? "")
                    : AcceptanceCheckCommandBuilder.TranslateMtpFilter(filter ?? "")).Chunk(2).ToArray();
                var included = arguments.Where(pair => pair[0] == "--filter-class").Select(pair => pair[1]).ToArray();
                var exact = included.Where(name => !name.Contains('*')).ToArray();
                var excludedTraits = arguments.Where(pair => pair[0] == "--filter-not-trait")
                    .Select(pair => pair[1]).ToHashSet(StringComparer.Ordinal);
                if (AcceptanceCheckCommandBuilder.NeedsUnattendedHostIntegrationExclusion(check))
                    excludedTraits.Add("Category=HostIntegration");
                return new(check, filter, AcceptanceLaneMembership.CreateClassMatcher(new(check.Name, filter ?? "")),
                    excludedTraits, exact, exact.Length > 0 && exact.Length == included.Length);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { return null; }
        }

        internal Check? Exclude(string[] removed, bool keepEmpty = false)
        {
            var tokens = (Filter ?? "").Split(['&', '|'], StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Trim().Trim('(', ')').Trim()).Where(token => token.Length > 0).ToArray();
            var remaining = ExactClasses.Where(Includes).Except(removed, StringComparer.Ordinal).ToArray();
            if (ExactOnly && remaining.Length == 0 && !keepEmpty) return null;

            var filter = ExactOnly && remaining.Length > 0
                ? "(" + string.Join('|', remaining.Select(name => "FullyQualifiedName=" + name)) + ")" +
                    string.Concat(tokens.Where(token => token.Contains('!')).Select(token => "&" + token))
                : (string.IsNullOrWhiteSpace(Filter) ? "" : "(" + Filter + ")&") +
                    string.Join('&', removed.Select(name => "FullyQualifiedName!=" + name));
            return RewriteFilter(filter, removed);
        }

        internal Check KeepShardClasses(string[] planned)
        {
            var kept = planned.Where(Includes).ToArray();
            // Keep the scheduled check identity even when its intersection with the shard is empty.
            var filter = kept.Length == 0
                ? $"FullyQualifiedName={planned[0]}&FullyQualifiedName!={planned[0]}"
                : string.Join('|', kept.Select(name => "FullyQualifiedName=" + name)) +
                    string.Concat(ExcludedTraits.Order(StringComparer.Ordinal).Select(trait => "&" + trait.Replace("=", "!=")));
            return RewriteFilter(filter, ExactClasses.Except(kept, StringComparer.Ordinal).ToArray());
        }

        private Check RewriteFilter(string filter, string[] removed)
        {
            _ = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(filter).ToArray();
            var arguments = Check.Arguments.ToList();
            var filterIndex = arguments.FindLastIndex(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase));
            if (filterIndex < 0) arguments.AddRange(["--filter", filter]);
            else arguments[filterIndex + 1] = filter;
            return RewriteOverlapCheck(Check, narrowedArguments: arguments.ToArray(), removedClasses: removed);
        }
    }

    internal AcceptanceGateLanePlan Observe(AcceptanceGateLanePlan observation)
    {
        if (_overlapRemovals.Count > 0)
            observation = observation with { ClassOverlapRemovals = _overlapRemovals.ToArray() };
        if (mode == AcceptanceSelectedExecutionMode.Off)
            return observation with { SelectedExecution = AcceptanceSelectedExecutionRecord.Disabled };
        var shadow = _effectiveMode == AcceptanceSelectedExecutionMode.Shadow;
        var proposed = _plan?.Lanes ?? [];
        var kept = proposed.SelectMany(lane => lane.SelectedClasses)
            .Concat(_overlapRemovals.Select(removal => removal.ClassName)).Distinct(StringComparer.Ordinal).ToArray();
        var original = proposed.SelectMany(lane => lane.SelectedClasses.Concat(lane.SkippedClasses))
            .Distinct(StringComparer.Ordinal).ToArray();
        var scheduled = _actual.Where(lane => observation.Scheduled.Contains(lane.Name, StringComparer.Ordinal)).ToArray();
        var executed = CountExecuted(scheduled, observation.Scheduled);
        var skipped = original.Except(kept, StringComparer.Ordinal).Count();
        var proposedExecuted = _plan?.HasPlan == true ? kept.Concat(ProjectChecks.SelectMany(entry => entry.Lane.SelectedClasses))
            .Distinct(StringComparer.Ordinal).Count() : (int?)null;
        var record = new AcceptanceSelectedExecutionRecord(_effectiveMode.ToString(), _plan?.HasPlan == true ? "plan" : "full-gate",
            _plan?.Outcome.ToString(), _plan?.FullGateReason, _plan?.FloorLanes ?? [], _plan?.GuardClasses ?? [],
            _plan?.ObligationClasses ?? [],
            proposed.Concat(ProjectChecks.Select(entry => entry.Lane)).Select(lane => lane with
            {
                LaneSkipReason = lane.LaneSkipReason ?? (lane.Disposition == "skipped" ? shadow
                    ? AcceptanceGateLaneSkip.ShadowLaneNotSelected : AcceptanceGateLaneSkip.LaneNotSelected : null),
                ClassSkipReason = lane.ClassSkipReason ?? (lane.SkippedClasses.Count > 0 ? shadow
                    ? AcceptanceGateLaneSkip.ShadowClassNotSelected : AcceptanceGateLaneSkip.ClassNotSelected : null)
            }).ToArray(), executed, Applied ? skipped : 0,
            proposedExecuted, _plan?.HasPlan == true ? skipped : null,
            _milliseconds, Applied, Applied,
            mode == AcceptanceSelectedExecutionMode.Enforce && suspension is not null ? "suspended-by-backstop-miss" : null,
            mode == AcceptanceSelectedExecutionMode.Enforce ? suspension?.MissId : null)
        {
            MethodFormResolutions = _plan?.MethodFormResolutions ?? [],
            UnresolvedObligationSelectors = _plan?.UnresolvedObligationSelectors ?? [],
            SelectedLanePredictions = _plan?.SelectedLanePredictions is { Count: > 0 } predictions ? predictions : null,
            WholeProjectCoverage = _plan?.WholeProjectCoverage is { Count: > 0 } covered ? covered : null,
            AssemblyScanReasons = _plan?.AssemblyScanReasons is { Count: > 0 } reasons ? reasons : null,
            SupportSelections = _plan?.SupportSelections is { Count: > 0 } support ? support : null
        };
        return observation with { SelectedExecution = record };
    }

    private int? CountExecuted(IReadOnlyList<AcceptanceTestLane> scheduled, IReadOnlyList<string> scheduledChecks)
    {
        if (_classes.Count == 0) return null;
        try
        {
            var membership = scheduled.Select(AcceptanceLaneMembership.CreateClassMatcher).ToArray();
            var infrastructure = _classes.Where(item => membership.Any(includes => includes(item.FullName)))
                .Select(item => item.FullName);
            // Shadow records the proposed filter, but the scheduled project check still runs in full.
            var project = ProjectChecks.Where(entry => scheduledChecks.Contains(entry.Name, StringComparer.Ordinal))
                .SelectMany(entry => Applied ? entry.Lane.SelectedClasses : entry.Lane.SelectedClasses.Concat(entry.Lane.SkippedClasses));
            return infrastructure.Concat(project).Concat(_overlapRemovals.Select(removal => removal.ClassName))
                .Distinct(StringComparer.Ordinal).Count();
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            // An unsupported baseline filter cannot turn observation into an execution failure.
            return null;
        }
    }
}
