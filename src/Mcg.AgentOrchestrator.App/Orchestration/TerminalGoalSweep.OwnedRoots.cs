using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record TerminalGoalSweepOwnedRootResult(
    int ProcessedCount,
    int RemovedCount,
    int RetainedCount,
    int FailedCount,
    IReadOnlyList<string> ObserveOnlyReports,
    string? DeferredReason = null,
    IReadOnlyList<string>? ReclaimedGoalRoots = null,
    IReadOnlyList<string>? GoalRootReclaimFailures = null,
    IReadOnlyList<string>? OrphanFixtureEvents = null,
    string? BuildRootRetentionSummary = null,
    string? UnstoredBuildRootRetentionSummary = null,
    string? TreeOutputStoreRetentionSummary = null,
    int ForeignRowsReconciledCount = 0)
{
    private const string ObserveOnlyPrefix = "observe-only unregistered build root: ";
    internal IReadOnlyList<string> OperatorEvents
    {
        get
        {
            var events = new List<string>(ObserveOnlyReports.Count + 1);
            if (!string.IsNullOrWhiteSpace(DeferredReason))
                events.Add($"SWEEP_OWNED_ROOT_DEFERRED reason=\"{Sanitize(DeferredReason)}\"");
            var observeOnlyCount = ObserveOnlyReports.Count(report => report.StartsWith(ObserveOnlyPrefix, StringComparison.Ordinal));
            var aggregateEmitted = false;
            foreach (var report in ObserveOnlyReports)
            {
                if (report.StartsWith(ObserveOnlyPrefix, StringComparison.Ordinal))
                {
                    if (aggregateEmitted) continue;
                    aggregateEmitted = true;
                    events.Add($"SWEEP_OWNED_ROOT_OBSERVED detail=\"observe-only unregistered build roots: count={observeOnlyCount} first={Sanitize(report[ObserveOnlyPrefix.Length..])}\"");
                }
                else
                    events.Add($"SWEEP_OWNED_ROOT_OBSERVED detail=\"{Sanitize(report)}\"");
            }
            if (ReclaimedGoalRoots is not null)
                events.AddRange(ReclaimedGoalRoots.Select(path =>
                    $"SWEEP_GOAL_ROOT_RECLAIMED path=\"{Sanitize(path)}\""));
            if (GoalRootReclaimFailures is not null)
                events.AddRange(GoalRootReclaimFailures.Select(failure =>
                    $"SWEEP_GOAL_ROOT_RECLAIM_FAILED detail=\"{Sanitize(failure)}\""));
            if (OrphanFixtureEvents is not null)
                events.AddRange(OrphanFixtureEvents);
            if (BuildRootRetentionSummary is not null)
                events.Add(BuildRootRetentionSummary);
            if (UnstoredBuildRootRetentionSummary is not null)
                events.Add(UnstoredBuildRootRetentionSummary);
            if (TreeOutputStoreRetentionSummary is not null)
                events.Add(TreeOutputStoreRetentionSummary);
            return events;
        }
    }

    private static string Sanitize(string value) =>
        OneLineText.Flatten(value, new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false, QuoteReplacement: '\''));
}

internal static partial class TerminalGoalSweep
{
    internal const int MaxOwnedBuildRootsPerSweep = 25;
    internal const int MaxTerminalBuildRootReclaimsPerSweep = 2;
    internal const long MaxUnstoredBuildRootReclaimBytesPerSweep = 1_073_741_824;
    private static readonly OwnedRootSweepState s_ownedRootState = new();

    internal sealed class OwnedRootSweepState
    {
        internal long ReapCursor;
        internal int ObservationCursor;
        internal string? UnstoredRetentionCursor;
        internal readonly OwnedRunRootObservationLedger ObservationLedger = new();
        internal readonly TempJanitorCadenceGate TempJanitorGate = new(TempJanitorCadenceGate.DefaultInterval);
        internal readonly BuildRootReapCadenceGate BuildRootGate = new();
        internal readonly BuildRootRetainedByteCache RetainedBytes = new();
        internal readonly BuildRootLastKnownSizes LastKnownBuildRootSizes = new();
    }

    internal static TerminalGoalSweepOwnedRootResult ReapOwnedBuildRoots(
        string stateDbPath,
        bool reclaimGoalRoots,
        string? tempRoot = null,
        TimeProvider? clock = null,
        OwnedRootSweepState? sweepState = null,
        DotnetBuildStorageRoot? storageRoot = null,
        string? orchestratorTempParent = null,
        IEnumerable<(GoalId Id, bool IsTerminal)>? goals = null,
        int buildRootReapIntervalSeconds = ConductorAutonomyPolicy.DefaultBuildRootReapIntervalSeconds,
        Func<TerminalGoalSweepOwnedRootResult>? reapCore = null)
    {
        var state = sweepState ?? s_ownedRootState;
        var janitorClock = clock ?? TimeProvider.System;
        var result = state.BuildRootGate.RunIfDue(
            janitorClock, TimeSpan.FromSeconds(buildRootReapIntervalSeconds), reclaimGoalRoots, goals,
            () => ConductorTickStepLedger.Measure("owned-root-build-roots", () => ExecuteOwnedBuildRootReap(
                reapCore ?? (() => ReapOwnedBuildRootsCore(stateDbPath,
                    storageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(), state,
                    usesSharedStorageRoot: true, reclaimGoalRoots: reclaimGoalRoots,
                    requireSharedRootOwnership: reclaimGoalRoots, useIncrementalRetainedBytes: storageRoot is null)),
                writeFailureScope: storageRoot)));
        var cadenceReport = result is null ? "build-root-reap skipped=cadence " : "";
        result ??= new TerminalGoalSweepOwnedRootResult(0, 0, 0, 0, [],
            ReclaimedGoalRoots: [], GoalRootReclaimFailures: []);

        var artifactReport = "temp-artifact-janitor skipped=cadence";
        if (state.TempJanitorGate.TryBeginPass(janitorClock))
        {
            artifactReport = ConductorTickStepLedger.Measure("owned-root-temp-janitor", () =>
            {
                try
                {
                    var janitorTempRoot = tempRoot ?? Path.GetTempPath();
                    var janitorTempParent = orchestratorTempParent ?? OrchestratorTempRoot.GetParent(janitorTempRoot);
                    return TempRootJanitor.ReapLeakedTempArtifacts(janitorTempRoot, janitorTempParent, janitorClock).SummaryLine;
                }
                catch (Exception ex)
                {
                    return $"temp-artifact-janitor failed={ex.GetType().Name}";
                }
            });
        }

        var observation = $"owned-root-reap roots_examined={result.ProcessedCount} roots_removed={result.RemovedCount} " +
            $"foreign_rows_reconciled={result.ForeignRowsReconciledCount} {cadenceReport}{artifactReport}";
        return result with
        {
            ObserveOnlyReports = [.. result.ObserveOnlyReports, observation],
            OrphanFixtureEvents = ConductorTickStepLedger.Measure("owned-root-orphan-fixtures",
                () => ReapOrphanFixtures(stateDbPath))
        };
    }

    // A temporary or scoped store cannot prove that a root in the shared folder is orphaned.
    internal static bool IsCanonicalGoalRootStore(string stateDbPath)
    {
        var repoRoot = OrchestratorWorkspace.ResolveRepoRoot();
        var canonicalDb = OrchestratorWorkspace.ForDirectory(repoRoot).SqliteStatePath;
        return string.Equals(Path.GetFullPath(stateDbPath), Path.GetFullPath(canonicalDb),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal static TerminalGoalSweepOwnedRootResult ExecuteOwnedBuildRootReap(
        Func<TerminalGoalSweepOwnedRootResult> reap,
        DotnetBuildStorageRoot? writeFailureScope = null)
    {
        ArgumentNullException.ThrowIfNull(reap);
        TerminalGoalSweepOwnedRootResult result;
        try
        {
            result = reap();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            result = new TerminalGoalSweepOwnedRootResult(
                0,
                0,
                0,
                0,
                [],
                $"owned-root reap deferred: sqlite code {ex.SqliteErrorCode}: {ex.Message}");
        }

        var writeFailures = DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(
            MaxOwnedBuildRootsPerSweep, writeFailureScope);
        return result with
        {
            ObserveOnlyReports = [.. result.ObserveOnlyReports, .. writeFailures]
        };
    }

    internal static TerminalGoalSweepOwnedRootResult ReapOwnedBuildRootsCore(
        string stateDbPath, DotnetBuildStorageRoot storageRoot, OwnedRootSweepState state,
        Func<int, bool>? isOwnerRunning = null, bool usesSharedStorageRoot = false,
        string? canonicalRepoRoot = null, OrchestratorProjectRegistry? projectRegistry = null,
        bool reclaimGoalRoots = true, bool requireSharedRootOwnership = false,
        ConductorAutonomyPolicy? policy = null, TimeProvider? timeProvider = null,
        bool useIncrementalRetainedBytes = false,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspectGoalOwner = null)
    {
        ArgumentNullException.ThrowIfNull(storageRoot);
        ArgumentNullException.ThrowIfNull(state);
        if (!File.Exists(stateDbPath) || !StateDbMigrations.IsUpToDate(stateDbPath))
            return new TerminalGoalSweepOwnedRootResult(0, 0, 0, 0, []);

        var registry = new OwnedRunRootRegistry(stateDbPath);
        var processInspector = new SystemOwnedRunRootProcessInspector();
        var fileSystem = new SystemOwnedRunRootFileSystem();
        var reaper = new OwnedRunRootReaper(
            registry,
            storageRoot,
            TimeProvider.System,
            processInspector,
            fileSystem,
            TimeSpan.FromMinutes(5));
        var reap = reaper.Reap(Interlocked.Read(ref state.ReapCursor), MaxOwnedBuildRootsPerSweep);
        Interlocked.Exchange(ref state.ReapCursor, reap.NextCursor);

        var foreignRows = new OwnedRunRootForeignRowReconciler(
            registry, storageRoot, timeProvider ?? TimeProvider.System, processInspector, fileSystem)
            .Reconcile(MaxOwnedBuildRootsPerSweep);

        GoalBuildRootReclaimResult reclaimed = new([], []);
        var goalOwnerInspection = inspectGoalOwner ?? (isOwnerRunning is null
            ? TerminalBuildRootOwnerIdentity.Inspect
            : TerminalBuildRootOwnerIdentity.FromRunningProbe(isOwnerRunning));
        string? discoveryFailure = null;
        var repoRoot = canonicalRepoRoot ?? OrchestratorWorkspace.ResolveRepoRoot();
        var hasReclaimAuthority = !requireSharedRootOwnership ||
            string.Equals(Path.GetFullPath(stateDbPath),
                Path.GetFullPath(OrchestratorWorkspace.ForDirectory(repoRoot).SqliteStatePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var sharedStores = !reclaimGoalRoots || !hasReclaimAuthority ? null : usesSharedStorageRoot
            ? GetSharedGoalStorePaths(stateDbPath, out discoveryFailure, canonicalRepoRoot, projectRegistry)
            : [stateDbPath];
        if (sharedStores is null)
        {
            if (discoveryFailure is not null)
                reclaimed = new GoalBuildRootReclaimResult([], [discoveryFailure]);
        }
        else if (TryReadGoalIds(sharedStores, out var storedGoalIds, out var readFailure))
        {
            reclaimed = new GoalBuildRootReclaimer(storageRoot, registry, repoRoot, goalOwnerInspection)
                .Reclaim(storedGoalIds, MaxOwnedBuildRootsPerSweep);
        }
        else
            reclaimed = new GoalBuildRootReclaimResult([], [readFailure!]);
        string? retentionSummary = null;
        string? unstoredRetentionSummary = null;
        var retentionPolicy = policy ?? LoadBuildRootRetentionPolicy(stateDbPath);
        var retentionDays = retentionPolicy?.BuildRootRetentionDays ?? 0;
        var maxBytes = retentionPolicy?.TerminalBuildRootMaxBytes;
        if (retentionDays > 0 || maxBytes is not null)
        {
            var retentionStores = GetSharedGoalStorePaths(stateDbPath, out var retentionDiscoveryFailure,
                canonicalRepoRoot, projectRegistry);
            if (retentionStores is not null)
            {
                var read = PerStoreGoalRetentionFactsReader.Read(retentionStores,
                    path =>
                    {
                        if (TryReadGoalRetentionFacts([path], out var facts))
                            return facts;

                        return GoalStoreReadFailureLabeler.Describe(path, repoRoot, projectRegistry).Failure == "schema-behind"
                            ? SchemaBehindGoalRetentionFactsReader.Read(path)
                            : null;
                    },
                    path => GoalStoreReadFailureLabeler.Describe(path, repoRoot, projectRegistry));
                if (read.Unavailable.Count == 0 || read.ReadableStoreCount > 0)
                    retentionSummary = new TerminalBuildRootRetention(storageRoot, registry,
                        goalOwnerInspection,
                        timeProvider ?? TimeProvider.System,
                        useIncrementalRetainedBytes ? state.RetainedBytes.ForStorage(storageRoot) : null,
                        lastKnownSizes: state.LastKnownBuildRootSizes)
                        .Run(read.ReadableFacts, retentionDays, MaxTerminalBuildRootReclaimsPerSweep, maxBytes).SummaryLine;
                if (retentionDays > 0 && SchemaBehindGoalIdReader.TryReadAll(read.Unavailable, out var fallbackIds))
                {
                    var unstored = new UnstoredGoalBuildRootRetention(storageRoot, registry,
                        goalOwnerInspection, timeProvider ?? TimeProvider.System)
                        .Run(read.ReadableFacts.Select(fact => fact.GoalId).Concat(fallbackIds).ToArray(), retentionStores,
                            retentionDays, MaxOwnedBuildRootsPerSweep, MaxUnstoredBuildRootReclaimBytesPerSweep, state.UnstoredRetentionCursor);
                    state.UnstoredRetentionCursor = unstored.NextCursor;
                    unstoredRetentionSummary = unstored.SummaryLine;
                }
                if (read.Unavailable.Count > 0)
                {
                    retentionSummary = read.ReadableStoreCount > 0
                        ? BuildRootRetentionAvailabilitySummary.Partial(retentionSummary!, read.Unavailable)
                        : BuildRootRetentionAvailabilitySummary.NoneReadable(retentionDays, read.Unavailable);
                    if (unstoredRetentionSummary is not null)
                        retentionSummary = retentionSummary.Replace(" unstored-skipped=goal-store-unavailable", "", StringComparison.Ordinal);
                }
            }
            else if (retentionStores is not null || retentionDiscoveryFailure is not null)
                retentionSummary = $"SWEEP_BUILD_ROOT_RETENTION window-days={retentionDays} reclaimed=0 bytes=0 skipped=0 reasons=goal-store-unavailable";
        }
        var treeOutputStoreRetention = new TreeBuildOutputStoreSweep(storageRoot, timeProvider ?? TimeProvider.System)
            .Run(TreeBuildOutputStoreBudget.Resolve(retentionPolicy?.TreeOutputStoreMaxBytes));
        var observer = new OwnedRunRootObserver(
            registry,
            storageRoot,
            new SystemOwnedRunRootDirectoryEnumerator(),
            state.ObservationLedger);
        var observation = observer.ObserveUnregisteredRoots(
            Volatile.Read(ref state.ObservationCursor),
            MaxOwnedBuildRootsPerSweep);
        Volatile.Write(ref state.ObservationCursor, observation.NextCursor);
        return new TerminalGoalSweepOwnedRootResult(
            reap.ProcessedCount,
            reap.RemovedCount,
            reap.RetainedCount,
            reap.FailedCount,
            observation.UnregisteredRoots,
            ReclaimedGoalRoots: reclaimed.ReclaimedRoots,
            GoalRootReclaimFailures: reclaimed.Failures,
            BuildRootRetentionSummary: retentionSummary,
            UnstoredBuildRootRetentionSummary: unstoredRetentionSummary,
            TreeOutputStoreRetentionSummary: treeOutputStoreRetention.SummaryLine,
            ForeignRowsReconciledCount: foreignRows.ReconciledCount);
    }

    private static ConductorAutonomyPolicy? LoadBuildRootRetentionPolicy(string stateDbPath)
    {
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(stateDbPath))!);
            return ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(directory);
        }
        catch (Exception) { return null; }
    }
}
