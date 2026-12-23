using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RunEventMaintenanceCadence
{
    internal const string Operation = "run-events:maintenance";
    internal const string VacuumOperation = "run-events:vacuum";
    internal const string ArtifactRetentionOperation = "storage-retention:sweep";
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan ArtifactFailureRetryInterval = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> NextDueByStorePath =
        new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsKnownFresh(string runEventStorePath, DateTimeOffset now) =>
        NextDueByStorePath.TryGetValue(Path.GetFullPath(runEventStorePath), out var nextDue) && now < nextDue;

    public static RunEventMaintenanceCadenceResult TryRunIfDue(
        string runEventStorePath,
        string conductEventsLogPath,
        Func<DateTimeOffset>? utcNow = null,
        Func<SqliteRunEventStore, RunEventMaintenanceOptions, RunEventMaintenanceResult>? maintenanceOperation = null,
        OrchestratorWorkspace? workspace = null,
        string? mtpResultsRootOverride = null,
        Func<OrchestratorWorkspace, IReadOnlyCollection<StorageRetentionGoal>, DateTimeOffset, string?, StorageRetentionResult>?
            artifactRetentionOperation = null,
        Func<DateTimeOffset, int>? goalSnapshotArchiveOperation = null,
        GoalSnapshotArchiveDrain? goalSnapshotArchiveDrain = null,
        Func<long, GoalSnapshotArchiveRecompressionResult>? archivedSnapshotCompressionOperation = null,
        bool archivedSnapshotCompressionEnabled = false,
        long? treeOutputStoreMaxBytes = null)
    {
        var clock = utcNow ?? (() => DateTimeOffset.UtcNow);
        var now = clock();
        var cadenceKey = Path.GetFullPath(runEventStorePath);
        if (NextDueByStorePath.TryGetValue(cadenceKey, out var nextDue) && now < nextDue)
        {
            return SkippedResult();
        }

        var journal = new ConductEventLogWriter(conductEventsLogPath);
        StorageRetentionResult? artifactRetention = null;
        try
        {
            var store = new SqliteRunEventStore(
                runEventStorePath,
                ensureSchema: !File.Exists(runEventStorePath));
            var latestArtifact = LatestArtifactRetentionState(store);
            var artifactFailureRetryDue = latestArtifact is { Failed: true }
                ? latestArtifact.OccurredAt.Add(ArtifactFailureRetryInterval)
                : (DateTimeOffset?)null;
            var artifactRetentionDue = latestArtifact switch
            {
                { Failed: true } => now >= artifactFailureRetryDue,
                { Failed: false } when workspace is not null => now - latestArtifact.OccurredAt >= Interval,
                null when workspace is not null => true,
                _ => false
            };
            var latestArchive = workspace is null ? null : MaintenanceStepReceipts.ReadLatest(
                store, MaintenanceStepReceipts.GoalSnapshotArchiveOperation);
            var latestCompression = workspace is null || !archivedSnapshotCompressionEnabled ? null
                : MaintenanceStepReceipts.ReadLatest(store, MaintenanceStepReceipts.ArchivedSnapshotCompressionOperation);
            var archiveDue = workspace is not null && MaintenanceStepReceipts.IsDue(latestArchive, now);
            var compressionDue = workspace is not null && archivedSnapshotCompressionEnabled &&
                MaintenanceStepReceipts.IsDue(latestCompression, now);

            DateTimeOffset IncludeStepDeadlines(DateTimeOffset scheduledDue)
            {
                foreach (var step in new[] { latestArchive, latestCompression })
                {
                    if (MaintenanceStepReceipts.NextDue(step) is { } stepDue && stepDue < scheduledDue)
                        scheduledDue = stepDue;
                }
                return scheduledDue;
            }

            var latestState = LatestMaintenanceState(store);
            if (latestState?.Disposition is SqliteMaintenanceDisposition.Incomplete or SqliteMaintenanceDisposition.Deferred &&
                latestState.NextAttemptAt is { } continuationDue &&
                now < continuationDue &&
                !artifactRetentionDue && !archiveDue && !compressionDue)
            {
                NextDueByStorePath[cadenceKey] = IncludeStepDeadlines(artifactFailureRetryDue is { } retryDue && retryDue < continuationDue
                    ? retryDue
                    : continuationDue);
                return SkippedResult();
            }
            var latest = LatestMaintenanceMarker(store, conductEventsLogPath);
            var continuationDueNow = latestState?.Disposition is
                SqliteMaintenanceDisposition.Incomplete or SqliteMaintenanceDisposition.Deferred &&
                (latestState.NextAttemptAt is null || now >= latestState.NextAttemptAt);
            if (latest is not null &&
                now - latest.Value < Interval &&
                !continuationDueNow &&
                !artifactRetentionDue && !archiveDue && !compressionDue)
            {
                var scheduledDue = NextDue(latest.Value);
                if (artifactFailureRetryDue is not null && artifactFailureRetryDue.Value < scheduledDue)
                {
                    scheduledDue = artifactFailureRetryDue.Value;
                }
                NextDueByStorePath[cadenceKey] = IncludeStepDeadlines(scheduledDue);
                return SkippedResult();
            }

            var stateRepository = workspace is null
                ? null
                : new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            var retentionGoals = stateRepository is null
                ? null
                : StorageRetentionMaintenance.LoadPersistedGoals(stateRepository);
            var terminalGoalIds = retentionGoals is null
                ? null
                : StorageRetentionMaintenance.SelectGoalOperationPrunableIds(retentionGoals.Goals);
            var options = RunEventMaintenanceOptions.Default with
            {
                UtcNow = now,
                // Full VACUUM is an explicitly offline operator action. The live conductor
                // performs only bounded deletion, checkpointing, and incremental reclamation.
                Vacuum = false,
                TerminalGoalIds = terminalGoalIds,
                ConsecutiveNoProgressAttempts = latestState?.ConsecutiveNoProgressAttempts ?? 0
            };
            var result = maintenanceOperation is null
                ? store.MaintainAsync(options).GetAwaiter().GetResult()
                : maintenanceOperation(store, options);
            result = BoundDeferredResult(result, options, now);
            try
            {
                artifactRetention = workspace is null || retentionGoals is null || !artifactRetentionDue
                    ? null
                    : artifactRetentionOperation is null
                        ? StorageRetentionMaintenance.Run(
                            workspace.LogDirectory,
                            workspace.OrchestratorDirectory,
                            workspace.ExecutionDirectory,
                            retentionGoals.Goals,
                            now,
                            mtpResultsRoot: mtpResultsRootOverride ?? StorageRetentionMaintenance.DefaultMtpResultsRoot(),
                            goalLoad: retentionGoals, treeOutputStoreMaxBytes: treeOutputStoreMaxBytes,
                            hostSharedCacheOwnership: HostSharedCacheOwnership.Resolve(
                                OrchestratorHome.ResolveForProcess(), workspace.ExecutionDirectory))
                        : artifactRetentionOperation(workspace, retentionGoals.Goals, now, mtpResultsRootOverride);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RunDueSteps();
                throw;
            }
            var receipt = FormatReceipt("cadence", options, result);
            Console.WriteLine(receipt);
            TryAppendJournal(journal, "run-events-maintenance", receipt, now);
            TryAppendRunEventReceipt(store, "cadence", options, result, now);
            if (artifactRetention is not null)
            {
                var status = ArtifactRetentionStatus(artifactRetention);
                var stop = ResolvePartialStop(artifactRetention, status, latestArtifact);
                var artifactReceipt = FormatArtifactRetentionReceipt(artifactRetention, status, stop);
                Console.WriteLine(artifactReceipt);
                journal.AppendRequired("storage-retention-sweep", null, artifactReceipt, now);
                try
                {
                    AppendArtifactRetentionReceipt(store, artifactRetention, now, status, stop, artifactReceipt);
                }
                catch (Exception ex)
                {
                    artifactRetention = WithReceiptPersistenceFailure(
                        artifactRetention,
                        runEventStorePath,
                        ex);
                    var failedReceipt = FormatArtifactRetentionReceipt(artifactRetention);
                    Console.WriteLine(failedReceipt);
                    journal.AppendRequired("storage-retention-sweep", null, failedReceipt, now);
                    throw;
                }
            }
            RunDueSteps();
            if (result.Disposition != SqliteMaintenanceDisposition.Deferred)
            {
                if (result.VacuumCompleted && result.Disposition == SqliteMaintenanceDisposition.Completed)
                {
                    TryAppendVacuumReceipt(store, result, now);
                }
            }
            var scheduledNextDue = result.NextAttemptAt ?? NextDue(now);
            var nextArtifactDue = artifactRetention switch
            {
                { Failed: true } => now.Add(ArtifactFailureRetryInterval),
                null when latestArtifact is { Failed: true } =>
                    artifactFailureRetryDue > now ? artifactFailureRetryDue : now.Add(ArtifactFailureRetryInterval),
                null when latestArtifact is { Failed: false } && workspace is not null =>
                    latestArtifact.OccurredAt.Add(Interval),
                _ => (DateTimeOffset?)null
            };
            if (nextArtifactDue is { } artifactDue && artifactDue < scheduledNextDue)
            {
                scheduledNextDue = artifactDue;
            }
            NextDueByStorePath[cadenceKey] = IncludeStepDeadlines(scheduledNextDue);

            return new RunEventMaintenanceCadenceResult(
                Attempted: true,
                Skipped: false,
                Deferred: result.Deferred,
                Failed: artifactRetention?.Failed == true,
                Reason: artifactRetention?.Failed == true
                    ? "storage-retention-failed"
                    : result.Deferred
                        ? result.DeferredReason ?? result.Reason.ToString()
                        : result.Disposition == SqliteMaintenanceDisposition.Completed
                            ? null
                            : result.Reason.ToString(),
                Maintenance: result,
                ArtifactRetention: artifactRetention);

            void RunDueSteps()
            {
                if (archiveDue)
                {
                    var archiveResult = GoalSnapshotArchiveCadence.Run(
                        goalSnapshotArchiveOperation ?? (cutoff =>
                            (goalSnapshotArchiveDrain ?? GoalSnapshotArchiveDrain.Default).Run(bytes =>
                                stateRepository!.ArchiveTerminalGoalSnapshotsAsync(cutoff, bytes,
                                    compressSnapshots: archivedSnapshotCompressionEnabled).GetAwaiter().GetResult())), now);
                    var completedAt = clock();
                    var archiveLine = GoalSnapshotArchiveCadence.Format(archiveResult);
                    Console.WriteLine(archiveLine);
                    TryAppendJournal(journal, "goal-snapshot-archive", archiveLine, completedAt);
                    AppendStepReceipt("goal-snapshot-archive", archiveLine, completedAt,
                        () => MaintenanceStepReceipts.AppendArchive(store, archiveResult, completedAt));
                    latestArchive = new(completedAt, archiveResult.Status == "failed");
                }

                if (compressionDue || (archiveDue && !archivedSnapshotCompressionEnabled))
                {
                    var compressionResult = compressionDue
                        ? ArchivedSnapshotCompressionCadence.Run(archivedSnapshotCompressionOperation ?? (bytes =>
                            stateRepository!.RecompressArchivedGoalSnapshotsAsync(bytes).GetAwaiter().GetResult()))
                        : ArchivedSnapshotCompressionCadence.Disabled;
                    var completedAt = clock();
                    var compressionLine = ArchivedSnapshotCompressionCadence.Format(compressionResult);
                    Console.WriteLine(compressionLine);
                    TryAppendJournal(journal, "archived-snapshot-compression", compressionLine, completedAt);
                    if (compressionDue)
                    {
                        AppendStepReceipt("archived-snapshot-compression", compressionLine, completedAt,
                            () => MaintenanceStepReceipts.AppendCompression(store, compressionResult, completedAt));
                        latestCompression = new(completedAt, compressionResult.Status == "failed");
                    }
                }
            }

            void AppendStepReceipt(string eventKind, string line, DateTimeOffset completedAt, Action append)
            {
                try
                {
                    append();
                }
                catch (Exception ex)
                {
                    var failedLine = $"{line} receipt=failed receiptException={ex.GetType().Name} message={Sanitize(ex.Message)}";
                    Console.WriteLine(failedLine);
                    journal.AppendRequired(eventKind, null, failedLine, completedAt);
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NextDueByStorePath[cadenceKey] = now.Add(ArtifactFailureRetryInterval);
            var line = $"RUN_EVENTS_MAINTENANCE_FAILED exception={ex.GetType().Name} message={Sanitize(ex.Message)}";
            Console.WriteLine(line);
            TryAppendJournal(journal, "run-events-maintenance-failed", line, now);
            return new RunEventMaintenanceCadenceResult(
                Attempted: true,
                Skipped: false,
                Deferred: false,
                Failed: true,
                Reason: ex.GetType().Name,
                Maintenance: null,
                ArtifactRetention: artifactRetention);
        }
    }

    private static RunEventMaintenanceCadenceResult SkippedResult() =>
        new(
            Attempted: false,
            Skipped: true,
            Deferred: false,
            Failed: false,
            Reason: "fresh",
            Maintenance: null,
            ArtifactRetention: null);

    internal static bool IsOffPeakVacuumWindow(DateTimeOffset now) =>
        now.DayOfWeek == DayOfWeek.Sunday && now.Hour >= 2 && now.Hour < 5;

    internal static DateTimeOffset NextDue(DateTimeOffset now) => now.Add(Interval);

    private static RunEventMaintenanceResult BoundDeferredResult(
        RunEventMaintenanceResult result,
        RunEventMaintenanceOptions options,
        DateTimeOffset now)
    {
        if (result.Disposition != SqliteMaintenanceDisposition.Deferred)
            return result;

        var attempts = Math.Max(
            result.ConsecutiveNoProgressAttempts,
            options.ConsecutiveNoProgressAttempts + 1);
        if (attempts >= options.MaxNoProgressAttempts)
        {
            return result with
            {
                Deferred = false,
                DeferredReason = "database-busy-limit",
                Disposition = SqliteMaintenanceDisposition.Stalled,
                Reason = SqliteMaintenanceReason.DatabaseBusyLimit,
                NextAttemptAt = null,
                ConsecutiveNoProgressAttempts = attempts
            };
        }

        var multiplier = 1L << Math.Clamp(attempts - 1, 0, 6);
        var delayTicks = Math.Min(
            Interval.Ticks,
            checked(options.EffectiveContinuationDelay.Ticks * multiplier));
        return result with
        {
            NextAttemptAt = now.Add(TimeSpan.FromTicks(delayTicks)),
            ConsecutiveNoProgressAttempts = attempts
        };
    }

    public static string FormatReceipt(
        string mode,
        RunEventMaintenanceOptions options,
        RunEventMaintenanceResult result)
    {
        var status = result.Disposition.ToString().ToLowerInvariant();
        var before = result.StorageBefore ?? new SqliteStorageSnapshot(result.BytesBefore, 0, 0, 0);
        var mutation = result.StorageAfterMutation ?? new SqliteStorageSnapshot(result.BytesAfter, 0, 0, 0);
        var after = result.StorageAfterConvergence ?? new SqliteStorageSnapshot(result.BytesAfter, 0, 0, 0);
        return string.Create(CultureInfo.InvariantCulture,
            $"RUN_EVENTS_MAINTENANCE mode={mode} status={status} reason={result.Reason} agedDeleted={result.AgedConductorTickRowsDeleted} oversizedDeleted={result.OversizedConductorTickRowsDeleted} totalDeleted={result.ConductorTickRowsDeleted} terminalGoalOperationsDeleted={result.TerminalGoalOperationRowsDeleted} payloadBytesEstimate={result.DeletedPayloadBytesEstimate} maxRowsPerTransaction={result.MaxRowsDeletedInTransaction} batchesCompleted={result.DeleteBatchesCompleted} remainingEligibleRows={result.RemainingEligibleRows} remainingBytesOverBudget={result.RemainingBytesOverBudget} durationMs={(long)result.Duration.TotalMilliseconds} tickMaxAgeDays={options.ConductorTickMaxAge.TotalDays:0.###} terminalGoalOperationMaxAgeDays={options.EffectiveTerminalGoalOperationMaxAge.TotalDays:0.###} recentTerminalProtectionDays={options.EffectiveRecentTerminalGoalProtectionAge.TotalDays:0.###} keepTickRows={options.MinConductorTickRowsToKeep} payloadMaxBytes={options.MaxConductorTickPayloadBytes} batchSize={Math.Clamp(options.DeleteBatchSize, 1, 1000)} maxBatchesPerPass={options.MaxDeleteBatchesPerPass} beforeMain={before.MainDatabaseBytes} beforeWal={before.WalBytes} beforeShm={before.ShmBytes} beforeOther={before.OtherTransientBytes} beforeTotal={before.TotalBytes} mutationMain={mutation.MainDatabaseBytes} mutationWal={mutation.WalBytes} mutationShm={mutation.ShmBytes} mutationOther={mutation.OtherTransientBytes} mutationTotal={mutation.TotalBytes} afterMain={after.MainDatabaseBytes} afterWal={after.WalBytes} afterShm={after.ShmBytes} afterOther={after.OtherTransientBytes} afterTotal={after.TotalBytes} checkpointBusy={result.Checkpoint?.Busy ?? -1} checkpointLogPages={result.Checkpoint?.LogPages ?? -1} checkpointedPages={result.Checkpoint?.CheckpointedPages ?? -1} nextAttemptAt={result.NextAttemptAt?.ToString("O", CultureInfo.InvariantCulture) ?? "none"} noProgressAttempts={result.ConsecutiveNoProgressAttempts} vacuumRequested={result.VacuumRequested} vacuumCompleted={result.VacuumCompleted} vacuumDeferred={result.VacuumDeferred}{(string.IsNullOrWhiteSpace(result.DeferredReason) ? "" : $" deferredReason={Sanitize(result.DeferredReason)}")}");
    }

    public static void TryAppendRunEventReceipt(
        SqliteRunEventStore store,
        string mode,
        RunEventMaintenanceOptions options,
        RunEventMaintenanceResult result,
        DateTimeOffset occurredAt)
    {
        try
        {
            store.AppendAsync(new RunEventAppend(
                RunEventTypes.RunEventMaintenance,
                GoalId: null,
                Operation: Operation,
                Status: result.Disposition.ToString(),
                Detail: FormatReceipt(mode, options, result),
                PayloadJson: JsonSerializer.Serialize(new
                {
                    mode,
                    result.Deferred,
                    result.DeferredReason,
                    disposition = result.Disposition.ToString(),
                    reason = result.Reason.ToString(),
                    result.ConductorTickRowsDeleted,
                    result.AgedConductorTickRowsDeleted,
                    result.OversizedConductorTickRowsDeleted,
                    result.DeletedPayloadBytesEstimate,
                    result.MaxRowsDeletedInTransaction,
                    durationMs = (long)result.Duration.TotalMilliseconds,
                    result.BytesBefore,
                    result.BytesAfter,
                    result.StorageBefore,
                    result.StorageAfterMutation,
                    result.StorageAfterConvergence,
                    result.Checkpoint,
                    result.RemainingEligibleRows,
                    result.RemainingBytesOverBudget,
                    nextAttemptAt = result.NextAttemptAt,
                    consecutiveNoProgressAttempts = result.ConsecutiveNoProgressAttempts,
                    result.DeleteBatchesCompleted,
                    result.VacuumRequested,
                    result.VacuumCompleted,
                    result.VacuumDeferred,
                    result.TerminalGoalOperationRowsDeleted,
                    options.MinConductorTickRowsToKeep,
                    options.MaxConductorTickPayloadBytes,
                    deleteBatchSize = Math.Clamp(options.DeleteBatchSize, 1, 1000),
                    conductorTickMaxAgeDays = options.ConductorTickMaxAge.TotalDays,
                    options.LegacyOversizedConductorTickPurge
                }),
                OccurredAt: occurredAt))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Maintenance receipts are observability; a failed receipt write must not fail maintenance.
        }
    }

    internal static string FormatArtifactRetentionReceipt(StorageRetentionResult result)
    {
        var status = ArtifactRetentionStatus(result);
        return FormatArtifactRetentionReceipt(result, status, ResolvePartialStop(result, status, null));
    }

    private static string FormatArtifactRetentionReceipt(
        StorageRetentionResult result,
        string status,
        StorageRetentionPartialStop? stop)
    {
        var reclaimedBytes = result.Decisions.Sum(decision => decision.BytesReclaimed);
        var mtpUnattributed = GetMtpUnattributedRetentionCounters(result);
        var mtpUnreclaimableDirectoriesUnmeasured = result.Decisions.Count(decision =>
            decision.Family == EvidenceArtifactFamily.MtpTestRuns &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable);
        var retainedUndecidable = result.Decisions.Count(decision =>
            decision.Action == EvidenceRetentionAction.RetainedUndecidable);
        var unfinishedGoalBounded = CountUnfinishedGoalDecisions(result);
        var escalated = result.Escalations.Count;
        var escalatedBytes = result.Escalations.Sum(item => item.Bytes);
        var deferred = result.Decisions.Count(StorageRetentionPartialStop.IsDeferred);
        var actions = FormatDecisionCounts(result.Decisions, decision => decision.Action.ToString());
        var reasons = FormatDecisionCounts(result.Decisions, decision => decision.Reason);
        var retainedBytesByReason = string.Join(",", result.RetainedBytesByReason
            .OrderBy(total => total.Key, StringComparer.Ordinal)
            .Select(total => $"{total.Key}:{total.Value.ToString(CultureInfo.InvariantCulture)}"));
        return $"STORAGE_RETENTION policyVersion={EvidenceRetentionPolicy.Version} sweepId={result.SweepId} status={status} durationMs={result.Duration.TotalMilliseconds:F0} decisions={result.Decisions.Count} reclaimedBytes={reclaimedBytes} retainedUndecidable={retainedUndecidable} unfinishedGoalBounded={unfinishedGoalBounded} escalated={escalated} escalatedBytes={escalatedBytes} mtpUnreclaimableDirectoriesUnmeasured={mtpUnreclaimableDirectoriesUnmeasured} mtpUnattributedExamined={mtpUnattributed.Examined} mtpUnattributedReclaimed={mtpUnattributed.Reclaimed} mtpUnattributedRetainedLive={mtpUnattributed.RetainedLive} mtpUnattributedRetainedYoung={mtpUnattributed.RetainedYoung} mtpUnattributedBytesReclaimed={mtpUnattributed.BytesReclaimed} deferred={deferred} {StorageRetentionPartialStop.FormatDetail(stop)} actions={actions} reasons={reasons} retainedBytesByReason={retainedBytesByReason}";
    }

    internal static void AppendArtifactRetentionReceipt(
        SqliteRunEventStore store,
        StorageRetentionResult result,
        DateTimeOffset occurredAt)
    {
        var status = ArtifactRetentionStatus(result);
        var stop = ResolvePartialStop(result, status, LatestArtifactRetentionState(store));
        AppendArtifactRetentionReceipt(store, result, occurredAt, status, stop,
            FormatArtifactRetentionReceipt(result, status, stop));
    }

    private static void AppendArtifactRetentionReceipt(
        SqliteRunEventStore store,
        StorageRetentionResult result,
        DateTimeOffset occurredAt,
        string status,
        StorageRetentionPartialStop? stop,
        string detail)
    {
        const int decisionLimit = 256;
        var destructive = result.Decisions
            .Where(decision => decision.Action is
                EvidenceRetentionAction.Deleted or
                EvidenceRetentionAction.Compressed)
            .ToArray();
        var keptDestructive = destructive.Take(decisionLimit).ToArray();
        var decisions = keptDestructive
            .Concat(result.Decisions
                .Where(decision => decision.Action is not (
                    EvidenceRetentionAction.Deleted or
                    EvidenceRetentionAction.Compressed))
                .Take(Math.Max(0, decisionLimit - keptDestructive.Length)))
            .ToArray();
        var truncated = result.Decisions.Count > decisions.Length;
        var reclaimedBytes = result.Decisions.Sum(decision => decision.BytesReclaimed);
        var mtpUnattributed = GetMtpUnattributedRetentionCounters(result);
        var mtpUnreclaimableDirectoriesUnmeasured = result.Decisions.Count(decision =>
            decision.Family == EvidenceArtifactFamily.MtpTestRuns &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable);
        var retainedUndecidable = result.Decisions.Count(decision =>
            decision.Action == EvidenceRetentionAction.RetainedUndecidable);
        var unfinishedGoalBounded = CountUnfinishedGoalDecisions(result);
        var payload = JsonSerializer.SerializeToNode(new
        {
            policyVersion = EvidenceRetentionPolicy.Version,
            result.SweepId,
            result.WorkerArtifactsDeleted,
            result.WorkerLogsCompressed,
            result.SuccessfulTrxReceiptsWritten,
            result.AcceptanceArtifactsDeleted,
            result.PromptArtifactsDeleted,
            result.GoalJournalsArchived,
            reclaimedBytes,
            retainedUndecidable,
            unfinishedGoalBounded,
            escalated = result.Escalations.Count,
            escalatedBytes = result.Escalations.Sum(item => item.Bytes),
            escalations = result.Escalations.Take(decisionLimit).Select(item => new
            {
                family = item.Family.ToString(), reason = item.Reason, path = item.Path,
                bytes = item.Bytes, goalId = item.GoalId
            }).ToArray(),
            mtpUnreclaimableDirectoriesUnmeasured,
            mtpUnattributedExamined = mtpUnattributed.Examined,
            mtpUnattributedReclaimed = mtpUnattributed.Reclaimed,
            mtpUnattributedRetainedLive = mtpUnattributed.RetainedLive,
            mtpUnattributedRetainedYoung = mtpUnattributed.RetainedYoung,
            mtpUnattributedBytesReclaimed = mtpUnattributed.BytesReclaimed,
            durationMs = result.Duration.TotalMilliseconds,
            decisionsTruncated = truncated,
            destructiveDecisionsDropped = destructive.Length - keptDestructive.Length,
            totalDecisionCount = result.Decisions.Count,
            decisions,
            retainedBytesByReason = result.RetainedBytesByReason,
            interruptedCursorFamily = result.InterruptedCursorFamily,
            cursorProgress = result.CursorProgress.Select(entry => new
            {
                family = entry.Family,
                lastCompletedGoalDirectoryName = entry.LastCompletedGoalDirectoryName,
                complete = entry.Complete
            })
        })!.AsObject();
        StorageRetentionPartialStop.WritePayload(payload, stop);
        store.AppendAsync(new RunEventAppend(
            RunEventTypes.EvidenceRetention,
            GoalId: null,
            Operation: ArtifactRetentionOperation,
            Status: status switch
            {
                "failed" => "Failed",
                "partial-failed" => "Failed",
                "partial" or "deferred" => "Partial",
                _ => "Completed"
            },
            Detail: detail,
            PayloadJson: payload.ToJsonString(),
            OccurredAt: occurredAt))
            .GetAwaiter()
            .GetResult();
    }

    private static int CountUnfinishedGoalDecisions(StorageRetentionResult result) =>
        result.Decisions.Count(decision => decision.Reason.StartsWith("unfinished-goal-", StringComparison.Ordinal));

    private static (
        int Examined,
        int Reclaimed,
        int RetainedLive,
        int RetainedYoung,
        long BytesReclaimed) GetMtpUnattributedRetentionCounters(StorageRetentionResult result)
    {
        var decisions = result.Decisions
            .Where(decision =>
                decision.Family == EvidenceArtifactFamily.MtpTestRuns &&
                decision.AttemptId?.Equals("unowned", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        return (
            decisions.Length,
            decisions.Count(decision => decision.Action == EvidenceRetentionAction.Deleted),
            decisions.Count(decision => decision.Reason == "mtp-unattributed-owner-is-live"),
            decisions.Count(decision => decision.Reason == "mtp-unattributed-is-young"),
            decisions.Sum(decision => decision.BytesReclaimed));
    }

    private static StorageRetentionResult WithReceiptPersistenceFailure(
        StorageRetentionResult result,
        string runEventStorePath,
        Exception exception) =>
        result with
        {
            Decisions = result.Decisions.Append(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.RunEvents,
                    EvidenceRetentionAction.Failed,
                    Path.GetFullPath(runEventStorePath),
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    "receipt-persistence-failed",
                    FailureExceptionType: exception.GetType().Name))
                .ToArray()
        };

    private static StorageRetentionPartialStop? ResolvePartialStop(
        StorageRetentionResult result,
        string status,
        LatestArtifactRetentionReceipt? previous) =>
        status == "partial" ? StorageRetentionPartialStop.Select(result, previous?.PartialStop) : null;

    private static string ArtifactRetentionStatus(StorageRetentionResult result)
    {
        if (result.Failed)
        {
            return result.Decisions.Sum(decision => decision.BytesReclaimed) > 0 ? "partial-failed" : "failed";
        }

        if (result.Decisions.Any(decision => decision.Action == EvidenceRetentionAction.RetainedUndecidable))
        {
            return "partial";
        }

        if (result.Decisions.Any(decision => decision.Action == EvidenceRetentionAction.DeferredLease))
        {
            return "deferred";
        }

        return result.Decisions.Any(StorageRetentionPartialStop.IsDeferred) ? "partial" : "completed";
    }

    private static string FormatDecisionCounts(
        IReadOnlyList<EvidenceRetentionDecision> decisions,
        Func<EvidenceRetentionDecision, string> selector) =>
        string.Join(",", decisions
            .GroupBy(selector, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{Sanitize(group.Key)}:{group.Count()}"));

    private static LatestArtifactRetentionReceipt? LatestArtifactRetentionState(
        SqliteRunEventStore store)
    {
        try
        {
            var latestArtifact = store.ReadLatestAsync(
                    RunEventTypes.EvidenceRetention,
                    ArtifactRetentionOperation)
                .GetAwaiter()
                .GetResult();
            return latestArtifact is null
                ? null
                : new LatestArtifactRetentionReceipt(
                    latestArtifact.OccurredAt,
                    string.Equals(latestArtifact.Status, "Failed", StringComparison.OrdinalIgnoreCase),
                    StorageRetentionPartialStop.ReadPrevious(latestArtifact));
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? LatestVacuumMarker(SqliteRunEventStore store)
    {
        try
        {
            return store.ReadLatestAsync(RunEventTypes.RunEventMaintenance, VacuumOperation)
                .GetAwaiter()
                .GetResult()
                ?.OccurredAt;
        }
        catch
        {
            return null;
        }
    }

    private static LatestMaintenanceReceipt? LatestMaintenanceState(SqliteRunEventStore store)
    {
        try
        {
            var record = store.ReadLatestAsync(RunEventTypes.RunEventMaintenance, Operation)
                .GetAwaiter()
                .GetResult();
            if (record is null || string.IsNullOrWhiteSpace(record.PayloadJson))
                return null;

            using var document = JsonDocument.Parse(record.PayloadJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("disposition", out var dispositionProperty) ||
                !Enum.TryParse<SqliteMaintenanceDisposition>(
                    dispositionProperty.GetString(), ignoreCase: true, out var disposition))
            {
                return null;
            }

            DateTimeOffset? nextAttemptAt = null;
            if (root.TryGetProperty("nextAttemptAt", out var nextProperty) &&
                nextProperty.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(
                    nextProperty.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                nextAttemptAt = parsed;
            }

            var noProgressAttempts = root.TryGetProperty("consecutiveNoProgressAttempts", out var attemptsProperty) &&
                attemptsProperty.TryGetInt32(out var parsedAttempts)
                ? Math.Max(0, parsedAttempts)
                : 0;

            return new LatestMaintenanceReceipt(record.OccurredAt, disposition, nextAttemptAt, noProgressAttempts);
        }
        catch
        {
            return null;
        }
    }

    private static void TryAppendVacuumReceipt(
        SqliteRunEventStore store,
        RunEventMaintenanceResult result,
        DateTimeOffset occurredAt)
    {
        try
        {
            store.AppendAsync(new RunEventAppend(
                RunEventTypes.RunEventMaintenance,
                GoalId: null,
                Operation: VacuumOperation,
                Status: "Completed",
                Detail: $"RUN_EVENTS_VACUUM status=completed bytesBefore={result.BytesBefore} bytesAfter={result.BytesAfter}",
                PayloadJson: JsonSerializer.Serialize(new
                {
                    result.BytesBefore,
                    result.BytesAfter,
                    result.VacuumCompleted
                }),
                OccurredAt: occurredAt))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Vacuum receipts are scheduling hints; the next off-peak window safely retries if one is lost.
        }
    }

    private static DateTimeOffset? LatestMaintenanceMarker(SqliteRunEventStore store, string conductEventsLogPath)
    {
        DateTimeOffset? latest = null;
        try
        {
            latest = store.ReadLatestAsync(RunEventTypes.RunEventMaintenance, Operation)
                .GetAwaiter()
                .GetResult()
                ?.OccurredAt;
        }
        catch
        {
        }

        var journalLatest = TryReadLatestJournalMaintenance(conductEventsLogPath);
        if (journalLatest is not null && (latest is null || journalLatest > latest))
        {
            latest = journalLatest;
        }

        return latest;
    }

    private static DateTimeOffset? TryReadLatestJournalMaintenance(string conductEventsLogPath)
    {
        try
        {
            if (!File.Exists(conductEventsLogPath))
            {
                return null;
            }

            DateTimeOffset? latest = null;
            foreach (var line in File.ReadLines(conductEventsLogPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("eventKind", out var kind) ||
                    !string.Equals(kind.GetString(), "run-events-maintenance", StringComparison.Ordinal))
                {
                    continue;
                }

                if (root.TryGetProperty("timestamp", out var timestamp) &&
                    DateTimeOffset.TryParse(timestamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) &&
                    (latest is null || parsed > latest))
                {
                    latest = parsed;
                }
            }

            return latest;
        }
        catch
        {
            return null;
        }
    }

    private static void TryAppendJournal(
        ConductEventLogWriter journal,
        string eventKind,
        string detail,
        DateTimeOffset timestamp)
    {
        try
        {
            journal.Append(eventKind, null, detail, timestamp);
        }
        catch
        {
        }
    }

    private static string Sanitize(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "none"
            : value.ReplaceLineEndings(" ").Replace(' ', '_');
}

internal sealed record LatestMaintenanceReceipt(
    DateTimeOffset OccurredAt,
    SqliteMaintenanceDisposition Disposition,
    DateTimeOffset? NextAttemptAt,
    int ConsecutiveNoProgressAttempts);

internal sealed record LatestArtifactRetentionReceipt(
    DateTimeOffset OccurredAt,
    bool Failed,
    StorageRetentionPartialStop.Previous? PartialStop);

internal sealed record RunEventMaintenanceCadenceResult(
    bool Attempted,
    bool Skipped,
    bool Deferred,
    bool Failed,
    string? Reason,
    RunEventMaintenanceResult? Maintenance,
    StorageRetentionResult? ArtifactRetention = null);
