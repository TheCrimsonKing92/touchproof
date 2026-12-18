using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Provenance = Mcg.AgentOrchestrator.App.Orchestration.PreTesterChangedFileGuardClasses.Provenance;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Adapts shipping-source dependency evidence independently of the planner's Core-only policy.
internal static class PreTesterReverseDependencySelections
{
    // Historical resolver replays read this default by reflection.
    private const string Project = DeclaredTestProjectCatalog.InfrastructurePath;

    internal static string[] ShippingSourcePaths(IReadOnlyList<string> changedPaths) =>
        RepositoryChangeClassifier.Classify(changedPaths.Select(PreTesterChangedFileGuardClasses.Normalize))
            .Files.Where(file => file.Categories.Contains(RepositoryChangeCategory.Source) && !file.IsGeneratedArtifact &&
                file.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase))
            .Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static (IReadOnlyList<FindingEvidenceSelection> Selections, IReadOnlyList<Provenance> Provenance) Select(
        string worktreePath, IReadOnlyList<string> changedPaths, Action<string>? progress = null,
        Func<string, IReadOnlyList<string>, RepositoryRecheckTestSelection>? selector = null,
        Func<IReadOnlyList<string>, ReverseDependencyEvidenceCostRule.Decision>? costDecision = null,
        PreTesterReverseDependencyObservation.Tick? resolverTick = null,
        PreTesterReverseDependencyObservation.Boundary? resolverBoundary = null)
    {
        var paths = ShippingSourcePaths(changedPaths);
        if (paths.Length == 0) return ([], []);
        if (paths.Any(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(worktreePath, path))))
        {
            Degraded("non-source-or-missing-path");
            return ([], []);
        }
        var sourceTexts = new SelectionSourceTexts();
        RepositoryRecheckTestSelection result;
        try
        {
            result = Measure("read-selection", () => selector is null
                ? RepositoryRecheckTestSelection.Read(worktreePath, paths, sourceTexts)
                : selector(worktreePath, paths));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Degraded("reader-unavailable:" + error.GetType().Name);
            return ([], []);
        }
        if (!result.Resolved)
        {
            Degraded(result.Reason ?? "selection-not-resolved");
            return ([], []);
        }
        if (result.TestClasses.Count == 0) return ([], []);

        var ordinal = resolverBoundary is null ? null : resolverTick?.Enter();
        var projectClasses = result.TestClassesByProject ??
            new Dictionary<string, IReadOnlyList<string>> { [Project] = result.TestClasses };
        var validation = Measure("resolve-class-names", () => projectClasses.Select(pair =>
        {
            var inventory = ReadClassNameInventory(worktreePath, sourceTexts, pair.Key);
            return (Project: pair.Key, Names: pair.Value, Inventory: inventory,
                Unresolved: FirstUnresolvedClass(pair.Value, inventory));
        }).ToArray());
        var firstUnresolved = Array.FindIndex(validation, project => project.Unresolved is not null);
        var unresolvedName = firstUnresolved < 0 ? null : validation[firstUnresolved].Unresolved;
        var selected = CompleteSelection(result.TestClasses, unresolvedName, paths, progress ?? Console.WriteLine,
            costDecision ?? ReadCostDecision, out var decision, projectClasses);
        if (ordinal.HasValue)
        {
            var observed = firstUnresolved < 0 ? validation : [validation[firstUnresolved]];
            for (var index = 0; index < observed.Length && ordinal is { } entered; index++)
            {
                var project = observed[index];
                resolverTick!.Record(entered, resolverBoundary!, project.Project, project.Names,
                    project.Inventory, paths, project.Unresolved, decision);
                if (index + 1 < observed.Length)
                    ordinal = resolverTick.Enter();
            }
        }
        return selected;

        void Degraded(string reason) => (progress ?? Console.WriteLine)(
            $"PRE_TESTER_GUARD_SELECTED class=none kind=reverse-dependency-degraded reason={reason} path={paths[0]}");

        ReverseDependencyEvidenceCostRule.Decision ReadCostDecision(IReadOnlyList<string> selectedClasses)
        {
            var inputs = ReverseDependencyEvidenceCostHistory.Read(worktreePath,
                HostLedgerStateDirectory.Resolve(worktreePath), selectedClasses, changedPaths, sourceTexts: sourceTexts);
            var evaluated = ReverseDependencyEvidenceCostRule.Evaluate(
                inputs.SelectionSeconds, inputs.FullGateSeconds, inputs.FailureRate);
            return inputs.UnavailableReason is { } reason
                ? evaluated with { Line = $"{evaluated.Line} input_unavailable={reason.Replace('\r', ' ').Replace('\n', ' ')}" }
                : evaluated;
        }
    }

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ReadClassNameInventory(
        string worktreePath, SelectionSourceTexts sourceTexts, string project = Project)
    {
        try
        {
            return AcceptanceTestClassSourceScanner.ScanProjectForClassNameResolution(worktreePath, project, sourceTexts);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Resolve the entire contribution before emitting success or creating any obligation.
    internal static string? FirstUnresolvedClass(
        IReadOnlyList<string> names, IEnumerable<AcceptanceTestClassDescriptor> inventory)
    {
        if (names.Count == 0)
        {
            // Preserve the reverse-dependency resolver's full inventory traversal for empty requests.
            foreach (var _ in inventory) { }
            return null;
        }

        var uniqueMatches = UniqueClassMatches(names, inventory);
        for (var i = 0; i < uniqueMatches.Length; i++)
            if (!uniqueMatches[i])
                return names[i];
        return null;
    }

    internal static bool[] UniqueClassMatches(
        IReadOnlyList<string> names, IEnumerable<AcceptanceTestClassDescriptor> inventory)
    {
        if (names.Count == 0) return [];

        var counts = new Dictionary<string, int>(names.Count, StringComparer.Ordinal);
        foreach (var name in names)
            counts.TryAdd(name, 0);

        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var item in inventory)
        {
            var suffix = item.FullName.AsSpan();
            while (true)
            {
                if (lookup.TryGetValue(suffix, out var count) && count < 2)
                    lookup[suffix] = count + 1;

                var dot = suffix.IndexOf('.');
                if (dot < 0) break;
                suffix = suffix[(dot + 1)..];
            }
        }

        var uniqueMatches = new bool[names.Count];
        for (var i = 0; i < uniqueMatches.Length; i++)
            uniqueMatches[i] = counts[names[i]] == 1;
        return uniqueMatches;
    }

    internal static (IReadOnlyList<FindingEvidenceSelection> Selections, IReadOnlyList<Provenance> Provenance)
        CompleteSelection(IReadOnlyList<string> names, string? unresolved, IReadOnlyList<string> paths,
            Action<string> progress, Func<IReadOnlyList<string>, ReverseDependencyEvidenceCostRule.Decision> costDecision,
            out ReverseDependencyEvidenceCostRule.Decision? evaluatedCost,
            IReadOnlyDictionary<string, IReadOnlyList<string>> classesByProject)
    {
        if (unresolved is not null)
        {
            evaluatedCost = null;
            progress($"PRE_TESTER_GUARD_SELECTED class={unresolved} kind=reverse-dependency-unresolved reason=class-match-not-unique path={paths[0]}");
            return ([], []);
        }

        var classes = names.Distinct(StringComparer.Ordinal).ToArray();
        var decision = Measure("evaluate-cost-rule", () => costDecision(classes));
        evaluatedCost = decision;
        if (!decision.Run)
        {
            progress($"PRE_TESTER_GUARD_SELECTED class=none kind=reverse-dependency-skipped-cost {decision.Line}");
            return ([], []);
        }
        var selections = classesByProject.SelectMany(pair => pair.Value.Distinct(StringComparer.Ordinal).Select(name =>
            new FindingEvidenceSelection(GoalAcceptanceVerifier.ProjectLabel(pair.Key), name))).ToArray();
        return (selections, selections.SelectMany(selection => paths.Select(path =>
            new Provenance(selection.TestClass, "reverse-dependency", path))).ToArray());
    }

    private static T Measure<T>(string part, Func<T> action) =>
        ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-reverse-dependency-" + part,
            () => SelectionFileReadProbe.InPart(part, action));

    internal static IEnumerable<FindingEvidenceSelection> RecordedSelections(IReadOnlyList<string> selections)
    {
        var labels = DeclaredTestProjectCatalog.Default.InfrastructureFallbackProjects
            .Select(project => GoalAcceptanceVerifier.ProjectLabel(project.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var selection in selections)
        {
            var parts = selection.Split(':', 2);
            if (parts.Length == 2 && labels.Contains(parts[0]))
                yield return new(parts[0], parts[1]);
        }
    }
}
