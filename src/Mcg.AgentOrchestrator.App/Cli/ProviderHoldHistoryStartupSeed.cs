using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class ProviderHoldHistoryStartupSeed
{
    internal const string PhaseName = "provider-hold-history-seed";
    internal const string CompletedLinePrefix = "STARTUP_COMPLETE phase=" + PhaseName + " ";

    internal sealed record Result(ProviderHoldHistory.SeedSelection Selection,
        ProviderHoldSeedIndexResult Index, int EvidenceGoals, long ElapsedMs);

    internal static AgentOrchestratorKernel ApplyRequired(AgentOrchestratorKernel kernel,
        IOrchestratorStateRepository repository, Action<string> emit, ConductorStartupHeartbeat heartbeat)
    {
        var result = Apply(kernel, repository, emit, heartbeat)
            ?? throw new InvalidOperationException("Provider hold history seed did not complete.");
        emit(FormattableString.Invariant(
            $"{CompletedLinePrefix}elapsed_ms={result.ElapsedMs} source_goals={result.Selection.Sources.Count} evidence_goals={result.EvidenceGoals} indexed_goals={result.Index.IndexedGoals} binding_evaluations={result.Index.Evaluations.Values.Sum(entry => entry.Count)} observation_visits={result.Index.Evaluations.Values.Sum(entry => entry.ObservationVisits)} retained_records={kernel.ProviderHoldHistory.Retained.Count} retained_estimated_bytes={kernel.ProviderHoldHistory.EstimateRetainedBytes()}"));
        return kernel;
    }

    internal static Result? Apply(AgentOrchestratorKernel kernel, IOrchestratorStateRepository repository,
        Action<string> emit, ConductorStartupHeartbeat? heartbeat = null, TimeProvider? timeProvider = null)
    {
        var time = timeProvider ?? TimeProvider.System;
        var started = time.GetTimestamp();
        using var phase = BeginHeartbeat(heartbeat);
        try
        {
            var historyStarted = time.GetTimestamp();
            using var process = Process.GetCurrentProcess();
            var historyCpuStarted = process.TotalProcessorTime;
            var history = repository.ReadProviderHoldSeedHistoryAsync().GetAwaiter().GetResult();
            process.Refresh();
            var historyCpuMs = (long)(process.TotalProcessorTime - historyCpuStarted).TotalMilliseconds;
            var working = kernel.Goals;
            var existing = kernel.ProviderHoldHistory.Retained;
            var workingIds = working.Select(goal => goal.Id.Value).ToHashSet(StringComparer.Ordinal);
            var selection = ProviderHoldHistory.SelectSeedEvidence(history.Rows, history.Attempts, workingIds, history.Recoveries);
            var ids = selection.Sources.Concat(selection.Dependencies).Select(id => new GoalId(id)).ToHashSet();
            var markerGoals = history.MarkerGoals;
            ids.UnionWith(markerGoals.Where(id => !workingIds.Contains(id.Value)));
            var candidates = ids.OrderBy(id => id.Value, StringComparer.Ordinal).ToArray();
            var historyMs = Elapsed(historyStarted);
            var evidenceStarted = time.GetTimestamp();
            var discovered = history.Evidence.Select(row => row.GoalId).ToHashSet(StringComparer.Ordinal);
            var remaining = candidates.Where(id => !discovered.Contains(id.Value)).ToArray();
            var evidence = remaining.Length == 0 ? [] : ProviderHoldSeedEvidenceRead.TryRead(repository, remaining);
            var evidenceMs = Elapsed(evidenceStarted);

            // Missing sparse evidence only grants permission to read the canonical snapshots.
            var requestedIds = candidates.Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
            bool RequiresDispatchHistory(string id) => selection.Sources.Contains(id) || selection.Dependencies.Contains(id);
            var projected = history.Evidence.Concat(evidence ?? []).Where(row => requestedIds.Contains(row.GoalId) &&
                    (row.Tasks.Count != 0 || !RequiresDispatchHistory(row.GoalId)) &&
                    (row.Timeline.Count != 0 || !markerGoals.Contains(new GoalId(row.GoalId))))
                .GroupBy(row => row.GoalId, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => ProviderHoldSeedPruning.Adapt(group.Single()), StringComparer.Ordinal);
            var canonical = Load(candidates.Where(id => !projected.ContainsKey(id.Value)).ToArray());
            var inputs = projected.Values.Concat(canonical.Values).ToArray();
            var pruneStarted = time.GetTimestamp();
            var index = ProviderHoldSeedIndex.Evaluate(working, existing.Select(evidence => evidence.View).ToArray(),
                inputs, selection.Sources);
            var pruneMs = Elapsed(pruneStarted);
            // Hold evaluation, dispatch admission and retry use projected goal IDs, task state,
            // bindings, verification evidence and provider markers. Standalone probes also use the
            // matching projected dispatch. Reset and probe-result writes reload the stored source.
            // Pruning and runtime retention use the same evidence. CopyFrom shares the compact records.
            // Candidates without usable projections were loaded above. Among projected goals, only
            // retained taskless markers need a full load because their projections are metadata-only.
            var hydrate = index.RequiredGoals
                .Where(id => projected.TryGetValue(id, out var goal) && goal.IsMetadataOnly)
                .Select(id => new GoalId(id))
                .ToArray();
            foreach (var (id, goal) in Load(hydrate)) canonical.Add(id, goal);
            var byId = existing.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
            var retained = index.RequiredGoals.Order(StringComparer.Ordinal).Select(id =>
                canonical.TryGetValue(id, out var goal) || projected.TryGetValue(id, out goal)
                    ? ProviderHoldGoalEvidence.Project(goal) : byId[id]).ToArray();
            var elapsedMs = Elapsed(started);
            var line = $"PROVIDER_HOLD_HISTORY candidates={candidates.Length} retained={retained.Length} goals={string.Join(",", retained.Select(goal => goal.Id.Value[..Math.Min(8, goal.Id.Value.Length)]))} elapsedMs={elapsedMs.ToString(CultureInfo.InvariantCulture)} loaded={canonical.Count} historyMs={historyMs.ToString(CultureInfo.InvariantCulture)} evidenceMs={evidenceMs.ToString(CultureInfo.InvariantCulture)} pruneMs={pruneMs.ToString(CultureInfo.InvariantCulture)}";
            // Emission is part of seeding: a throwing sink must leave the kernel unchanged too.
            if (candidates.Length > 0 || existing.Count > 0)
                emit(line + FormattableString.Invariant($" historyCpuMs={historyCpuMs}") + string.Concat(history.Timings.Select(
                    timing => FormattableString.Invariant($" {timing.Key}={timing.Value}"))));
            kernel.ProviderHoldHistory.ReplaceEvidence(retained);
            return new(selection, index, candidates.Length, Elapsed(started));
        }
        catch (Exception exception)
        {
            emit($"PROVIDER_HOLD_HISTORY seed-failed: {exception.GetType().Name}: {exception.Message}");
            return null;
        }

        long Elapsed(long timestamp) => Math.Max(0, time.GetElapsedTime(timestamp).Ticks / TimeSpan.TicksPerMillisecond);

        Dictionary<string, Goal> Load(IReadOnlyCollection<GoalId> requested)
        {
            if (requested.Count == 0) return [];
            var ids = requested.Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
            var loaded = repository.LoadGoalsAsync(requested).GetAwaiter().GetResult().Goals
                .Where(goal => ids.Contains(goal.Id.Value)).ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
            if (loaded.Count != requested.Count || loaded.Values.Any(goal => goal.IsMetadataOnly))
                throw new InvalidDataException("Required provider hold history is unavailable.");
            return loaded;
        }
    }

    private static IDisposable? BeginHeartbeat(ConductorStartupHeartbeat? heartbeat)
    {
        try { return heartbeat?.Begin(PhaseName); }
        catch (Exception) { return null; } // Visibility must not change the seed's outcome.
    }
}

internal static class ConductStartupSweepSnapshots
{
    internal static AgentOrchestratorKernel LoadAfterAttentionReconciliation(
        ITransactionalOrchestratorStateRepository stateRepository, AgentOrchestratorKernel workingSetKernel,
        OrchestratorWorkspace workspace, GoalId? onlyGoalId,
        GoalWorktreeCleanupHooks cleanupHooks, Lazy<IReadOnlyList<GoalId>> openWorkGoalIds)
    {
        TerminalGoalAttentionReconciliation.Run(stateRepository, workspace.OrchestratorDirectory,
            new ConductEventLogWriter(workspace.ConductEventsLogPath));
        return Load(stateRepository, workingSetKernel, workspace.ExecutionDirectory, workspace.IntegrationBranch,
            onlyGoalId, cleanupHooks, openWorkGoalIds);
    }

    internal static AgentOrchestratorKernel Load(
        ITransactionalOrchestratorStateRepository stateRepository,
        AgentOrchestratorKernel workingSetKernel,
        string executionDirectory, string integrationBranch,
        GoalId? onlyGoalId,
        GoalWorktreeCleanupHooks cleanupHooks, Lazy<IReadOnlyList<GoalId>> openWorkGoalIds)
    {
        var candidates = ResolveTerminalSweepCandidateIds(stateRepository, executionDirectory, integrationBranch, onlyGoalId, cleanupHooks, openWorkGoalIds)
            .Where(id => workingSetKernel.Goals.FirstOrDefault(goal => goal.Id == id) is not { IsMetadataOnly: false })
            .ToArray();
        if (candidates.Length == 0)
        {
            return workingSetKernel;
        }

        var terminalKernel = stateRepository.LoadGoalsAsync(candidates).GetAwaiter().GetResult();
        return MergeKernels(workingSetKernel, terminalKernel.ExportSnapshot().Goals);
    }

    private static IReadOnlyList<GoalId> ResolveTerminalSweepCandidateIds(
        ITransactionalOrchestratorStateRepository stateRepository,
        string executionDirectory, string integrationBranch,
        GoalId? onlyGoalId,
        GoalWorktreeCleanupHooks cleanupHooks, Lazy<IReadOnlyList<GoalId>> openWorkGoalIds)
    {
        if (onlyGoalId is not null)
        {
            return [onlyGoalId];
        }

        var summaries = stateRepository.ListConductLoopGoalMetadataAsync().GetAwaiter().GetResult();
        return ResolveTerminalSweepCandidateIds(summaries, executionDirectory, integrationBranch, onlyGoalId, cleanupHooks)
            .Concat(openWorkGoalIds.Value)
            .Distinct().ToArray();
    }

    private static IReadOnlyList<GoalId> ResolveTerminalSweepCandidateIds(
        IReadOnlyList<GoalSummary> summaries,
        string executionDirectory, string integrationBranch,
        GoalId? onlyGoalId,
        GoalWorktreeCleanupHooks cleanupHooks)
    {
        if (onlyGoalId is not null)
        {
            return [onlyGoalId];
        }

        using var gitFacts = GoalGitFactIndex.Build(executionDirectory, integrationBranch);
        return summaries
            .Where(summary => ConductLoopGoalStatus.IsTerminal(summary.Status))
            .Select(summary => new GoalId(summary.Id))
            // Presence-only test: the owner changes no selection, but owns the backoff-read warning.
            .Where(id =>
                gitFacts.HasGoalBranch(GoalWorktrees.BranchName(id)) ||
                GoalWorktrees.TryResolve(executionDirectory, id) is not null ||
                GoalWorktrees.TryGetCleanupBackoff(executionDirectory, id, cleanupHooks) is not null)
            .Distinct()
            .ToArray();
    }

    internal static int CountMetadataOnlyExclusions(
        ITransactionalOrchestratorStateRepository stateRepository,
        string executionDirectory, string integrationBranch,
        GoalId? onlyGoalId,
        GoalWorktreeCleanupHooks cleanupHooks, Lazy<IReadOnlyList<GoalId>> openWorkGoalIds)
    {
        if (onlyGoalId is not null)
        {
            return 0;
        }

        var summaries = stateRepository.ListConductLoopGoalMetadataAsync().GetAwaiter().GetResult();
        var hydratedSweepCandidateIds = ResolveTerminalSweepCandidateIds(summaries, executionDirectory, integrationBranch, onlyGoalId, cleanupHooks)
            .Concat(openWorkGoalIds.Value)
            .Select(id => id.Value)
            .ToHashSet(StringComparer.Ordinal);
        return summaries
            .Where(summary => ConductLoopGoalStatus.IsTerminal(summary.Status))
            .Select(summary => summary.Id)
            .Where(id => !hydratedSweepCandidateIds.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    private static AgentOrchestratorKernel MergeKernels(
        AgentOrchestratorKernel baseKernel,
        IReadOnlyList<GoalSnapshot> additionalGoals)
    {
        var snapshot = OrchestratorSnapshot.Capture(baseKernel, includeDeferredRows: false);
        var existing = snapshot.Goals.Select(goal => goal.Id).ToHashSet(StringComparer.Ordinal);
        var mergedGoals = snapshot.Goals
            .Concat(additionalGoals.Where(goal => existing.Add(goal.Id)))
            .ToArray();
        return AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = mergedGoals });
    }
}
