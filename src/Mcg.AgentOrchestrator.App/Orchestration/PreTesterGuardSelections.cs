using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns guard augmentation, resume membership, and changed-file guard attribution together.
internal sealed class PreTesterGuardSelections
{
    private readonly DeveloperDeferredTestSelection _changedFileGuards;
    private readonly IReadOnlyList<FindingEvidenceSelection> _guardSelections;
    private readonly IReadOnlyList<FindingEvidenceSelection> _cliSelections;
    private readonly IReadOnlyList<FindingEvidenceSelection> _coupledSelections;
    private readonly IReadOnlyList<FindingEvidenceSelection> _reverseDependencySelections;
    private readonly bool _hasShippingSourceChanges;
    private readonly bool _hasLaunchBudgetTrigger;
    internal IReadOnlyList<FindingEvidenceSelection> Selections { get; }
    internal required PreTesterSelectionTiers Tiers { get; init; }
    internal IReadOnlyList<string> NotRun => _changedFileGuards.NotRun;

    private PreTesterGuardSelections(DeveloperDeferredTestSelection changedFileGuards,
        IReadOnlyList<FindingEvidenceSelection> selections, IReadOnlyList<FindingEvidenceSelection> cliSelections,
        IReadOnlyList<FindingEvidenceSelection> coupledSelections,
        IReadOnlyList<FindingEvidenceSelection> reverseDependencySelections, bool hasShippingSourceChanges,
        bool hasLaunchBudgetTrigger)
    {
        _changedFileGuards = changedFileGuards;
        _guardSelections = selections;
        Selections = selections.Concat(cliSelections).Concat(coupledSelections).Distinct().ToArray();
        _cliSelections = cliSelections;
        _coupledSelections = coupledSelections;
        _reverseDependencySelections = reverseDependencySelections;
        _hasShippingSourceChanges = hasShippingSourceChanges;
        _hasLaunchBudgetTrigger = hasLaunchBudgetTrigger;
    }

    internal static PreTesterGuardSelections Create(PreTesterChangedFileGuardClasses cache,
        string worktreePath, IReadOnlyList<string> changedPaths, string mainRevision,
        Action<string>? progress = null, AcceptanceGateEngineSettings? settings = null,
        IReadOnlyList<string>? priorSelections = null,
        Func<string, string, IReadOnlyList<string>?>? structuralPathReader = null,
        Func<string, IReadOnlyList<string>, RepositoryRecheckTestSelection>? reverseDependencySelector = null,
        Func<IReadOnlyList<string>, ReverseDependencyEvidenceCostRule.Decision>? reverseDependencyCostDecision = null,
        PreTesterReverseDependencyObservation.Tick? resolverTick = null,
        PreTesterReverseDependencyObservation.Boundary? resolverBoundary = null,
        Func<string, string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?>? structuralEditDiffReader = null)
    {
        var (changedFileGuards, provenance) = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-changed-file-guards",
            () => cache.SelectWithProvenance(worktreePath, changedPaths, mainRevision));
        foreach (var selection in changedFileGuards.Selections)
        {
            var guard = provenance.Single(item => item.Class == selection.TestClass);
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class={guard.Class} kind={guard.Kind} path={guard.Path}");
        }
        var cli = priorSelections is null
            ? ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-cli-surface",
                () => PreTesterCliSurfaceSelections.Select(worktreePath, changedPaths, settings))
            : (Selections: (IReadOnlyList<FindingEvidenceSelection>)[],
                Provenance: (IReadOnlyList<PreTesterChangedFileGuardClasses.Provenance>)[]);
        foreach (var reason in cli.Provenance)
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class={reason.Class} kind={reason.Kind} path={reason.Path}");
        var coupled = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-coupled-class", () =>
        {
            var structuralPaths = changedPaths.Any(PreTesterLiveTreeStructuralSelections.IsTreePath)
                ? (structuralPathReader ?? PreTesterCoupledClassSelections.ReadStructuralPaths)(worktreePath, mainRevision)
                : [];
            var existing = PreTesterCoupledClassSelections.Select(worktreePath, changedPaths, settings, progress, structuralPaths);
            var edited = PreTesterLiveTreeStructuralSelections.SelectEdited(worktreePath, changedPaths, structuralPaths,
                settings, mainRevision, progress, structuralEditDiffReader);
            return (Selections: existing.Selections.Concat(edited.Selections),
                Provenance: existing.Provenance.Concat(edited.Provenance));
        });
        foreach (var reason in coupled.Provenance)
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class={reason.Class} kind={reason.Kind} path={reason.Path}");
        var reverse = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-reverse-dependency",
            () => PreTesterReverseDependencySelections.Select(worktreePath, changedPaths, progress,
                reverseDependencySelector, reverseDependencyCostDecision, resolverTick, resolverBoundary));
        foreach (var reason in reverse.Provenance)
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class={reason.Class} kind={reason.Kind} path={reason.Path}");
        var (alwaysRun, launchBudget) = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-always-run", () =>
            (PreTesterAlwaysRunGuardTestClasses.Select(worktreePath),
             PreTesterLaunchBudgetGuardClasses.Select(worktreePath, changedPaths)));
        foreach (var selection in launchBudget.Selections)
            (progress ?? Console.WriteLine)(
                $"PRE_TESTER_GUARD_SELECTED class={selection.TestClass} kind=launch-budget path={launchBudget.TriggerPath}");
        var testSource = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-test-source",
            () => PreTesterTestSourceGuardClasses.Select(worktreePath, changedPaths).ToArray());
        const string structuralKind = "live-tree-structural";
        var structural = coupled.Provenance.Where(reason => reason.Kind == structuralKind)
            .Select(reason => reason.Class).ToHashSet(StringComparer.Ordinal);
        var blanket = testSource.Select(item => item.TestClass).Concat(structural).ToHashSet(StringComparer.Ordinal);
        var bound = alwaysRun.Concat(launchBudget.Selections).Concat(changedFileGuards.Selections)
            .Concat(cli.Selections).Concat(reverse.Selections).Select(item => item.TestClass)
            .Concat(coupled.Selections.Select(item => item.TestClass).Where(name => !structural.Contains(name)))
            .Concat(coupled.Provenance.Where(reason => reason.Kind != structuralKind).Select(reason => reason.Class))
            .ToHashSet(StringComparer.Ordinal);
        return new(changedFileGuards, alwaysRun.Concat(launchBudget.Selections).Concat(testSource)
            .Concat(changedFileGuards.Selections).ToArray(), cli.Selections,
            coupled.Selections.Concat(reverse.Selections).Distinct().ToArray(), reverse.Selections,
            PreTesterReverseDependencySelections.ShippingSourcePaths(changedPaths).Length != 0,
            launchBudget.TriggerPath is not null) { Tiers = new(bound, blanket) };
    }

    internal static string ReadMainRevision(string worktreePath, OrchestratorWorkspace? workspace)
    {
        // Delegate-only driver fixtures have no workspace or integration ref to resolve.
        if (workspace is null) return "fixture-main-revision";
        return CandidateMergeBaseResolver.TryResolve(worktreePath, workspace.IntegrationBranch, out var revision)
            ? revision
            : throw new InvalidDataException("Pre-Tester changed-file guards could not resolve the candidate merge base.");
    }

    internal DeveloperDeferredTestSelection NormalizeWithNotRun(AcceptanceGateEngineSettings settings)
    {
        return DeveloperDeferredTestSelectionNormalization.Normalize(new(Selections, NotRun), settings);
    }

    internal DeveloperDeferredTestSelection Augment(DeveloperDeferredTestSelection declaration,
        AcceptanceGateEngineSettings settings, PreTesterEvidenceEntry? prior,
        Func<FindingEvidenceSelection, string> format)
    {
        var selected = declaration.Selections.ToList();
        var notRun = declaration.NotRun.ToList();
        var started = prior?.Outcome == "started";
        var normalizedGuards = DeveloperDeferredTestSelectionNormalization.Normalize(new(_guardSelections, NotRun), settings);
        notRun.AddRange(normalizedGuards.NotRun.Where(name => prior?.Outcome != "started" ||
            prior.NotRun.Contains(name, StringComparer.Ordinal)));
        selected.AddRange(normalizedGuards.Selections);
        var normalizedCli = DeveloperDeferredTestSelectionNormalization.Normalize(new(_cliSelections, []), settings);
        // CLI discovery belongs to creation; restore its recorded block before coupled selections.
        selected.AddRange(started ? PreTesterCliSurfaceSelections.RecordedSelections(prior!.Selections) : normalizedCli.Selections);
        // Retain project identity for rejected CLI obligations, so resume need not rediscover their origin.
        notRun.AddRange(started ? PreTesterCliSurfaceSelections.RecordedSelections(prior!.NotRun).Select(format) :
            normalizedCli.NotRun.Select(name => format(new FindingEvidenceSelection(
                GoalAcceptanceVerifier.ProjectLabel(PreTesterCliSurfaceSelections.Project), name))));
        var normalizedCoupled = DeveloperDeferredTestSelectionNormalization.Normalize(new(_coupledSelections, []), settings);
        selected.AddRange(normalizedCoupled.Selections);
        notRun.AddRange(normalizedCoupled.NotRun.Where(name => prior?.Outcome != "started" ||
            prior.NotRun.Contains(name, StringComparer.Ordinal)));
        // Recordings don't identify reverse-dependency provenance. Keep their Infrastructure block authoritative
        // when dependency recomputation returns fewer classes or becomes unavailable.
        if (started && _hasShippingSourceChanges)
            selected.AddRange(PreTesterReverseDependencySelections.RecordedSelections(prior!.Selections));
        return new(RetainStartedSelections(selected,
            prior?.Outcome == "started" ? prior.Selections : null, format), notRun);
    }

    internal static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned) CreateForRequest(
        PreTesterChangedFileGuardClasses cache, string worktreePath, IReadOnlyList<string> changedPaths,
        string mainRevision, DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings,
        PreTesterEvidenceEntry? prior, Func<FindingEvidenceSelection, string> format, Action<PreTesterEvidenceEntry, string> record,
        PreTesterReverseDependencyObservation.Tick? resolverTick = null,
        PreTesterReverseDependencyObservation.Boundary? resolverBoundary = null)
    {
        PreTesterGuardSelections CreateForPrior(PreTesterEvidenceEntry? entry) => Create(cache, worktreePath,
            changedPaths, mainRevision, settings: settings,
            priorSelections: entry?.Outcome == "started" ? entry.Selections : null,
            resolverTick: resolverTick, resolverBoundary: resolverBoundary);
        var guards = CreateForPrior(prior);
        var augmented = guards.Augment(declaration, settings, prior, format);
        var abandoned = false;
        if (prior?.Outcome == "started")
            augmented = ReconcileStarted(prior, augmented.Selections, augmented.NotRun,
                format, PreTesterStartedEvidence.DriftProgress(prior.ReceiptId), record,
                () =>
                {
                    guards = CreateForPrior(null);
                    return guards.Augment(declaration, settings, null, format);
                }, out abandoned);
        return (guards, augmented, abandoned);
    }

    internal static DeveloperDeferredTestSelection ReconcileStarted(PreTesterEvidenceEntry prior,
        IReadOnlyList<FindingEvidenceSelection> recomputed, IReadOnlyList<string> notRun,
        Func<FindingEvidenceSelection, string> format, Action<string> progress,
        Action<string> record, Func<DeveloperDeferredTestSelection> rebuild, out bool abandoned)
        => ReconcileStarted(prior, recomputed, notRun, format, progress,
            (_, message) => record(message), rebuild, out abandoned);

    internal static DeveloperDeferredTestSelection ReconcileStarted(PreTesterEvidenceEntry prior,
        IReadOnlyList<FindingEvidenceSelection> recomputed, IReadOnlyList<string> notRun,
        Func<FindingEvidenceSelection, string> format, Action<string> progress,
        Action<PreTesterEvidenceEntry, string> record, Func<DeveloperDeferredTestSelection> rebuild, out bool abandoned)
    {
        abandoned = false;
        var malformed = prior.Selections.Where(name => !name.Contains(':')).ToArray();
        if (malformed.Length > 0)
        {
            progress($"PRE_TESTER_STARTED_ENTRY_MALFORMED receipt={prior.ReceiptId} " +
                $"malformed={string.Join(",", malformed)} abandoned_reason=malformed-selection-name");
            abandoned = PreTesterStartedEvidence.TryAbandon(prior, PreTesterStartedEvidence.MalformedSelectionName, record);
            return rebuild();
        }
        var names = recomputed.Select(format).ToArray();
        var missing = prior.Selections.Except(names, StringComparer.OrdinalIgnoreCase).ToArray();
        var added = names.Except(prior.Selections, StringComparer.OrdinalIgnoreCase).ToArray();
        var notRunMissing = prior.NotRun.Except(notRun, StringComparer.Ordinal).ToArray();
        var notRunAdded = notRun.Except(prior.NotRun, StringComparer.Ordinal).ToArray();
        if (missing.Length + added.Length + notRunMissing.Length + notRunAdded.Length != 0)
        {
            static string List(string[] items) => items.Length == 0 ? "<none>" : string.Join(",", items);
            var detail = $"missing={List(missing)} added={List(added)} " +
                $"not_run_missing={List(notRunMissing)} not_run_added={List(notRunAdded)}";
            progress($"PRE_TESTER_STARTED_SELECTION_DRIFT receipt={prior.ReceiptId} {detail}");
        }

        // Equality ignores order, casing and duplicates; request identity retains the exact recording.
        var recorded = prior.Selections.Select(name =>
        {
            var separator = name.IndexOf(':');
            return new FindingEvidenceSelection(name[..separator], name[(separator + 1)..]);
        }).ToArray();
        return new(recorded, prior.NotRun);
    }

    internal FindingEvidenceSelection[] RetainStartedSelections(
        IEnumerable<FindingEvidenceSelection> selected, IReadOnlyList<string>? priorSelections,
        Func<FindingEvidenceSelection, string> format)
    {
        // Legacy declarations name the umbrella project. Its executor routes these same classes
        // to CLI; canonicalize that overlap before normal duplicate elimination.
        if (priorSelections is null)
            selected = selected.Select(UseCliProject);
        else
        {
            var cli = PreTesterCliSurfaceSelections.RecordedSelections(priorSelections).ToArray();
            selected = selected.Select(selection => priorSelections.Contains(format(selection), StringComparer.OrdinalIgnoreCase)
                ? selection : UseCliProject(selection, cli));
        }
        // Pre-change attempts keep their original request identity and per-class TRX obligation.
        return selected.DistinctBy(format).Where(selection => priorSelections is null ||
            (_hasLaunchBudgetTrigger && PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass)) ||
            !(PreTesterAlwaysRunGuardTestClasses.ContainsClass(selection.TestClass) ||
              PreTesterTestSourceGuardClasses.ContainsClass(selection.TestClass) ||
              PreTesterChangedFileGuardClasses.ContainsClass(_changedFileGuards.Selections, selection.TestClass) ||
              _coupledSelections.Any(item => format(item).Equals(format(selection), StringComparison.OrdinalIgnoreCase))) ||
            priorSelections.Contains(format(selection), StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    internal FindingEvidenceSelection UseCliProject(FindingEvidenceSelection selection) =>
        UseCliProject(selection, _cliSelections);

    private static FindingEvidenceSelection UseCliProject(FindingEvidenceSelection selection,
        IReadOnlyList<FindingEvidenceSelection> cli) =>
        selection.TestProject == "Infrastructure.Tests"
            ? cli.FirstOrDefault(item => item.TestClass == selection.TestClass) ?? selection : selection;

    internal bool EveryFailureIsInsideChanges(IReadOnlyList<string> failures,
        Func<IReadOnlyList<string>, bool> otherFailuresAreInsideChanges)
    {
        var otherFailures = failures.Where(test => !PreTesterChangedFileGuardClasses.ContainsClass(
            _changedFileGuards.Selections, AcceptanceTestSourceResolver.ExtractClassName(test)) &&
            !PreTesterChangedFileGuardClasses.ContainsClass(
                _reverseDependencySelections, AcceptanceTestSourceResolver.ExtractClassName(test))).ToArray();
        return otherFailures.Length == 0 || otherFailuresAreInsideChanges(otherFailures);
    }
}

// A single reconciliation's result survives selection if a live attempt completes during observation.
internal sealed record PreTesterAttemptObservation(
    bool Completed, FocusedEvidenceRunResult Evidence, ConductorParallelAcceptanceAttempt? Attempt,
    FailedGoalFindingObservation Decision, ConductorParallelAcceptanceAttemptDecisionKind? Kind)
{
    internal bool IsPending => !Completed &&
        (Kind is not (ConductorParallelAcceptanceAttemptDecisionKind.Completed or
                      ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun) ||
         PreTesterApparatusReceiptClassifier.IsTransientAttemptOutcome(Attempt?.Outcome) ||
         Kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed &&
         Decision.Kind == FailedGoalFindingObservationKind.FindingEvidencePending);

    internal static PreTesterAttemptObservation? ReadRunning(
        Goal goal, PreTesterEvidenceEntry? prior, string candidateSha, ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceAttemptCoordinator coordinator, PreTesterOutOfDiffRerun.ReconcileAttempt reconcile)
    {
        if (prior is not { Outcome: "started" } ||
            coordinator.ReadLiveFocusedReceiptAttempt(goal.Id, prior.ReceiptId, candidateSha) is not { } attempt)
            return null;
        try
        {
            return Reconcile(goal, policy, string.Join("; ", prior.Selections), candidateSha, null, reconcile, attempt);
        }
        catch (InvalidDataException)
        {
            // Observation revalidates identity; a raced transition must use the normal path.
            return null;
        }
    }

    internal static PreTesterAttemptObservation Reconcile(
        Goal goal, ConductorAutonomyPolicy policy, string request, string? candidateSha,
        ConductorFocusedEvidenceRequestContext? context, PreTesterOutOfDiffRerun.ReconcileAttempt reconcile,
        ConductorParallelAcceptanceAttempt? existingAttempt = null)
    {
        var completed = reconcile(goal, policy, request, candidateSha, "pre-tester-deferred", context,
            out var evidence, out var attempt, out var decision, out var kind, existingAttempt);
        return new(completed, evidence, attempt, decision, kind);
    }
}

// Owns recovery of the latest candidate-bound record without rewriting historical messages.
internal static class PreTesterStoredEntryRecovery
{
    internal static (PreTesterEvidenceEntry? Entry, bool Healed) ReadAndHeal(
        Goal goal, TaskId testerId, string? candidateSha, Action<PreTesterEvidenceEntry, string> record)
    {
        if (string.IsNullOrWhiteSpace(candidateSha)) return (null, false);
        foreach (var evt in goal.Timeline.Reverse())
        {
            if (evt.TaskId != testerId ||
                evt.Kind is not (ProgressKind.FindingEvidenceRequestRecorded or ProgressKind.FindingEvidenceRunRecorded)) continue;
            if (PreTesterEvidenceEntryReader.Read(evt) is not { } entry ||
                !string.Equals(entry.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.Outcome == "abandoned" && (evt.PreTesterEvidence is not null
                    ? entry.AbandonmentReason == PreTesterStartedEvidence.ReasonToken(PreTesterStartedEvidence.TruncatedStoredMessage)
                    : PreTesterStartedEvidence.HasAbandonmentReason(evt.Message, PreTesterStartedEvidence.TruncatedStoredMessage)))
                return (null, true);
            // The index parser splits on semicolons, so inspect the original record for the full marker.
            if (evt.PreTesterEvidence is not null || entry.Outcome != "started" ||
                !Regex.IsMatch(evt.Message, @"\[omitted [0-9]+ characters; goal id: ", RegexOptions.CultureInvariant))
                return (entry, false);

            PreTesterStartedEvidence.TryAbandon(entry, PreTesterStartedEvidence.TruncatedStoredMessage, record);
            Console.WriteLine($"PRE_TESTER_STARTED_ENTRY_TRUNCATED receipt={entry.ReceiptId} " +
                $"candidate_sha={candidateSha} abandoned_reason=truncated-stored-message");
            return (null, true);
        }
        return (null, false);
    }
}
