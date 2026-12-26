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
    int ForeignRowsReconciledCount = 0,
    int GoalRootsExamined = 0,
    IReadOnlyList<GoalBuildRootIndexRow>? GoalRootIndexDefects = null,
    int? UnknownTempArtifactsDiscovered = null,
    IReadOnlyList<BuildRootReclaimTarget>? UnstoredBuildRootReclaims = null)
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
            if (GoalRootIndexDefects is not null)
                events.AddRange(GoalRootIndexDefects.Select(row =>
                    $"SWEEP_GOAL_ROOT_UNINDEXED path=\"{Sanitize(row.RootPath)}\" goal={row.GoalId ?? "unknown"} " +
                    $"owner_pid={row.ProcessId?.ToString() ?? "unknown"} owner_started_at={row.StartedAt?.ToString("O") ?? "unknown"} " +
                    $"ownership={(row.HasOwner ? "resolved" : "unresolved")}"));
            if (OrphanFixtureEvents is not null)
                events.AddRange(OrphanFixtureEvents);
            if (BuildRootRetentionSummary is not null)
                events.Add(BuildRootRetentionSummary);
            if (UnstoredBuildRootReclaims is not null)
                events.AddRange(UnstoredBuildRootReclaims.Select(target => FormattableString.Invariant(
                    $"SWEEP_UNSTORED_BUILD_ROOT_RECLAIMED path=\"{Sanitize(target.Root)}\" bytes={target.ByteCount}")));
            if (UnstoredBuildRootRetentionSummary is not null)
                events.Add(UnstoredBuildRootRetentionSummary);
            if (TreeOutputStoreRetentionSummary is not null)
                events.Add(TreeOutputStoreRetentionSummary);
            if (UnknownTempArtifactsDiscovered is { } unknown)
                events.Add($"SWEEP_TEMP_ARTIFACT_STARTUP unknown_count={unknown}");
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
    internal const int MaxUnstoredBuildRootInspectionsPerSweep = 25;
    internal const long MaxUnstoredBuildRootReclaimBytesPerSweep = 1_073_741_824;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, OwnedRootSweepState> s_ownedRootStates =
        new(GoalBuildRootIndex.PathComparer);

    private static OwnedRootSweepState GetOwnedRootSweepState(string stateDbPath, DotnetBuildStorageRoot storage) =>
        s_ownedRootStates.GetOrAdd(Path.GetFullPath(stateDbPath) + "|" + storage.RootPath,
            _ => new() { OwnerExitWatcher = new SystemOwnedRunRootProcessInspector() });

    internal sealed class OwnedRootSweepState
    {
        internal readonly OwnedRunRootObservationLedger ObservationLedger = new();
        internal OwnedRunRootChangeTrigger RunRootTrigger = new();
        internal IOwnedRunRootProcessInspector RunRootProcessInspector { get; init; } = new SystemOwnedRunRootProcessInspector();
        internal IOwnedRunRootFileSystem RunRootFiles { get; init; } = new SystemOwnedRunRootFileSystem();
        internal IOwnedRunRootDirectoryEnumerator RunRootDirectories { get; init; } = new RunRootDirectoryEnumerator();
        internal Func<string, IOwnedRunRootStore> RunRootStoreFactory { get; init; } = path => new OwnedRunRootRegistry(path);
        internal TimeProvider RunRootClock { get; init; } = TimeProvider.System;
        internal IOwnedRunRootProcessInspector? OwnerExitWatcher { get; init; }
        internal TempArtifactEndTrigger TempArtifactTrigger = new();
        internal OwnerExitWatchSet? TempArtifactOwnerExits;
        internal bool TempArtifactsStartupReconciled;
        internal readonly object TempArtifactGate = new();
        internal OrphanFixturePassGate OrphanFixtureGate { get; init; } =
            new(TimeProvider.System, OrphanFixturePassGate.DefaultCadence);
        internal Func<string, IReadOnlyList<string>> OrphanFixturePass { get; init; } = ReapOrphanFixtures;
        internal BuildRootChangeTrigger BuildRootTrigger = new();
        internal OwnerExitWatchSet? BuildRootOwnerExits;
        internal readonly object GoalRootGate = new();
        internal GoalBuildRootIndex? Index;
        internal GoalBuildRootIndexSnapshot? IndexedRows;
        internal string? UnstoredRetentionCursor;
        internal Action? OnBuildRootRowsRead { get; init; }
        internal bool StartupReconciled;
        internal bool TreeOutputStoreSwept;
        internal IReadOnlySet<string> ReconciledPaths = new HashSet<string>(GoalBuildRootIndex.PathComparer);
        internal IReadOnlyList<GoalBuildRootIndexRow> PendingDefects = [];
    }

    internal static TerminalGoalSweepOwnedRootResult ReapOwnedBuildRoots(
        string stateDbPath,
        bool reclaimGoalRoots,
        string? tempRoot = null,
        TimeProvider? clock = null,
        OwnedRootSweepState? sweepState = null,
        DotnetBuildStorageRoot? storageRoot = null,
        string? orchestratorTempParent = null,
        IEnumerable<(GoalId Id, GoalStatus Status)>? goals = null,
        IGoalBuildRootFileSystem? goalRootFiles = null,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspectGoalOwner = null,
        ConductorAutonomyPolicy? policy = null, bool beginConductorStartup = false)
    {
        var storage = storageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot();
        var state = sweepState ?? GetOwnedRootSweepState(stateDbPath, storage);
        var ownerInspector = inspectGoalOwner ?? TerminalBuildRootOwnerIdentity.Inspect;
        var ownerInspections = new Dictionary<(int, DateTimeOffset?), TerminalBuildRootOwnerInspection>();
        TerminalBuildRootOwnerInspection InspectOnce(int pid, DateTimeOffset? startedAt)
        {
            if (!ownerInspections.TryGetValue((pid, startedAt), out var inspection))
            {
                inspection = ownerInspector(pid, startedAt);
                ownerInspections.Add((pid, startedAt), inspection);
            }
            return inspection;
        }

        var result = ExecuteOwnedBuildRootReap(
            () => ReapOwnedBuildRootsCore(stateDbPath, storage, state, usesSharedStorageRoot: storageRoot is null,
                reclaimGoalRoots: reclaimGoalRoots, requireSharedRootOwnership: storageRoot is null,
                policy: policy, timeProvider: clock, inspectGoalOwner: InspectOnce, goals: goals,
                goalRootFiles: goalRootFiles, reconcileAtStartup: reclaimGoalRoots,
                beginConductorStartup: beginConductorStartup),
            writeFailureScope: storageRoot);

        var diagnostics = new List<string>();
        var (artifactReport, unknownArtifacts) = ConductorTickStepLedger.Measure("owned-root-temp-janitor",
            () => ReapTempArtifacts(state, reclaimGoalRoots, beginConductorStartup, tempRoot,
                orchestratorTempParent, clock ?? TimeProvider.System, InspectOnce, diagnostics));

        var observation = $"owned-root-reap roots_examined={result.ProcessedCount + result.GoalRootsExamined} roots_removed={result.RemovedCount} " +
            $"foreign_rows_reconciled={result.ForeignRowsReconciledCount} {artifactReport}";
        return result with
        {
            ObserveOnlyReports = [.. result.ObserveOnlyReports, observation, .. diagnostics],
            UnknownTempArtifactsDiscovered = unknownArtifacts,
            OrphanFixtureEvents = ConductorTickStepLedger.Measure("owned-root-orphan-fixtures",
                () => state.OrphanFixtureGate.TryBeginPass() ? state.OrphanFixturePass(stateDbPath) : [])
        };
    }

    private static (string Summary, int? UnknownArtifacts) ReapTempArtifacts(OwnedRootSweepState state,
        bool reclaimGoalRoots, bool beginConductorStartup, string? tempRoot, string? orchestratorTempParent,
        TimeProvider clock, Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspect, List<string> diagnostics)
    {
        lock (state.TempArtifactGate)
        {
            if (beginConductorStartup)
            {
                state.TempArtifactOwnerExits?.Dispose();
                state.TempArtifactOwnerExits = new(state.OwnerExitWatcher);
                state.TempArtifactTrigger = new();
                state.TempArtifactsStartupReconciled = false;
            }
            var startup = (reclaimGoalRoots || beginConductorStartup) && !state.TempArtifactsStartupReconciled;
            state.TempArtifactsStartupReconciled |= startup;
            try
            {
                var janitorTempRoot = tempRoot ?? Path.GetTempPath();
                var janitorTempParent = orchestratorTempParent ?? OrchestratorTempRoot.GetParent(janitorTempRoot);
                var ledger = new TempArtifactOwnerLedger(janitorTempParent);
                var owners = ledger.ReadOwners(diagnostic => diagnostics.Add($"temp-artifact-janitor {diagnostic}"));
                var exits = state.TempArtifactOwnerExits ??= new(state.OwnerExitWatcher);
                var endedOwners = state.TempArtifactTrigger.SelectEndedOwners(owners, inspect, exits);
                TempArtifactJanitorReport report;
                string trigger;
                if (startup)
                {
                    trigger = "startup";
                    report = TempRootJanitor.ReconcileTempArtifacts(janitorTempRoot, janitorTempParent, ledger, endedOwners, clock);
                }
                else if (endedOwners.Count > 0)
                {
                    trigger = "owner-ended";
                    report = TempRootJanitor.ReapRecordedArtifacts(janitorTempRoot, janitorTempParent, ledger, endedOwners);
                }
                else
                {
                    return ("temp-artifact-janitor trigger=none entries_enumerated=0", null);
                }
                diagnostics.AddRange(report.Diagnostics.Select(diagnostic => $"temp-artifact-janitor {diagnostic}"));
                return ($"{report.Reap.SummaryLine} trigger={trigger} records_removed={report.RecordsRemoved}",
                    report.UnknownArtifactsDiscovered);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return ($"temp-artifact-janitor failed={ex.GetType().Name}", null);
            }
        }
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
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspectGoalOwner = null,
        IEnumerable<(GoalId Id, GoalStatus Status)>? goals = null,
        IGoalBuildRootFileSystem? goalRootFiles = null, bool reconcileAtStartup = false,
        bool beginConductorStartup = false)
    {
        lock (state.GoalRootGate)
        {
            if (beginConductorStartup)
            {
                state.Index = null;
                state.IndexedRows = null;
                state.BuildRootOwnerExits?.Dispose();
                state.BuildRootOwnerExits = new(state.OwnerExitWatcher);
                state.BuildRootTrigger = new();
                state.RunRootTrigger.Dispose();
                state.RunRootTrigger = new();
                state.OrphanFixtureGate.Reset();
                state.StartupReconciled = false;
                state.TreeOutputStoreSwept = false;
            }

            var registeredWork = ConductorTickStepLedger.Measure(ConductorTickStepLedger.RegisteredRunRoots, () =>
            {
                if (state.Index is null)
                {
                    bool indexAvailable;
                    try
                    {
                        indexAvailable = File.Exists(stateDbPath) && StateDbMigrations.IsUpToDate(stateDbPath);
                    }
                    catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                    {
                        return UnavailableIndex(stateDbPath, usesSharedStorageRoot, canonicalRepoRoot, projectRegistry,
                            $"shared goal store read failed: {stateDbPath}: {ex.Message}");
                    }
                    if (!indexAvailable)
                        return UnavailableIndex(stateDbPath, usesSharedStorageRoot, canonicalRepoRoot, projectRegistry,
                            $"shared goal store unavailable or not migrated: {stateDbPath}");
                    state.Index = new GoalBuildRootIndex(stateDbPath, state.OnBuildRootRowsRead);
                    state.IndexedRows = null;
                }
                return SweepRegisteredRunRoots(stateDbPath, storageRoot, state, timeProvider ?? TimeProvider.System);
            });

            if (state.Index is not { } index)
                return registeredWork;
            var files = goalRootFiles ?? SystemGoalBuildRootFileSystem.Instance;
            var inspect = inspectGoalOwner ?? (isOwnerRunning is null
                ? TerminalBuildRootOwnerIdentity.Inspect
                : TerminalBuildRootOwnerIdentity.FromRunningProbe(isOwnerRunning));
            var repo = canonicalRepoRoot ?? OrchestratorWorkspace.ResolveRepoRoot();
            var hasAuthority = !requireSharedRootOwnership ||
                GoalBuildRootIndex.SamePath(Path.GetFullPath(stateDbPath),
                    Path.GetFullPath(OrchestratorWorkspace.ForDirectory(repo).SqliteStatePath));
            var cached = state.IndexedRows;
            if (cached is not null &&
                !GoalBuildRootIndex.PathComparer.Equals(cached.GoalsFolder, GoalBuildRootIndex.GoalsFolder(storageRoot)))
                cached = null;
            GoalBuildRootIndexSnapshot snapshot;
            if (reconcileAtStartup && hasAuthority && !state.StartupReconciled)
            {
                (state.ReconciledPaths, state.PendingDefects, snapshot) = index.Reconcile(storageRoot, files);
                state.StartupReconciled = true;
            }
            else if (cached?.Fingerprint is not { } fingerprint || index.ReadFingerprint() != fingerprint)
                snapshot = index.ReadSnapshot(storageRoot);
            else
                snapshot = cached;

            IReadOnlyList<GoalBuildRootIndexRow> removed = [];
            if (!ReferenceEquals(cached, snapshot))
            {
                if (cached is not null)
                {
                    var currentPaths = snapshot.Rows.Select(row => row.RootPath).ToHashSet(GoalBuildRootIndex.PathComparer);
                    // The sweep's own removals are already absent. Externally removed rows can still select a root.
                    removed = cached.Rows.Where(row => !currentPaths.Contains(row.RootPath) &&
                        !state.ReconciledPaths.Contains(row.RootPath) && !IsAbsent(row.RootPath)).ToArray();
                }
                state.IndexedRows = snapshot;
            }
            var indexed = snapshot.Rows;
            var exits = state.BuildRootOwnerExits ??= new(state.OwnerExitWatcher);
            var selected = state.BuildRootTrigger.Select(indexed, goals ?? [], state.ReconciledPaths, inspect, exits);
            if (removed.Count > 0)
                selected = [.. selected, .. removed];
            if (state.ReconciledPaths.Count != 0)
                state.ReconciledPaths = new HashSet<string>(GoalBuildRootIndex.PathComparer);
            var deferred = new List<GoalBuildRootIndexRow>();
            TerminalGoalSweepOwnedRootResult Reap() => ReapChangedBuildRoots(stateDbPath, storageRoot, state, registeredWork,
                usesSharedStorageRoot, projectRegistry, reclaimGoalRoots && hasAuthority, policy, timeProvider,
                inspect, repo, index, indexed, selected, files, deferred.Add);
            var result = selected.Count == 0 ? Reap() : ConductorTickStepLedger.Measure("owned-root-build-roots", Reap);
            state.BuildRootTrigger.ContinueDeferred(deferred);
            result = result with { GoalRootsExamined = selected.Count, GoalRootIndexDefects = state.PendingDefects };
            state.PendingDefects = [];
            return result;
        }
    }

    private static TerminalGoalSweepOwnedRootResult SweepRegisteredRunRoots(
        string stateDbPath, DotnetBuildStorageRoot storageRoot, OwnedRootSweepState state, TimeProvider foreignRowClock)
    {
        var trigger = state.RunRootTrigger;
        var registry = state.RunRootStoreFactory(stateDbPath);
        var registrySnapshot = new OwnedRunRootRegistryChangeReader(stateDbPath)
            .Read(storageRoot, trigger.RetryAcknowledgedThrough);
        var now = state.RunRootClock.GetUtcNow();
        var ownerExitVersion = trigger.OwnerExitVersion;
        OwnedRunRootReapResult reap = new(0, 0, 0, 0, 0);
        var foreignRowsReconciled = 0;
        if (trigger.RegisteredWorkDue(registrySnapshot, now, ownerExitVersion))
        {
            var inspections = new OwnedRunRootChangeTrigger.OwnerInspectionRecorder(state.RunRootProcessInspector);
            var cursor = trigger.RegisteredCursor(registrySnapshot, ownerExitVersion);
            reap = new OwnedRunRootReaper(registry, storageRoot, state.RunRootClock, inspections,
                state.RunRootFiles, TimeSpan.FromMinutes(5)).Reap(cursor, MaxOwnedBuildRootsPerSweep);
            foreignRowsReconciled = new OwnedRunRootForeignRowReconciler(
                registry, storageRoot, foreignRowClock, inspections, state.RunRootFiles)
                .Reconcile(MaxOwnedBuildRootsPerSweep).ReconciledCount;
            trigger.AcknowledgeRegistered(registrySnapshot.Revision, now, ownerExitVersion, cursor,
                reap.NextCursor > cursor ? reap.NextCursor : 0, inspections);
        }

        IReadOnlyList<string> reports = [];
        var runsLastWrite = state.RunRootFiles.GetLastWriteTimeUtc(Path.Combine(storageRoot.RootPath, "runs"));
        if (trigger.ObservationDue(runsLastWrite))
        {
            var observation = new OwnedRunRootObserver(registry, storageRoot, state.RunRootDirectories, state.ObservationLedger)
                .ObserveUnregisteredRoots(trigger.ObservationCursor(runsLastWrite), MaxOwnedBuildRootsPerSweep);
            trigger.AcknowledgeObservation(runsLastWrite, observation.NextCursor);
            reports = observation.UnregisteredRoots;
        }
        return new(reap.ProcessedCount, reap.RemovedCount, reap.RetainedCount, reap.FailedCount,
            reports, ForeignRowsReconciledCount: foreignRowsReconciled);
    }

    private static TerminalGoalSweepOwnedRootResult ReapChangedBuildRoots(
        string stateDbPath, DotnetBuildStorageRoot storageRoot, OwnedRootSweepState state,
        TerminalGoalSweepOwnedRootResult registeredWork,
        bool usesSharedStorageRoot, OrchestratorProjectRegistry? projectRegistry,
        bool reclaimGoalRoots, ConductorAutonomyPolicy? policy, TimeProvider? timeProvider,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> goalOwnerInspection, string repoRoot,
        GoalBuildRootIndex index, IReadOnlyList<GoalBuildRootIndexRow> indexed,
        IReadOnlyList<GoalBuildRootIndexRow> selected, IGoalBuildRootFileSystem files,
        Action<GoalBuildRootIndexRow> defer)
    {
        var registry = new OwnedRunRootRegistry(stateDbPath);

        GoalBuildRootReclaimResult reclaimed = new([], []);
        string? discoveryFailure = null;
        var selectedPaths = selected.Select(row => row.RootPath).ToHashSet(GoalBuildRootIndex.PathComparer);
        var absent = selected.Where(row => GoalBuildRootIndex.IsGoalRoot(storageRoot, row.RootPath) &&
            index.WithCurrent(row, () => IsAbsent(row.RootPath))).ToArray();
        foreach (var row in absent)
        {
            index.Remove(row);
            selectedPaths.Remove(row.RootPath);
        }

        var repositories = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var sharedStores = !reclaimGoalRoots || selectedPaths.Count == 0 ? null : usesSharedStorageRoot
            ? GetSharedGoalStorePaths(stateDbPath, out discoveryFailure, repoRoot, projectRegistry, repositories)
            : [stateDbPath];
        if (sharedStores is null)
        {
            if (discoveryFailure is not null)
                reclaimed = new GoalBuildRootReclaimResult([], [discoveryFailure]);
        }
        else
        {
            var (goalIds, unreadable) = ReadSharedGoalIds(sharedStores);
            var protectedRepos = new HashSet<string>(GoalBuildRootIndex.PathComparer);
            foreach (var store in unreadable)
            {
                // The canonical and standalone stores have no project registration.
                if (PathsEqual(store.Path, stateDbPath) || !repositories.TryGetValue(store.Path, out var owners))
                    protectedRepos.Add(GoalBuildRootIndex.Normalize(repoRoot));
                else
                    protectedRepos.UnionWith(owners);
            }
            if (!protectedRepos.Contains(GoalBuildRootIndex.Normalize(repoRoot)))
            {
                var eligible = selected.Where(row => selectedPaths.Contains(row.RootPath) &&
                    GoalBuildRootIndex.SamePath(row.RepositoryRoot, repoRoot)).ToArray();
                reclaimed = new GoalBuildRootReclaimer(storageRoot, registry, repoRoot, goalOwnerInspection)
                    .Reclaim(goalIds, MaxOwnedBuildRootsPerSweep, index, eligible, files, defer);
                selectedPaths.ExceptWith(reclaimed.ReclaimedRoots);
            }
            reclaimed = reclaimed with { Failures = [.. unreadable.Select(store => store.Failure), .. reclaimed.Failures] };
        }
        string? retentionSummary = null;
        string? unstoredSummary = null;
        IReadOnlyList<BuildRootReclaimTarget>? unstoredReclaims = null;
        var retentionPolicy = policy ?? (selected.Count > 0 || !state.TreeOutputStoreSwept
            ? LoadBuildRootRetentionPolicy(stateDbPath) : null);
        var retentionDays = retentionPolicy?.BuildRootRetentionDays ?? 0;
        var maxBytes = retentionPolicy?.TerminalBuildRootMaxBytes;
        if (selectedPaths.Count > 0 && (retentionDays > 0 || maxBytes is not null))
        {
            string? retentionDiscoveryFailure = null;
            var retentionStores = usesSharedStorageRoot
                ? GetSharedGoalStorePaths(stateDbPath, out retentionDiscoveryFailure, repoRoot, projectRegistry)
                : [stateDbPath];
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
                {
                    var retiredPaths = absent.Select(row => row.RootPath).Concat(reclaimed.ReclaimedRoots)
                        .ToHashSet(GoalBuildRootIndex.PathComparer);
                    retentionSummary = new TerminalBuildRootRetention(storageRoot, registry, goalOwnerInspection,
                        timeProvider ?? TimeProvider.System)
                        .Run(read.ReadableFacts, retentionDays, MaxTerminalBuildRootReclaimsPerSweep, maxBytes, index,
                            indexed.Where(row => !retiredPaths.Contains(row.RootPath)).ToArray(),
                            selectedPaths, files, defer).SummaryLine;
                }
                if (retentionDays > 0 && read.Unavailable.Count == 0)
                {
                    var unstored = new UnstoredGoalBuildRootRetention(storageRoot, registry, goalOwnerInspection,
                        timeProvider ?? TimeProvider.System)
                        .Run(read.ReadableFacts.Select(fact => fact.GoalId).ToArray(), retentionStores, retentionDays,
                            MaxUnstoredBuildRootInspectionsPerSweep, MaxUnstoredBuildRootReclaimBytesPerSweep,
                            state.UnstoredRetentionCursor);
                    state.UnstoredRetentionCursor = unstored.NextCursor;
                    unstoredSummary = unstored.SummaryLine;
                    unstoredReclaims = unstored.Targets.Where(target => target.Outcome == BuildRootReclaimOutcome.Reclaimed)
                        .ToArray();
                }
                if (read.Unavailable.Count > 0)
                {
                    retentionSummary = read.ReadableStoreCount > 0
                        ? BuildRootRetentionAvailabilitySummary.Partial(retentionSummary!, read.Unavailable)
                        : BuildRootRetentionAvailabilitySummary.NoneReadable(retentionDays, read.Unavailable);
                }
            }
            else if (retentionStores is not null || retentionDiscoveryFailure is not null)
                retentionSummary = $"SWEEP_BUILD_ROOT_RETENTION window-days={retentionDays} reclaimed=0 bytes=0 skipped=0 reasons=goal-store-unavailable";
        }
        else if (selectedPaths.Count > 0)
            retentionSummary = "SWEEP_BUILD_ROOT_RETENTION window-days=0 reclaimed=0 bytes=0 skipped=0 reasons=retention-disabled";

        string? treeOutputStoreRetention = null;
        if (!state.TreeOutputStoreSwept || selected.Count > 0)
        {
            treeOutputStoreRetention = new TreeBuildOutputStoreSweep(storageRoot, timeProvider ?? TimeProvider.System)
                .Run(TreeBuildOutputStoreBudget.Resolve(retentionPolicy?.TreeOutputStoreMaxBytes)).SummaryLine;
            state.TreeOutputStoreSwept = true;
        }
        return registeredWork with
        {
            ReclaimedGoalRoots = reclaimed.ReclaimedRoots,
            GoalRootReclaimFailures = reclaimed.Failures,
            BuildRootRetentionSummary = retentionSummary,
            UnstoredBuildRootRetentionSummary = unstoredSummary,
            UnstoredBuildRootReclaims = unstoredReclaims,
            TreeOutputStoreRetentionSummary = treeOutputStoreRetention
        };
    }

    private static bool IsAbsent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private sealed class RunRootDirectoryEnumerator : IOwnedRunRootDirectoryEnumerator
    {
        public OwnedRunRootDirectoryPage EnumerateBuildRoots(string storageRoot, int afterIndex, int maxRoots)
        {
            try
            {
                var roots = Directory.EnumerateDirectories(Path.Combine(storageRoot, "runs"))
                    .Skip(afterIndex).Take(maxRoots + 1).ToArray();
                return roots.Length > maxRoots ? new(roots[..maxRoots], afterIndex + maxRoots) : new(roots, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new([], 0); }
        }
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
