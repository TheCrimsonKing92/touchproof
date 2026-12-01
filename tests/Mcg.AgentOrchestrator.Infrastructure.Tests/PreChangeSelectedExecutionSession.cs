using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// One attempt owns one computation. Identity calculation and Off execution never read selection inputs.
internal sealed class PreChangeSelectedExecutionSession(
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
    private IReadOnlyList<AcceptanceTestClassDescriptor> _classes = [];
    private IReadOnlyList<AcceptanceTestLane> _actual = [];
    private double _milliseconds;

    internal static async Task<PreChangeSelectedExecutionSession> CreateAsync(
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
    internal Func<IReadOnlyList<AcceptanceTestLane>, IReadOnlyList<AcceptanceWholeProjectCheck>, IReadOnlyList<AcceptanceTestLane>>? GateTransform =>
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
                PreChangeImpactSelectionReader.ReadLive(worktreePath, changes, engineSettings, integrationBranch, _sourceTexts))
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

    internal IReadOnlyList<AcceptanceTestLane> Transform(IReadOnlyList<AcceptanceTestLane> lanes) => Transform(lanes, []);

    internal IReadOnlyList<AcceptanceTestLane> Transform(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceWholeProjectCheck> wholeProjectChecks)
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
                            PreChangeSelectionReference.Read(worktreePath, productionSources,
                                bypassCache: true, propagateShippingSourceReach: true, sourceTexts: _sourceTexts,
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
                                PreChangeSelectionReference.Read(worktreePath, seeds.MappedSources.ToArray(),
                                    bypassCache: true, propagateShippingSourceReach: true, sourceTexts: _sourceTexts,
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
                        else seeds.WholeProjects.UnionWith(seeds.DeclaredClassesByProject.Keys);
                    }
                    wholeChangedTestProjects = seeds.WholeProjects;
                }
                _plan = AcceptanceSelectedExecutionPlan.Create(changedFiles, input.Selection, lanes, input.Classes,
                    lanes.Where(lane => AcceptanceSelectedExecutionPlan.IsDefaultFloor(lane.Name))
                        .Select(lane => lane.Name).ToArray(), input.GuardClasses,
                    obligationSelectors ?? input.ObligationSelectors, Inventories, projectReachAvailable, SelectableInventories,
                    wholeChangedTestProjects, input.AssemblyScanReasons, input.SupportSelections, input.SupportProjectClasses);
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

    internal AcceptanceGateLanePlan Observe(AcceptanceGateLanePlan observation)
    {
        if (mode == AcceptanceSelectedExecutionMode.Off)
            return observation with { SelectedExecution = AcceptanceSelectedExecutionRecord.Disabled };
        var shadow = _effectiveMode == AcceptanceSelectedExecutionMode.Shadow;
        var proposed = _plan?.Lanes ?? [];
        var kept = proposed.SelectMany(lane => lane.SelectedClasses).Distinct(StringComparer.Ordinal).ToArray();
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
                LaneSkipReason = lane.Disposition == "skipped" ? shadow
                    ? AcceptanceGateLaneSkip.ShadowLaneNotSelected : AcceptanceGateLaneSkip.LaneNotSelected : null,
                ClassSkipReason = lane.SkippedClasses.Count > 0 ? shadow
                    ? AcceptanceGateLaneSkip.ShadowClassNotSelected : AcceptanceGateLaneSkip.ClassNotSelected : null
            }).ToArray(), executed, Applied ? skipped : 0,
            proposedExecuted, _plan?.HasPlan == true ? skipped : null,
            _milliseconds, Applied, Applied,
            mode == AcceptanceSelectedExecutionMode.Enforce && suspension is not null ? "suspended-by-backstop-miss" : null,
            mode == AcceptanceSelectedExecutionMode.Enforce ? suspension?.MissId : null)
        {
            MethodFormResolutions = _plan?.MethodFormResolutions ?? [],
            UnresolvedObligationSelectors = _plan?.UnresolvedObligationSelectors ?? [],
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
            return infrastructure.Concat(project).Distinct(StringComparer.Ordinal).Count();
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            // An unsupported baseline filter cannot turn observation into an execution failure.
            return null;
        }
    }
}
