using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record StorageRetentionGoal(
    string GoalId,
    GoalStatus Status,
    IReadOnlyDictionary<string, WorkTaskStatus> TaskStatuses,
    IReadOnlyCollection<string>? PromptPaths = null,
    bool IsStoreStandIn = false,
    DateTimeOffset? TerminalAt = null)
{
    public bool IsTerminal => Status is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded;

    public static StorageRetentionGoal FromSnapshot(GoalSnapshot snapshot)
    {
        var promptPaths = snapshot.Tasks
            .SelectMany(task => (task.DispatchHistory ?? []).Append(task.LastDispatch))
            .Where(dispatch => !string.IsNullOrWhiteSpace(dispatch?.PromptPath))
            .Select(dispatch => Path.GetFullPath(dispatch!.PromptPath!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(
            snapshot.Id,
            snapshot.Status,
            snapshot.Tasks.ToDictionary(task => task.Id, task => task.Status, StringComparer.OrdinalIgnoreCase),
            promptPaths,
            TerminalAt: TerminalGoalEvidenceAging.ResolveTerminalAt(snapshot.Status,
                snapshot.Timeline.Select(item => item.OccurredAt), snapshot.TerminatedAt));
    }
}

internal sealed record EvidenceRetentionEscalation(
    EvidenceArtifactFamily Family, string Reason, string Path, long Bytes, string? GoalId);

internal sealed record StorageRetentionResult(
    int WorkerArtifactsDeleted,
    int WorkerLogsCompressed,
    int SuccessfulTrxReceiptsWritten,
    int AcceptanceArtifactsDeleted,
    int PromptArtifactsDeleted,
    int GoalJournalsArchived,
    string SweepId,
    IReadOnlyList<EvidenceRetentionDecision> Decisions,
    TimeSpan Duration = default)
{
    public bool Failed => Decisions.Any(decision => decision.Action == EvidenceRetentionAction.Failed);

    public IReadOnlyList<EvidenceRetentionEscalation> Escalations { get; init; } = [];

    public IReadOnlyList<StorageRetentionResumeCursor.FamilyProgress> CursorProgress { get; init; } = [];
    public string? InterruptedCursorFamily { get; init; }

    // Counts only bytes observed under a writer lease and covered by decisions for the two attempt families.
    public IReadOnlyDictionary<string, long> RetainedBytesByReason { get; init; } =
        StorageRetentionMaintenance.SumRetainedAttemptBytes([]);

    public int UnfinishedGoalsPastAgeLimit { get; init; }
    public int UnfinishedGoalsWithinAgeLimit { get; init; }

    public long AcceptanceEvidenceReclaimableAllocatedBytes { get; init; }
    public long AcceptanceEvidenceProtectedAllocatedBytes { get; init; }
    public long AcceptanceEvidenceUnresolvedAllocatedBytes { get; init; }
    public long AcceptanceEvidenceReparsePoints { get; init; }
    public bool AcceptanceEvidenceMeasurementComplete { get; init; }

    public int PreReviewDirectoriesVisited { get; init; }
    public int PreReviewDirectoryFailures { get; init; }

    internal IReadOnlyDictionary<string, AcceptanceArtifactOwnerBackfill.Outcome> AcceptanceArtifactOwnerBackfills { get; init; } =
        ReadOnlyDictionary<string, AcceptanceArtifactOwnerBackfill.Outcome>.Empty;
}

internal static partial class StorageRetentionMaintenance
{
    private static readonly (string Directory, EvidenceArtifactFamily Family)[] AttemptRoots =
    [
        ("acceptance-gate-attempts", EvidenceArtifactFamily.AcceptanceGateAttempts),
        ("pre-review-evidence-attempts", EvidenceArtifactFamily.PreReviewEvidenceAttempts)
    ];

    internal static string? AttemptCursorFamily(EvidenceArtifactFamily family) =>
        Array.Find(AttemptRoots, root => root.Family == family).Directory;

    internal static readonly TimeSpan WorkerCompressionAge = TimeSpan.FromDays(1);
    internal static readonly TimeSpan WorkerDeletionAge = TimeSpan.FromDays(14);
    internal static readonly TimeSpan AcceptanceArtifactMaxAge = TimeSpan.FromDays(14);
    internal const string UnfinishedEvidenceWithinAgeLimit = "unfinished-goal-evidence-within-age-limit";
    internal const string UnfinishedEvidencePastAgeLimit = "unfinished-goal-evidence-past-age-limit";
    internal const string UnfinishedEvidenceUnreducible = "unfinished-goal-evidence-unreducible-past-age-limit";
    internal const string UnfinishedAttemptUnreconciled = "unfinished-goal-attempt-unreconciled-past-age-limit";
    internal const string UnfinishedEvidenceNotSummarized = "unfinished-goal-evidence-not-summarized";
    internal static readonly TimeSpan MtpResultMaxAge = TimeSpan.FromDays(14);
    internal static readonly TimeSpan MtpUnattributedMaxAge = TimeSpan.FromHours(48);
    internal static readonly TimeSpan MtpUnattributedMinAge = TimeSpan.FromMinutes(30);
    private const string ProtectedVerboseReclaimReason = "protected-attempt-verbose-past-terminal-window";
    private const string HostSharedCacheSkipReason = "host-shared-cache-owned-by-other-workspace";
    internal const long AcceptanceArtifactMaxBytesPerGoal = 256L * 1024 * 1024;
    // Allow the project the equivalent of sixteen 256 MiB per-goal allowances.
    internal const long AcceptanceEvidenceProjectMaxAllocatedBytes = 4L * 1024 * 1024 * 1024;
    internal const long MtpUnattributedMaxBytes = 2L * 1024 * 1024 * 1024;
    internal const int MtpResultMaxRetainedDirectories = 100;
    internal const int MtpUnattributedReclaimsPerSweep = 400;

    [GeneratedRegex("^(?<dispatch>(?<goal>[0-9a-f]{8})-(?<task>[0-9a-f]{8})-[0-9]{14}(?:-[0-9a-f]{32}(?=\\.))?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DispatchArtifactNameRegex();

    [GeneratedRegex("^p[0-9A-Fa-f]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MtpProcessRootNameRegex();

    public static StorageRetentionResult Run(
        OrchestratorWorkspace workspace,
        IEnumerable<Goal> goals,
        DateTimeOffset now,
        string? mtpResultsRoot = null)
    {
        var retentionGoals = goals.Select(goal => new StorageRetentionGoal(
            goal.Id.Value,
            goal.Status,
            goal.Tasks.ToDictionary(task => task.Id.Value, task => task.Status, StringComparer.OrdinalIgnoreCase),
            goal.Tasks
                .Select(task => task.LastDispatch?.PromptPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetFullPath(path!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            TerminalAt: TerminalGoalEvidenceAging.ResolveTerminalAt(goal.Status,
                goal.Timeline.Select(item => item.OccurredAt), goal.MetadataTerminatedAt)))
            .ToArray();
        // An explicit root avoids process-wide LOCALAPPDATA steering; the retention-test
        // hypothesis for the earlier temp-root losses remains unconfirmed.
        return Run(
            workspace.LogDirectory,
            workspace.OrchestratorDirectory,
            workspace.ExecutionDirectory,
            retentionGoals,
            now,
            mtpResultsRoot: mtpResultsRoot ?? DefaultMtpResultsRoot(),
            treeOutputStoreMaxBytes: ConductorAutonomyPolicy
                .LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory)).TreeOutputStoreMaxBytes);
    }

    internal static StorageRetentionGoalLoadResult LoadPersistedGoals(
        ITransactionalOrchestratorStateRepository stateRepository)
    {
        GoalId[] goalIds;
        try
        {
            goalIds = stateRepository.ListConductLoopGoalMetadataAsync().GetAwaiter().GetResult()
                .Select(summary => new GoalId(summary.Id)).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], ex.GetType().Name, []);
        }
        var goals = new List<StorageRetentionGoal>(goalIds.Length);
        var failures = new List<StorageRetentionGoalLoadIssue>();
        foreach (var goalId in goalIds)
        {
            GoalSnapshot? snapshot;
            var loadFailed = false;
            try { snapshot = stateRepository.LoadGoalAsync(goalId).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new StorageRetentionGoalLoadIssue(goalId.Value,
                    "goal-snapshot-load-failed", ex.GetType().Name));
                snapshot = null;
                loadFailed = true;
            }
            if (snapshot is not null)
            {
                goals.Add(StorageRetentionGoal.FromSnapshot(snapshot));
            }
            else
            {
                if (!loadFailed)
                    failures.Add(new StorageRetentionGoalLoadIssue(goalId.Value,
                        "goal-snapshot-missing", null));
                goals.Add(new StorageRetentionGoal(goalId.Value, GoalStatus.Active,
                    new Dictionary<string, WorkTaskStatus>(), IsStoreStandIn: true));
            }
        }

        return new(goals, null, failures);
    }

    internal static IReadOnlyCollection<string> SelectGoalOperationPrunableIds(
        IEnumerable<StorageRetentionGoal> goals) =>
        goals
            .Where(goal => goal.Status is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded)
            .Select(goal => goal.GoalId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal static StorageRetentionResult Run(
        string logDirectory,
        string orchestratorDirectory,
        string executionDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        Action? beforeGoalJournalArchiveForTests = null,
        string? mtpResultsRoot = null,
        long? acceptanceArtifactMaxBytesForTests = null,
        long? acceptanceEvidenceProjectMaxAllocatedBytesForTests = null,
        Action<string>? beforeAttemptCandidateDeletionForTests = null,
        Action<string>? beforeMtpCandidateDeletionForTests = null,
        long? mtpUnattributedMaxBytesForTests = null,
        int? mtpUnattributedReclaimsPerSweepForTests = null,
        Func<int, bool>? mtpProcessHasExitedForTests = null,
        StorageRetentionReclaimOptions? reclaimOptions = null,
        StorageRetentionGoalLoadResult? goalLoad = null,
        Action<string>? beforeEachAttemptCandidateDeletionForTests = null,
        Func<string, IEnumerable<string>>? attemptDirectoryEnumeratorForTests = null,
        Action<AttemptDirectoryPassStats>? attemptDirectoryPassObserverForTests = null,
        StorageHealthSnapshotWriter? storageHealthSnapshotWriter = null,
        string? workerBuildScopeToolCacheRoot = null,
        long? treeOutputStoreMaxBytes = null,
        HostSharedCacheOwnership? hostSharedCacheOwnership = null,
        string? relaunchBuildCacheParent = null,
        Action<string>? attemptRecordParseObserverForTests = null,
        Action<string>? terminalAttemptEnumerationObserverForTests = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(
            acceptanceEvidenceProjectMaxAllocatedBytesForTests.GetValueOrDefault(),
            nameof(acceptanceEvidenceProjectMaxAllocatedBytesForTests));
        var decisions = new List<EvidenceRetentionDecision>();
        var attemptDecisions = new AttemptRetentionDecisions(decisions);
        var sweepId = Guid.NewGuid().ToString("N");
        var startedTimestamp = Stopwatch.GetTimestamp();
        var reclaim = reclaimOptions ?? StorageRetentionReclaimOptions.Default;
        using var lease = new Mutex(false, LeaseNameFor(orchestratorDirectory));
        var ownsLease = false;
        try
        {
            try
            {
                ownsLease = lease.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                ownsLease = true;
            }

            if (!ownsLease)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.RunEvents,
                    EvidenceRetentionAction.DeferredLease,
                    orchestratorDirectory,
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    "sweep-lease-unavailable"));
                return new StorageRetentionResult(
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    sweepId,
                    decisions,
                    Stopwatch.GetElapsedTime(startedTimestamp));
            }

            AcceptanceEvidenceByteBudget? acceptanceBudget = null;
            StorageRetentionResumeCursor? cursor = null;
            IReadOnlyList<StorageRetentionResumeCursor.FamilyProgress> cursorProgress;
            try
            {
                if (!goals.Any(goal => !goal.IsStoreStandIn))
                {
                    decisions.Add(new EvidenceRetentionDecision(EvidenceArtifactFamily.RunEvents,
                        EvidenceRetentionAction.RetainedUndecidable, orchestratorDirectory, null,
                        EvidenceOwnerResolution.Unrecorded,
                        goalLoad?.ListingFailureExceptionType is not null
                            ? "goal-store-load-failed-goal-rules-skipped"
                            : goals.Count == 0
                                ? "goal-store-empty-goal-rules-skipped"
                                : "goal-store-snapshots-unavailable-goal-rules-skipped",
                        FailureExceptionType: goalLoad?.ListingFailureExceptionType));
                }
                foreach (var failure in goalLoad?.SnapshotFailures ?? [])
                    decisions.Add(new EvidenceRetentionDecision(EvidenceArtifactFamily.RunEvents,
                        EvidenceRetentionAction.RetainedUndecidable, orchestratorDirectory,
                        failure.GoalId, EvidenceOwnerResolution.Unrecorded,
                        failure.Reason, FailureExceptionType: failure.ExceptionType));
                SweepWorkerArtifacts(logDirectory, goals, now, reclaim, decisions);
                SweepOperatorLogs(logDirectory, now, reclaim, decisions);
                SweepConductEventGenerations(logDirectory, now, reclaim, decisions);
                ConductorDiagnosticDumpRetention.Sweep(logDirectory, now, decisions);
                PreUpgradeBackupRetention.Sweep(orchestratorDirectory, now, decisions);
                if (hostSharedCacheOwnership is null or { OwnsHostSharedCaches: true })
                {
                    RelaunchBuildCacheRetention.Sweep(
                        relaunchBuildCacheParent ?? RelaunchBuildCacheIdentity.Parent, executionDirectory, now, decisions);
                    WorkerBuildScopeToolCacheRetention.Sweep(workerBuildScopeToolCacheRoot, now, decisions);
                }
                else
                {
                    var owner = hostSharedCacheOwnership.OwnerRoot ?? "none";
                    decisions.Add(new(EvidenceArtifactFamily.RelaunchBuildCaches, EvidenceRetentionAction.Preserved,
                        owner, null, EvidenceOwnerResolution.Unrecorded, HostSharedCacheSkipReason));
                    decisions.Add(new(EvidenceArtifactFamily.WorkerBuildScopeToolCaches, EvidenceRetentionAction.Preserved,
                        owner, null, EvidenceOwnerResolution.Unrecorded, HostSharedCacheSkipReason));
                }
                LogDirectoryFamilyRetention.Sweep(logDirectory, goals, now, reclaim.ProtectedOperatorLogPaths, decisions);
                LandedMergeTrainEvidenceRetention.Sweep(orchestratorDirectory, goals, now, decisions);
                MergeTrainEvidenceRetention.Sweep(orchestratorDirectory, goals, now, decisions);
                CohortAcceptanceEvidenceRetention.Sweep(orchestratorDirectory, goals, now, decisions);
                OperatorEvidenceTraceRetention.Sweep(orchestratorDirectory, now, decisions);
                WorkerSandboxTempRetention.Sweep(executionDirectory, goals, now, decisions);
                var retainedMtpAttemptOwnerKeys = SweepMtpResults(
                    mtpResultsRoot,
                    orchestratorDirectory,
                    goals,
                    now,
                    hostSharedCacheOwnership,
                    beforeMtpCandidateDeletionForTests,
                    mtpUnattributedMaxBytesForTests ?? MtpUnattributedMaxBytes,
                    mtpUnattributedReclaimsPerSweepForTests ?? MtpUnattributedReclaimsPerSweep,
                    mtpProcessHasExitedForTests,
                    reclaim,
                    decisions);
                cursor = StorageRetentionResumeCursor.Open(orchestratorDirectory, now, RunEventMaintenanceCadence.Interval);
                acceptanceBudget = SweepAcceptanceArtifacts(
                    orchestratorDirectory,
                    goals,
                    now,
                    sweepId,
                    acceptanceArtifactMaxBytesForTests ?? AcceptanceArtifactMaxBytesPerGoal,
                    acceptanceEvidenceProjectMaxAllocatedBytesForTests ?? AcceptanceEvidenceProjectMaxAllocatedBytes,
                    retainedMtpAttemptOwnerKeys,
                    beforeAttemptCandidateDeletionForTests,
                    reclaim,
                    attemptDecisions,
                    beforeEachAttemptCandidateDeletionForTests,
                    attemptDirectoryEnumeratorForTests,
                    attemptDirectoryPassObserverForTests, cursor, attemptRecordParseObserverForTests,
                    terminalAttemptEnumerationObserverForTests);
                SweepPrompts(orchestratorDirectory, goals, now, reclaim, decisions);
                RecordGoalEventPreservation(orchestratorDirectory, goals, decisions);
                beforeGoalJournalArchiveForTests?.Invoke();
                ArchiveGoalJournals(executionDirectory, goals, decisions);
                CompressTerminalGoalJournals(executionDirectory, goals, now, reclaim, decisions);
                cursorProgress = cursor.Snapshot();
                cursor.Complete();
            }
            catch (Exception ex)
            {
                cursorProgress = cursor?.Snapshot() ?? [];
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.RunEvents,
                    EvidenceRetentionAction.Failed,
                    orchestratorDirectory,
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    "sweep-failed",
                    FailureExceptionType: ex.GetType().Name));
            }

            if (!decisions.Any(decision => decision.Action == EvidenceRetentionAction.Failed))
                (storageHealthSnapshotWriter ?? StorageHealthSnapshotWriter.Default)
                    .Publish(orchestratorDirectory, now, decisions, AcceptanceHeldEvidenceSummary.FromDecisions(decisions).Rows,
                        treeOutputStoreMaxBytes);

            var (pastAgeLimit, withinAgeLimit) = attemptDecisions.CountUnfinishedGoalsByAge();
            var escalations = attemptDecisions.BuildEscalations(goals, now, reclaim);
            // Directory explanations belong in the ledger only. File decisions own the budget and escalations.
            decisions.AddRange(attemptDecisions.DirectoryExplanations);
            return BuildResult(sweepId, decisions, attemptDecisions.RetainedBytes()) with
            {
                Duration = Stopwatch.GetElapsedTime(startedTimestamp),
                Escalations = escalations,
                UnfinishedGoalsPastAgeLimit = pastAgeLimit,
                UnfinishedGoalsWithinAgeLimit = withinAgeLimit,
                CursorProgress = cursorProgress,
                InterruptedCursorFamily = cursor?.ActiveFamily,
                AcceptanceArtifactOwnerBackfills = attemptDecisions.OwnerBackfills,
                AcceptanceEvidenceReclaimableAllocatedBytes = acceptanceBudget?.Reclaimable.AllocatedBytes ?? 0,
                AcceptanceEvidenceProtectedAllocatedBytes = acceptanceBudget?.Protected.AllocatedBytes ?? 0,
                AcceptanceEvidenceUnresolvedAllocatedBytes = acceptanceBudget?.Unresolved.AllocatedBytes ?? 0,
                AcceptanceEvidenceReparsePoints = acceptanceBudget?.ReparsePoints ?? 0,
                AcceptanceEvidenceMeasurementComplete = acceptanceBudget?.MeasurementComplete ?? false,
                PreReviewDirectoriesVisited = attemptDecisions.PreReviewDirectoriesVisited,
                PreReviewDirectoryFailures = attemptDecisions.PreReviewDirectoryFailures
            };
        }
        finally
        {
            if (ownsLease)
            {
                lease.ReleaseMutex();
            }
        }
    }

    internal static string LeaseNameFor(string orchestratorDirectory)
    {
        var normalized = Path.GetFullPath(orchestratorDirectory).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"Local\\mcg-storage-retention-{hash[..24]}";
    }

    internal static string AttemptLeaseNameFor(string goalDirectory)
    {
        var normalized = Path.GetFullPath(goalDirectory).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"Local\\mcg-acceptance-artifacts-{hash[..24]}";
    }

    internal static string DefaultMtpResultsRoot()
    {
        var localApplicationData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localApplicationData))
        {
            localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(localApplicationData, "Temp", "Low", "mcg-tests");
    }

    internal static IDisposable AcquireAttemptWriterLease(
        string goalDirectory,
        TimeSpan? timeout = null,
        Action<string>? receipt = null,
        Func<string, TimeSpan, IDisposable?>? acquirer = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(30);
        var lease = (acquirer ?? ((directory, wait) => TryAcquireAttemptWriterLease(directory, wait)))(
            goalDirectory, effectiveTimeout);
        if (lease is not null)
        {
            return lease;
        }

        var detail =
            $"ACCEPTANCE_ARTIFACT_LEASE_TIMEOUT goal_directory=\"{goalDirectory}\" timeout_ms={effectiveTimeout.TotalMilliseconds:F0}";
        receipt?.Invoke(detail);
        Console.Error.WriteLine(detail);
        throw new TimeoutException(detail);
    }

    internal static IDisposable? TryAcquireAttemptWriterLease(
        string goalDirectory,
        TimeSpan? timeout = null) =>
        MutexLease.TryAcquire(AttemptLeaseNameFor(goalDirectory), timeout ?? TimeSpan.Zero);

    private static StorageRetentionResult BuildResult(
        string sweepId,
        IReadOnlyList<EvidenceRetentionDecision> decisions,
        IReadOnlyDictionary<string, long> retainedBytesByReason) =>
        new(
            decisions.Count(decision =>
                decision.Family == EvidenceArtifactFamily.DispatchLogs &&
                decision.Action == EvidenceRetentionAction.Deleted),
            decisions.Count(decision =>
                decision.Family == EvidenceArtifactFamily.DispatchLogs &&
                decision.Action == EvidenceRetentionAction.Compressed),
            decisions.Count(decision => decision.Action == EvidenceRetentionAction.ReceiptWritten),
            decisions.Count(decision =>
                (decision.Family is EvidenceArtifactFamily.AcceptanceGateAttempts or EvidenceArtifactFamily.PreReviewEvidenceAttempts) &&
                decision.Action == EvidenceRetentionAction.Deleted),
            decisions.Count(decision =>
                decision.Family == EvidenceArtifactFamily.Prompts &&
                decision.Action == EvidenceRetentionAction.Deleted),
            decisions.Count(decision =>
                decision.Family == EvidenceArtifactFamily.GoalOperationJournals &&
                decision.Reason == "retired-journal-archived"),
            sweepId,
            decisions)
        {
            RetainedBytesByReason = retainedBytesByReason
        };

    internal static IReadOnlyDictionary<string, long> SumRetainedAttemptBytes(
        IEnumerable<(EvidenceRetentionDecision Decision, long Bytes)> observations) =>
        SumRetainedAttemptBytes(observations.Select(observation => (observation.Decision, observation.Bytes, (string?)null)));

    private static IReadOnlyDictionary<string, long> SumRetainedAttemptBytes(
        IEnumerable<(EvidenceRetentionDecision Decision, long Bytes, string? ByteReason)> observations)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["count-bound"] = 0,
            ["protected-attempt"] = 0,
            ["referenced-artifact"] = 0,
            ["owner-unresolved-or-ambiguous"] = 0,
            ["sweep-incomplete"] = 0
        };
        foreach (var (decision, bytes, byteReason) in observations)
        {
            if (decision.Action == EvidenceRetentionAction.Deleted ||
                (bytes == 0 && !EvidenceRetentionPolicy.IsOwnerRecordFaultReason(decision.Reason))) continue;
            var group = byteReason ?? RetainedByteGroup(decision);
            totals[group] = totals.GetValueOrDefault(group) + bytes;
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, long>(totals);
    }

    private static string RetainedByteGroup(EvidenceRetentionDecision decision) => decision.Reason switch
    {
        // Preserve the existing receipt groups for protection, references, bounds and common sweep deferrals.
        "artifact-owner-unresolved" or "artifact-owner-ambiguous" or
            "trx-attempt-ownership-unresolved" or "trx-attempt-ownership-ambiguous" or
            "goal-directory-has-no-unique-full-id-owner" or "artifact-owner-changed-before-effect" or
            "goal-attributed-artifact-retained" => "owner-unresolved-or-ambiguous",
        "final-attempt" or "last-failing-attempt" or "protected-attempt" => "protected-attempt",
        "retained-test-artifact-owner-metadata" or "retained-attempt-owner-metadata" or "trx-identities-preserved" or
            "finished-attempt-keep-set" => "referenced-artifact",
        "within-retention-bounds" or "byte-bound-unsatisfiable-fresh-evidence" or
            "within-grace-period" or "terminal-attempt-unit-retained" => "count-bound",
        "attempt-is-unreconciled" or "attempt-measure-failed" or "attempt-delete-failed" => "sweep-incomplete",
        FinishedAttemptEvidenceSummary.FailureReason or FinishedSummarySourceChangedReason or
            TerminalGoalMetadataLessAttemptReclaim.NoAttemptMetadataReason or
            TerminalGoalMetadataLessAttemptReclaim.SummaryArtifactReason or
            TerminalGoalMetadataLessAttemptReclaim.CoveredSiblingDeferredReason or
            TerminalGoalMetadataLessAttemptReclaim.UncoveredSiblingReason or
            TerminalGoalMetadataLessAttemptReclaim.NoTrxGroupReason or
            UnfinishedEvidenceWithinAgeLimit or UnfinishedEvidencePastAgeLimit or UnfinishedEvidenceUnreducible or
            UnfinishedAttemptUnreconciled or UnfinishedEvidenceNotSummarized or
            MissingAttemptIdentity or MismatchedAttemptIdentity or
            "artifact-owner-record-malformed" or "artifact-owner-record-unsupported-format" or
            "artifact-owner-record-identity-mismatch" or "artifact-owner-record-conflicting" or
            "attempt-evidence-reparse-point" or "goal-directory-sweep-failed" or "operator-attempt-enumeration-failed" or
            "attempt-writer-lease-unavailable" or "acceptance-holder-unsettled" or "non-terminal-evidence" or
            "live-progress-retains-directory" or "live-progress-invocation-live" or
            "live-progress-liveness-evidence-unavailable" or "live-progress-delete-failed" or
            "trx-is-unreadable-or-has-no-test-identities" or "exclusive-delete-failed" or
            "authoritative-ownership-index" or "attempt-became-unreconciled-before-effect" or
            "retention-facts-changed-before-effect" or "candidate-changed-before-effect" or
            "candidate-path-left-goal-directory" or "retention-facts-changed-during-sweep" or
            "attempt-became-unreconciled-after-effect" or "terminal-attempt-enumeration-failed" or
            "terminal-attempt-measure-failed" or "empty-attempt-directory-delete-failed" => decision.Reason,
        // Keep diagnostic details on decisions while using stable keys in the receipt.
        var reason when reason.StartsWith("attempt-metadata-unreadable:", StringComparison.Ordinal) =>
            "attempt-metadata-unreadable",
        var reason when reason.StartsWith("post-effect-fact-refresh-failed:", StringComparison.Ordinal) =>
            "post-effect-fact-refresh-failed",
        var reason when reason.StartsWith("live-progress-held-by:", StringComparison.Ordinal) => "live-progress-held-by",
        var reason when reason.StartsWith("live-progress-invocation-live; live-progress-held-by:", StringComparison.Ordinal) =>
            "live-progress-invocation-live",
        _ => "other"
    };

    internal static bool IsMetadataLessAttemptPayload(string attemptId, string path) =>
        !GateAttemptFileKinds.IsLiveProgress(path) &&
        !Path.GetFileName(path).Equals(AcceptanceOwnerResultsRoot.OwnerResultsCreatorFileName, StringComparison.OrdinalIgnoreCase) &&
        IsFinishedAttemptPayload(attemptId, path, pastUnfinishedLimit: false);

    private sealed class AttemptRetentionDecisions(List<EvidenceRetentionDecision> decisions)
    {
        private readonly Dictionary<string, (EvidenceRetentionDecision Decision, long Bytes, string? ByteReason)> _observations =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AcceptanceArtifactOwnerBackfill.Outcome> _ownerBackfills =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(EvidenceArtifactFamily Family, string GoalId), bool> _unfinishedAttemptAge = [];

        internal List<EvidenceRetentionDecision> Decisions => decisions;
        internal List<EvidenceRetentionDecision> DirectoryExplanations { get; } = [];
        internal IReadOnlyDictionary<string, AcceptanceArtifactOwnerBackfill.Outcome> OwnerBackfills =>
            _ownerBackfills.AsReadOnly();

        internal int PreReviewDirectoriesVisited { get; private set; }
        internal int PreReviewDirectoryFailures { get; private set; }

        internal void RecordDirectoryVisit(EvidenceArtifactFamily family)
        {
            if (family == EvidenceArtifactFamily.PreReviewEvidenceAttempts)
                PreReviewDirectoriesVisited++;
        }

        internal void RecordDirectoryFailure(EvidenceArtifactFamily family, string directory, string goalId, Exception error)
        {
            decisions.Add(new EvidenceRetentionDecision(
                family, EvidenceRetentionAction.RetainedUndecidable, directory, goalId,
                EvidenceOwnerResolution.Unrecorded, "goal-directory-sweep-failed", FailureExceptionType: error.GetType().Name));
            if (family == EvidenceArtifactFamily.PreReviewEvidenceAttempts)
                PreReviewDirectoryFailures++;
        }

        internal void RecordOwnerBackfill(string goalDirectory, AcceptanceArtifactOwnerBackfill.Outcome outcome) =>
            _ownerBackfills[Path.GetFullPath(goalDirectory)] = outcome;

        internal IReadOnlyDictionary<string, long> RetainedBytes() =>
            SumRetainedAttemptBytes(_observations.Values);

        internal void RecordUnfinishedAttemptAge(EvidenceArtifactFamily family, string goalId, bool pastLimit) =>
            _unfinishedAttemptAge[(family, goalId.ToUpperInvariant())] = pastLimit;

        internal (int Past, int Within) CountUnfinishedGoalsByAge()
        {
            // Any within-limit store puts the goal's newest observed evidence within the limit.
            var ageByGoal = _unfinishedAttemptAge.GroupBy(entry => entry.Key.GoalId)
                .Select(stores => stores.All(store => store.Value))
                .ToArray();
            return (ageByGoal.Count(pastLimit => pastLimit), ageByGoal.Count(pastLimit => !pastLimit));
        }

        internal IReadOnlyList<EvidenceRetentionEscalation> BuildEscalations(
            IReadOnlyCollection<StorageRetentionGoal> goals, DateTimeOffset now, StorageRetentionReclaimOptions reclaim)
        {
            var unfinishedGoals = goals.Where(goal => !goal.IsStoreStandIn && TerminalGoalEvidenceAging.IsUnfinished(goal))
                .Select(goal => goal.GoalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var escalations = new Dictionary<string, EvidenceRetentionEscalation>(StringComparer.OrdinalIgnoreCase);
            // A file decision takes precedence over a covering directory decision.
            foreach (var decision in decisions.AsEnumerable().Reverse()
                .Where(IsEscalationCandidate).OrderByDescending(item => item.Path.Length))
            {
                bool? pastAttemptLimit = decision.GoalId is { } goalId &&
                    _unfinishedAttemptAge.TryGetValue((decision.Family, goalId.ToUpperInvariant()), out var pastLimit)
                    ? pastLimit : null;
                var undecidable = decision.Action == EvidenceRetentionAction.RetainedUndecidable;
                if (!undecidable && pastAttemptLimit == false)
                    continue;

                if (Directory.Exists(decision.Path))
                {
                    // Run-event directory decisions describe the sweep itself and do not own its files.
                    if (decision.Family == EvidenceArtifactFamily.RunEvents)
                        continue;

                    foreach (var file in EnumerateRetentionFiles(new DirectoryInfo(decision.Path)))
                        AddFile(file.Path, file.LastWriteTimeUtc, file.Bytes);
                }
                else
                {
                    var file = new FileInfo(decision.Path);
                    if (file.Exists && TryMeasureEntry(file) is { Success: true } measure)
                    {
                        var bytes = _observations.TryGetValue(file.FullName, out var observation)
                            ? observation.Bytes : measure.Bytes;
                        AddFile(file.FullName, measure.Newest, bytes);
                    }
                }

                void AddFile(string path, DateTimeOffset lastWriteTime, long bytes)
                {
                    if (TerminalGoalEvidenceAging.IsPastUnfinishedLimit(lastWriteTime, now, reclaim) ||
                        (!undecidable && pastAttemptLimit == true))
                        escalations.TryAdd(path, new(decision.Family, decision.Reason, path, bytes, decision.GoalId));
                }
            }
            return escalations.Values.ToArray();

            bool IsEscalationCandidate(EvidenceRetentionDecision decision) =>
                decision.Action == EvidenceRetentionAction.RetainedUndecidable ||
                (decision.GoalId is { } goalId && unfinishedGoals.Contains(goalId) &&
                 decision.Action is (EvidenceRetentionAction.Preserved or EvidenceRetentionAction.DeferredLive or
                     EvidenceRetentionAction.DeferredLocked) &&
                 decision.Reason is not (UnfinishedEvidenceWithinAgeLimit or "finished-attempt-keep-set" or
                     "authoritative-ownership-index"));
        }

        internal void AddFile(EvidenceRetentionDecision decision)
        {
            if (!GateAttemptFileKinds.IsLiveProgress(decision.Path))
                AddEntry(decision, new FileInfo(decision.Path));
        }

        internal void AddLiveProgressFile(EvidenceRetentionDecision decision) =>
            AddEntry(decision, new FileInfo(decision.Path));

        internal void AddDirectory(EvidenceRetentionDecision decision, string? byteReason = null) =>
            AddEntry(decision, new DirectoryInfo(decision.Path), byteReason: byteReason);

        internal void AddEntry(EvidenceRetentionDecision decision, FileSystemInfo entry, long? observedBytes = null,
            string? byteReason = null)
        {
            // The last decision owns the entry's bytes. A deletion also supersedes an earlier observation.
            var bytes = decision.Action == EvidenceRetentionAction.Deleted
                ? 0
                : observedBytes ?? (entry is DirectoryInfo directory
                    ? EnumerateRetentionFiles(directory, static (ref FileSystemEntry child) => child.Length).Sum()
                    : TryMeasureEntry(entry).Bytes);
            decisions.Add(decision);
            _observations[entry.FullName] = (decision, bytes, byteReason);
        }

        internal void AddUnexaminedFiles(
            EvidenceRetentionDecision decision, IEnumerable<(string Path, long Bytes)> discoveredFiles)
        {
            decisions.Add(decision);
            foreach (var (path, bytes) in discoveredFiles)
                _observations.TryAdd(path, (decision, bytes, null));
        }
    }

    internal static IEnumerable<(string Path, DateTimeOffset LastWriteTimeUtc, long Bytes)> EnumerateRetentionFiles(
        DirectoryInfo directory) =>
        EnumerateRetentionFiles<(string, DateTimeOffset, long)>(directory,
            static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.LastWriteTimeUtc, entry.Length));

    private static IEnumerable<T> EnumerateRetentionFiles<T>(
        DirectoryInfo directory, FileSystemEnumerable<T>.FindTransform transform)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            yield break;

        IEnumerator<T>? files = null;
        try
        {
            while (TryReadNext())
                yield return files!.Current;
        }
        finally
        {
            files?.Dispose();
        }

        bool TryReadNext()
        {
            try
            {
                files ??= new FileSystemEnumerable<T>(directory.FullName, transform, new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory
                }.GetEnumerator();
                return files.MoveNext();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static string UnfinishedEvidenceReason(
        DateTimeOffset? anchor, DateTimeOffset now, StorageRetentionReclaimOptions reclaim) =>
        TerminalGoalEvidenceAging.IsPastUnfinishedLimit(anchor, now, reclaim)
            ? UnfinishedEvidencePastAgeLimit : UnfinishedEvidenceWithinAgeLimit;

    private static (int Deleted, int Compressed) SweepWorkerArtifacts(
        string logDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        StorageRetentionReclaimOptions reclaim,
        List<EvidenceRetentionDecision> decisions)
    {
        if (!Directory.Exists(logDirectory))
        {
            return (0, 0);
        }

        var byPrefix = goals
            .GroupBy(goal => goal.GoalId[..Math.Min(8, goal.GoalId.Length)], StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        var artifacts = Directory.EnumerateFiles(logDirectory, "*", SearchOption.TopDirectoryOnly)
            .Select(path => (Path: path, Match: DispatchArtifactNameRegex().Match(Path.GetFileName(path))))
            .ToArray();
        var dispatchArtifacts = artifacts
            .Where(artifact =>
                artifact.Match.Success &&
                byPrefix.TryGetValue(artifact.Match.Groups["goal"].Value, out var goal) &&
                goal.IsTerminal)
            .GroupBy(artifact => artifact.Match.Groups["dispatch"].Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var residueDispatches = dispatchArtifacts
            .Where(group => WorkerDispatchReclaimResidue.IsResidue(
                group.Select(artifact => Path.GetFileName(artifact.Path)).ToArray()))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dispatchFailures = dispatchArtifacts
            .ToDictionary(
                group => group.Key,
                group => !residueDispatches.Contains(group.Key) && DispatchFailed(logDirectory, group.Key),
                StringComparer.OrdinalIgnoreCase);
        var lastFailedDispatches = artifacts
            .Where(artifact =>
                artifact.Match.Success &&
                byPrefix.TryGetValue(artifact.Match.Groups["goal"].Value, out var goal) &&
                goal.IsTerminal &&
                goal.TaskStatuses.Count(pair => pair.Key.StartsWith(
                    artifact.Match.Groups["task"].Value,
                    StringComparison.OrdinalIgnoreCase)) == 1)
            .GroupBy(
                artifact => $"{artifact.Match.Groups["goal"].Value}:{artifact.Match.Groups["task"].Value}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .Select(artifact => artifact.Match.Groups["dispatch"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(dispatch => dispatchFailures[dispatch])
                .OrderByDescending(dispatch => dispatch, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault())
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyDiagnostics = Path.Combine(logDirectory, "dispatch-diagnostics.jsonl");
        if (File.Exists(legacyDiagnostics))
        {
            decisions.Add(new EvidenceRetentionDecision(
                EvidenceArtifactFamily.DispatchLogs,
                EvidenceRetentionAction.Preserved,
                legacyDiagnostics,
                null,
                EvidenceOwnerResolution.Unrecorded,
                "global-diagnostics-preserved-by-policy"));
        }

        var deleted = 0;
        var compressed = 0;
        foreach (var artifact in artifacts)
        {
            var (path, match) = artifact;
            if (!match.Success)
            {
                continue;
            }

            if (!byPrefix.TryGetValue(match.Groups["goal"].Value, out var goal))
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    EvidenceRetentionAction.RetainedUndecidable,
                    path,
                    null,
                    EvidenceOwnerResolution.AmbiguousPrefix,
                    "goal-prefix-is-unmatched-or-ambiguous"));
                continue;
            }

            if (!goal.IsTerminal)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    EvidenceRetentionAction.Preserved,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.NonTerminal,
                    UnfinishedEvidenceReason(File.GetLastWriteTimeUtc(path), now, reclaim)));
                continue;
            }

            var taskPrefix = match.Groups["task"].Value;
            var matchingTasks = goal.TaskStatuses
                .Where(pair => pair.Key.StartsWith(taskPrefix, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matchingTasks.Length != 1)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    EvidenceRetentionAction.RetainedUndecidable,
                    path,
                    goal.GoalId,
                    matchingTasks.Length == 0
                        ? EvidenceOwnerResolution.Unmatched
                        : EvidenceOwnerResolution.AmbiguousPrefix,
                    matchingTasks.Length == 0 ? "task-prefix-unmatched" : "task-prefix-ambiguous"));
                continue;
            }

            var preserveRaw = lastFailedDispatches.Contains(match.Groups["dispatch"].Value);
            if (preserveRaw)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    EvidenceRetentionAction.Preserved,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "failure-evidence"));
                continue;
            }

            var age = now - File.GetLastWriteTimeUtc(path);
            if (age > WorkerDeletionAge)
            {
                var length = SafeLength(path);
                var deletion = TryDeleteExclusive(path);
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    residueDispatches.Contains(match.Groups["dispatch"].Value)
                        ? deletion.Success ? "dispatch-residue-past-deletion-age" : "dispatch-residue-locked"
                        : deletion.Success ? "past-deletion-age" : "exclusive-delete-failed",
                    BytesAttempted: length,
                    BytesReclaimed: deletion.Success ? length : 0,
                    FailureExceptionType: deletion.ExceptionType));
                if (deletion.Success)
                {
                    deleted++;
                }
                continue;
            }

            if (age < WorkerCompressionAge || !IsRawWorkerLog(path))
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.DispatchLogs,
                    EvidenceRetentionAction.Preserved,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "within-grace-period"));
                continue;
            }

            var compression = TryCompressExclusive(path);
            decisions.Add(new EvidenceRetentionDecision(
                EvidenceArtifactFamily.DispatchLogs,
                compression.Success ? EvidenceRetentionAction.Compressed : EvidenceRetentionAction.DeferredLocked,
                path,
                goal.GoalId,
                EvidenceOwnerResolution.UniqueTerminal,
                compression.Success ? "past-compression-age" : "exclusive-compression-failed",
                FailureExceptionType: compression.ExceptionType));
            if (compression.Success)
            {
                compressed++;
            }
        }

        return (deleted, compressed);
    }

    private static bool DispatchFailed(string logDirectory, string dispatchPrefix)
    {
        var exitPath = Path.Combine(logDirectory, dispatchPrefix + ".exit.txt");
        if (DispatchExitArtifacts.TryRead(exitPath, out var exitArtifact))
        {
            return exitArtifact.ExitCode != 0;
        }

        var childExitPath = Path.Combine(logDirectory, dispatchPrefix + ".child-exit.json");
        try
        {
            if (!File.Exists(childExitPath))
            {
                // A terminal task without any durable exit artifact is the killed/hung/reaped case.
                // Preserve its raw logs because successful completion has not been positively established.
                return true;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(childExitPath));
            return document.RootElement.TryGetProperty("exitCode", out var exitCode) &&
                exitCode.ValueKind == JsonValueKind.Number &&
                exitCode.GetInt32() != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private static bool IsRawWorkerLog(string path) =>
        !path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith(".out.log", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".err.log", StringComparison.OrdinalIgnoreCase) ||
         Path.GetFileName(path).Contains(".log.part-", StringComparison.OrdinalIgnoreCase));

    private static (bool Success, string? ExceptionType) TryCompressExclusive(string path)
    {
        var gzipPath = path + ".gz";
        var temporaryPath = gzipPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
            {
                input.CopyTo(gzip);
            }

            File.Move(temporaryPath, gzipPath, overwrite: true);
            File.Delete(path);
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporaryPath);
            return (false, ex.GetType().Name);
        }
    }

    private static AcceptanceEvidenceByteBudget SweepAcceptanceArtifacts(
        string orchestratorDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        string sweepId,
        long acceptanceArtifactMaxBytes,
        long projectMaxAllocatedBytes,
        IReadOnlySet<string> retainedMtpAttemptOwnerKeys,
        Action<string>? beforeAttemptCandidateDeletionForTests,
        StorageRetentionReclaimOptions reclaim,
        AttemptRetentionDecisions attemptDecisions,
        Action<string>? beforeEachAttemptCandidateDeletionForTests,
        Func<string, IEnumerable<string>>? attemptDirectoryEnumeratorForTests,
        Action<AttemptDirectoryPassStats>? attemptDirectoryPassObserverForTests,
        StorageRetentionResumeCursor cursor,
        Action<string>? attemptRecordParseObserver,
        Action<string>? terminalAttemptEnumerationObserver)
    {
        var budget = new AcceptanceEvidenceByteBudget(projectMaxAllocatedBytes);
        var roots = AttemptRoots.Select(family =>
        {
            var root = Path.Combine(orchestratorDirectory, family.Directory);
            return (family.Family, CursorFamily: family.Directory, Path: root, Measurement: budget.MeasureRoot(root));
        }).ToArray();

        foreach (var root in roots)
        {
            if (root.Measurement.Failure is { } error)
            {
                attemptDecisions.Decisions.Add(new EvidenceRetentionDecision(root.Family, EvidenceRetentionAction.RetainedUndecidable,
                    root.Path, null, EvidenceOwnerResolution.Unrecorded, "attempt-root-measurement-incomplete",
                    FailureExceptionType: error.GetType().Name));
            }

            // Leave the active family on the cursor if the sweep is interrupted before advancing it.
            cursor.ActiveFamily = root.CursorFamily;
            SweepAttemptRoot(
                root.Path,
                root.Family,
                root.Measurement.GoalDirectories,
                goals,
                now,
                sweepId,
                acceptanceArtifactMaxBytes,
                budget,
                retainedMtpAttemptOwnerKeys,
                beforeAttemptCandidateDeletionForTests,
                reclaim,
                attemptDecisions,
                beforeEachAttemptCandidateDeletionForTests,
                attemptDirectoryEnumeratorForTests,
                attemptDirectoryPassObserverForTests, cursor, root.CursorFamily, attemptRecordParseObserver,
                terminalAttemptEnumerationObserver);
            cursor.ActiveFamily = null;
        }

        budget.Classify(attemptDecisions.Decisions, now);
        if (budget.IsOverBudget)
        {
            attemptDecisions.Decisions.Add(new EvidenceRetentionDecision(EvidenceArtifactFamily.RunEvents,
                EvidenceRetentionAction.Preserved, orchestratorDirectory, null, EvidenceOwnerResolution.Unrecorded,
                budget.UnreachableReason()) { TotalBytesAfter = budget.ProjectAllocatedBytes });
        }

        return budget;
    }

    private static (int Receipts, int Deleted) SweepAttemptRoot(
        string root,
        EvidenceArtifactFamily family,
        IReadOnlyList<string> goalDirectories,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        string sweepId,
        long acceptanceArtifactMaxBytes,
        AcceptanceEvidenceByteBudget budget,
        IReadOnlySet<string> retainedMtpAttemptOwnerKeys,
        Action<string>? beforeAttemptCandidateDeletionForTests,
        StorageRetentionReclaimOptions reclaim,
        AttemptRetentionDecisions attemptDecisions,
        Action<string>? beforeEachAttemptCandidateDeletionForTests,
        Func<string, IEnumerable<string>>? attemptDirectoryEnumeratorForTests,
        Action<AttemptDirectoryPassStats>? attemptDirectoryPassObserverForTests,
        StorageRetentionResumeCursor cursor, string cursorFamily,
        Action<string>? attemptRecordParseObserver,
        Action<string>? terminalAttemptEnumerationObserver)
    {
        if (goalDirectories.Count == 0)
        {
            return (0, 0);
        }

        var decisions = attemptDecisions.Decisions;
        var receipts = 0;
        var deleted = 0;
        var isPreReview = family == EvidenceArtifactFamily.PreReviewEvidenceAttempts;
        var passInterrupted = false;
        // These hooks simulate cuts of the whole pass. The enumerator represents directory I/O.
        var beforeAttemptCandidateDeletion = PreservePassInterruption(beforeAttemptCandidateDeletionForTests);
        var beforeEachAttemptCandidateDeletion = PreservePassInterruption(beforeEachAttemptCandidateDeletionForTests);
        var attemptDirectoryPassObserver = PreservePassInterruption(attemptDirectoryPassObserverForTests);
        string? previous = null;
        foreach (var goalDirectory in goalDirectories)
        {
            var name = Path.GetFileName(goalDirectory);
            if (cursor.ShouldSkip(cursorFamily, name)) continue;
            if (previous is not null) cursor.Advance(cursorFamily, previous);
            previous = name;
            attemptDecisions.RecordDirectoryVisit(family);
            if (!budget.IsGoalMeasurementComplete(goalDirectory) || budget.ContainsLinkedAttemptRecord(goalDirectory))
            {
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, name, EvidenceOwnerResolution.Unrecorded,
                    budget.ContainsLinkedAttemptRecord(goalDirectory) ? "attempt-evidence-reparse-point" : "goal-directory-sweep-failed"));
                continue;
            }
            try
            {
                SweepGoalDirectory(goalDirectory, name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !passInterrupted)
            {
                attemptDecisions.RecordDirectoryFailure(family, goalDirectory, name, ex);
            }
            finally
            {
                budget.RefreshGoalDirectory(goalDirectory);
            }
        }

        cursor.MarkFamilyComplete(cursorFamily);
        return (receipts, deleted);

        Action<T>? PreservePassInterruption<T>(Action<T>? hook)
        {
            if (hook is null)
                return null;

            return value =>
            {
                try
                {
                    hook(value);
                }
                catch
                {
                    passInterrupted = true;
                    throw;
                }
            };
        }

        void SweepGoalDirectory(string goalDirectory, string goalId)
        {
            var decisionStart = decisions.Count;
            using var attemptLease = MutexLease.TryAcquire(AttemptLeaseNameFor(goalDirectory));
            if (attemptLease is null)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    family,
                    EvidenceRetentionAction.DeferredLease,
                    goalDirectory,
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    "attempt-writer-lease-unavailable"));
                return;
            }

            var retainedProgress = LiveProgressEvidenceReclaim.Sweep(
                goalDirectory, family, goalId, now, attemptDecisions.AddLiveProgressFile);
            var protectedEntries = retainedProgress.Select(path =>
                Path.GetRelativePath(goalDirectory, path).Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], 2)[0])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var candidates = new List<(
                FileInfo File,
                long Length,
                DateTime LastWriteTimeUtc,
                RetentionAttemptIdentity? Owner,
                EvidenceOwnershipSource OwnershipSource,
                string GoalId,
                bool RequireOwner,
                bool AgesOutOfProtection,
                FinishedAttemptEvidenceSummary.FileStamp? SummaryStamp)>();
            if (goalId.Equals("operator", StringComparison.OrdinalIgnoreCase))
            {
                if (protectedEntries.Count == 0 || reclaim.OwnerlessAttemptMaxAge is not { } ageLimit)
                {
                    deleted += SweepOperatorAttemptEntries(goalDirectory, family, now, reclaim, attemptDecisions);
                    return;
                }

                foreach (var entry in new DirectoryInfo(goalDirectory).EnumerateFileSystemInfos())
                {
                    if (protectedEntries.Contains(entry.Name))
                        continue;
                    var (decision, bytes) = ReclaimAgedEntry(entry, family, null, EvidenceOwnerResolution.Unrecorded,
                        "ownerless-operator-attempt-past-age", ageLimit, now);
                    attemptDecisions.AddEntry(decision, entry, bytes);
                    if (decision.Action == EvidenceRetentionAction.Deleted)
                        deleted++;
                }
                return;
            }
            var attemptRecords = new AttemptRecordPassCache(goalDirectory, goalId, attemptRecordParseObserver);
            if (attemptRecords.HolderDirectoryPreventsRetention(out var holderMetadataInvalidReason, out var hasNoAttemptRecords))
            {
                if (holderMetadataInvalidReason is null && goals.Any(goal =>
                    goal.GoalId.Equals(goalId, StringComparison.OrdinalIgnoreCase) &&
                    !goal.IsStoreStandIn && TerminalGoalEvidenceAging.IsUnfinished(goal)))
                {
                    attemptRecords.TryRead(out var holderAttempts, out _);
                    RecordUnfinishedAge(holderAttempts);
                }
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family,
                    holderMetadataInvalidReason is null ? EvidenceRetentionAction.Preserved : EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, goalId, EvidenceOwnerResolution.Unrecorded,
                    holderMetadataInvalidReason ?? "acceptance-holder-unsettled"));
                return;
            }
            var owners = goals.Where(goal => goal.GoalId.Equals(goalId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (owners.Length != 1)
            {
                if (owners.Length == 0 && goals.Any(goal => !goal.IsStoreStandIn))
                {
                    if (protectedEntries.Count == 0 || reclaim.OwnerlessAttemptMaxAge is null)
                        deleted += TryReclaimUnknownGoalDirectory(goalDirectory, family, now, reclaim, attemptDecisions);
                    else
                        attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                            goalDirectory, null, EvidenceOwnerResolution.Unmatched, "live-progress-retains-directory"));
                    return;
                }
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(
                    family,
                    EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory,
                    null,
                    owners.Length == 0 ? EvidenceOwnerResolution.Unmatched : EvidenceOwnerResolution.AmbiguousPrefix,
                    "goal-directory-has-no-unique-full-id-owner"));
                return;
            }

            var goal = owners[0];
            if (goal.IsStoreStandIn)
            {
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, goal.GoalId, EvidenceOwnerResolution.Unrecorded,
                    "goal-directory-has-no-unique-full-id-owner"));
                return;
            }
            var ownerResolution = goal.IsTerminal
                ? EvidenceOwnerResolution.UniqueTerminal : EvidenceOwnerResolution.NonTerminal;
            var unfinished = TerminalGoalEvidenceAging.IsUnfinished(goal);
            var attemptsReadable = attemptRecords.TryRead(out var attempts, out var invalidReason);
            var pastUnfinishedLimit = unfinished && RecordUnfinishedAge(attempts);
            if (!goal.IsTerminal && !pastUnfinishedLimit)
            {
                PreserveUnfinishedDirectory(UnfinishedEvidenceWithinAgeLimit);
                return;
            }
            if (pastUnfinishedLimit && !attemptsReadable)
            {
                PreserveUnfinishedDirectory(UnfinishedEvidenceUnreducible);
                return;
            }

            if (!attemptsReadable)
            {
                if (invalidReason == TerminalGoalMetadataLessAttemptReclaim.NoAttemptMetadataReason &&
                    TerminalGoalMetadataLessAttemptReclaim.IsEligible(goal, family, now, reclaim))
                {
                    if (budget.ContainsReparsePoints(goalDirectory))
                    {
                        attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                            goalDirectory, goal.GoalId, ownerResolution, "attempt-evidence-reparse-point"));
                        return;
                    }

                    var reduction = TerminalGoalMetadataLessAttemptReclaim.Reclaim(
                        goalDirectory, goal.GoalId, sweepId, now, attemptDecisions.AddFile);
                    deleted += reduction.Deleted;
                    receipts += reduction.Receipts;
                    if (Directory.Exists(goalDirectory))
                        attemptDecisions.DirectoryExplanations.Add(new EvidenceRetentionDecision(family,
                            EvidenceRetentionAction.Preserved, goalDirectory, goalId, ownerResolution, invalidReason));
                    return;
                }

                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(
                    family,
                    EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory,
                    goal.GoalId,
                    ownerResolution,
                    invalidReason));
                return;
            }

            var live = attempts.FirstOrDefault(attempt => !attempt.Reconciled);
            if (live is not null)
            {
                if (pastUnfinishedLimit)
                {
                    PreserveUnfinishedDirectory(UnfinishedAttemptUnreconciled, live);
                    return;
                }

                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(
                    family,
                    EvidenceRetentionAction.DeferredLive,
                    goalDirectory,
                    goal.GoalId,
                    ownerResolution,
                    "attempt-is-unreconciled",
                    live.AttemptId,
                    live.Ordinal));
                return;
            }

            // The terminal evidence passes can enumerate recursively. The earlier live and ownerless
            // paths already stop at links, and keep their own retention decisions.
            if (budget.ContainsReparsePoints(goalDirectory))
            {
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, goal.GoalId, ownerResolution, "attempt-evidence-reparse-point"));
                return;
            }

            var retainedAttemptIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var agedFlatAttempts = new HashSet<RetentionAttemptIdentity>();
            var ownerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goal.GoalId);
            var pastTerminalWindow = TerminalGoalEvidenceAging.IsPastTerminalWindow(goal, attempts, now, reclaim);
            var pastVerboseWindow = (!isPreReview || !pastTerminalWindow) &&
                TerminalGoalEvidenceAging.IsPastVerboseEvidenceWindow(goal, attempts, now, reclaim);
            if (IsReclaimableTerminalStatus(goal.Status))
            {
                var wholeAttemptExclusions = retainedMtpAttemptOwnerKeys;
                if (pastTerminalWindow || pastVerboseWindow)
                {
                    // Before the whole-attempt window, the short window only authorizes per-file reduction.
                    var protectedIds = EvidenceRetentionPolicy.ProtectedAttemptIds(attempts);
                    var exclusions = attempts.Where(attempt => pastTerminalWindow
                            ? protectedIds.Contains(attempt.AttemptId)
                            : !isPreReview || !protectedIds.Contains(attempt.AttemptId))
                        .Select(attempt => AttemptOwnerKey(goal.GoalId, attempt.AttemptId))
                        .ToHashSet(StringComparer.Ordinal);
                    exclusions.UnionWith(attempts.Select(attempt => AttemptOwnerKey(goal.GoalId, attempt.AttemptId))
                        .Where(retainedMtpAttemptOwnerKeys.Contains));
                    wholeAttemptExclusions = exclusions;
                }
                deleted += ReclaimTerminalGoalAttempts(goalDirectory, family, goal, attempts, now,
                    reclaim, decisions, retainedAttemptIds, wholeAttemptExclusions, terminalAttemptEnumerationObserver,
                    buildOwnership: protectedEntries.Count == 0 ? null : ProtectWholeAttempts,
                    ownerRecords: ownerRecords, agedFlatAttempts: agedFlatAttempts);
                if (!Directory.Exists(goalDirectory))
                {
                    return;
                }
                if (!attemptRecords.TryRead(out attempts, out invalidReason))
                {
                    attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                        goalDirectory, goal.GoalId, ownerResolution, invalidReason));
                    return;
                }

                StorageRetentionAttemptEntryOwnership ProtectWholeAttempts(string directory,
                    IEnumerable<FileSystemInfo> entries, IReadOnlyCollection<RetentionAttemptIdentity> identities)
                {
                    var ownership = StorageRetentionAttemptEntryOwnership.Build(directory, entries, identities);
                    return new StorageRetentionAttemptEntryOwnership(EligibleEntries());

                    IEnumerable<(RetentionAttemptIdentity Owner, FileSystemInfo Entry)> EligibleEntries()
                    {
                        foreach (var identity in identities)
                        {
                            var unit = ownership.EntriesFor(identity);
                            if (unit.Any(entry => protectedEntries.Contains(entry.Name)))
                            {
                                retainedAttemptIds.Add(identity.AttemptId);
                                continue;
                            }
                            foreach (var entry in unit)
                                yield return (identity, entry);
                        }
                    }
                }
            }

            // Removing the final record can promote an old flat attempt during this sweep.
            // Keep its original eligibility through the file pass's fact and owner checks.
            var protectedAttemptIds = EvidenceRetentionPolicy.ProtectedAttemptIds(attempts);
            var requiresSummaryForReclaim = !goal.IsTerminal && pastUnfinishedLimit;
            var finishedReductions = pastVerboseWindow || pastUnfinishedLimit
                ? PrepareFinishedAttemptSummaries(root, goalDirectory, family, goal, attempts, protectedAttemptIds,
                    retainedMtpAttemptOwnerKeys, pastTerminalWindow, pastUnfinishedLimit, ownerRecords, attemptDecisions)
                : null;
            if (requiresSummaryForReclaim && finishedReductions is null)
            {
                PreserveUnfinishedDirectory(UnfinishedEvidenceUnreducible);
                return;
            }
            var countBoundAttemptIds = EvidenceRetentionPolicy.AttemptIdsPastCountBound(
                attempts,
                ConductorParallelAcceptanceAttemptCoordinator.RetainedAttemptCountPerGoal,
                protectedAttemptIds);
            var retainedTrxAttemptIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var trxPath in Directory.EnumerateFiles(goalDirectory, "*.trx", SearchOption.AllDirectories))
            {
                var owner = ResolveArtifactOwner(trxPath);
                if (owner.Attempt is null && !owner.Ambiguous)
                {
                    owner = EvidenceRetentionPolicy.ResolveLegacyOwner(attempts, trxPath);
                }

                FinishedAttemptEvidenceSummary.FileStamp? summaryStamp = null;
                if (owner.Attempt is { } summaryOwner && finishedReductions is not null &&
                    finishedReductions.TryGetValue(summaryOwner.AttemptId, out var coverage))
                {
                    if (coverage is null)
                        continue;

                    if (!coverage.TryGetValue(trxPath, out var stamp) || !stamp.Matches(goalDirectory, trxPath))
                    {
                        attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                            trxPath, goal.GoalId, ownerResolution,
                            FinishedSummarySourceChangedReason, summaryOwner.AttemptId, summaryOwner.Ordinal,
                            OwnershipSource: owner.Source));
                        continue;
                    }
                    summaryStamp = stamp;
                }

                var reduceProtectedTrx = summaryStamp is not null || (pastTerminalWindow && owner.Attempt is not null &&
                    protectedAttemptIds.Contains(owner.Attempt.AttemptId) &&
                    !retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goal.GoalId, owner.Attempt.AttemptId)));
                if (!reduceProtectedTrx && owner.Attempt is not null && retainedAttemptIds.Contains(owner.Attempt.AttemptId))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                        trxPath, goal.GoalId, ownerResolution,
                        "terminal-attempt-unit-retained", owner.Attempt.AttemptId, owner.Attempt.Ordinal));
                    continue;
                }

                if (!reduceProtectedTrx && owner.Attempt is not null && protectedAttemptIds.Contains(owner.Attempt.AttemptId))
                {
                    var identity = owner.Attempt;
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.Preserved,
                        trxPath,
                        goal.GoalId,
                        ownerResolution,
                        identity.Failed ? "last-failing-attempt" : "final-attempt",
                        identity.AttemptId,
                        identity.Ordinal,
                        OwnershipSource: owner.Source));
                    continue;
                }

                var attempt = owner.Attempt;
                var attemptId = attempt?.AttemptId;
                var ownershipSource = owner.Source;
                if (attempt is null && !owner.Ambiguous && pastTerminalWindow &&
                    AttemptDirectoryGoalOwner.TryResolve(root, trxPath, goal.GoalId, out var directoryAttempt))
                {
                    attemptId = directoryAttempt;
                    ownershipSource = EvidenceOwnershipSource.InferredFromDirectory;
                }
                if (attemptId is null)
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.RetainedUndecidable,
                        trxPath,
                        goal.GoalId,
                        ownerResolution,
                        owner.RecordFault ?? (owner.Ambiguous ? "trx-attempt-ownership-ambiguous" : "trx-attempt-ownership-unresolved"),
                        OwnershipSource: owner.Source));
                    continue;
                }

                if (requiresSummaryForReclaim && summaryStamp is null)
                {
                    PreserveUnsummarizedFile(trxPath, owner);
                    continue;
                }

                var receiptWritten = TryWriteTrxReceipt(
                    trxPath,
                    sweepId,
                    goal.GoalId,
                    attemptId,
                    now,
                    out var receiptInapplicable);
                if (!receiptWritten && (summaryStamp is null || !receiptInapplicable))
                {
                    retainedTrxAttemptIds.Add(attemptId);
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.Preserved,
                        trxPath,
                        goal.GoalId,
                        ownerResolution,
                        "trx-is-unreadable-or-has-no-test-identities"));
                    continue;
                }

                if (receiptWritten)
                {
                    receipts++;
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.ReceiptWritten,
                        trxPath + ".test-identities.json",
                        goal.GoalId,
                        ownerResolution,
                        "trx-identities-preserved",
                        attemptId,
                        attempt?.Ordinal,
                        OwnershipSource: ownershipSource));
                }
                if (summaryStamp is { } authorizedTrx && !authorizedTrx.Matches(goalDirectory, trxPath))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                        trxPath, goal.GoalId, ownerResolution,
                        FinishedSummarySourceChangedReason, attemptId, attempt?.Ordinal, OwnershipSource: ownershipSource));
                    continue;
                }
                var length = SafeLength(trxPath);
                var deletion = TryDeleteExclusive(trxPath);
                attemptDecisions.AddFile(new EvidenceRetentionDecision(
                    family,
                    deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    trxPath,
                    goal.GoalId,
                    ownerResolution,
                    deletion.Success
                        ? receiptWritten ? "trx-reduced-to-receipt" : "trx-reduced-to-finished-attempt-summary"
                        : "exclusive-delete-failed",
                    attemptId,
                    attempt?.Ordinal,
                    BytesAttempted: length,
                    BytesReclaimed: deletion.Success ? length : 0,
                    FailureExceptionType: deletion.ExceptionType,
                    OwnershipSource: ownershipSource));
                if (deletion.Success)
                {
                    deleted++;
                }
                else
                {
                    retainedTrxAttemptIds.Add(attemptId);
                }
            }

            IEnumerable<string> artifactPaths;
            try
            {
                var files = Directory.GetFiles(goalDirectory, "*", SearchOption.AllDirectories);
                var backfill = AcceptanceArtifactOwnerBackfill.RunInventory(goalDirectory, goal.GoalId, attempts, files);
                attemptDecisions.RecordOwnerBackfill(goalDirectory, backfill);
                ownerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goal.GoalId);
                artifactPaths = files;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // If the snapshot fails, let the existing per-file sweep enumerate without backfilling.
                artifactPaths = Directory.EnumerateFiles(goalDirectory, "*", SearchOption.AllDirectories);
            }

            foreach (var path in artifactPaths)
            {
                // Progress already has its own verdict. Committed owner records remain evidence for later sweeps.
                if (GateAttemptFileKinds.IsLiveProgress(path) || AcceptanceArtifactOwnerRecord.IsCommittedPath(path))
                    continue;

                var owner = ResolveArtifactOwner(path);
                FinishedAttemptEvidenceSummary.FileStamp? summaryStamp = null;
                if (owner.Attempt is { } summaryOwner && finishedReductions is not null &&
                    finishedReductions.TryGetValue(summaryOwner.AttemptId, out var coverage))
                {
                    if (coverage is null || FinishedAttemptEvidenceSummary.IsTrx(path))
                        continue;

                    if (!coverage.TryGetValue(path, out var stamp) || !stamp.Matches(goalDirectory, path))
                    {
                        attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                            path, goal.GoalId, ownerResolution,
                            IsFinishedAttemptPayload(summaryOwner.AttemptId, path, pastUnfinishedLimit)
                                ? FinishedSummarySourceChangedReason : "finished-attempt-keep-set",
                            summaryOwner.AttemptId, summaryOwner.Ordinal, OwnershipSource: owner.Source));
                        continue;
                    }
                    summaryStamp = stamp;
                }
                if (owner.RecordFault is { } recordFault)
                {
                    // The TRX pass already recorded the decision for these paths.
                    if (!path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase))
                    {
                        attemptDecisions.AddFile(new EvidenceRetentionDecision(
                            family, EvidenceRetentionAction.RetainedUndecidable, path, goal.GoalId,
                            ownerResolution, recordFault, OwnershipSource: owner.Source));
                    }
                    continue;
                }

                var agesOutOfProtection = false;
                if (owner.Attempt is { } protectedOwner && protectedAttemptIds.Contains(protectedOwner.AttemptId) &&
                    !agedFlatAttempts.Contains(protectedOwner))
                {
                    agesOutOfProtection = summaryStamp is not null || CanAgeProtectedAttemptFile(goal.GoalId, protectedOwner.AttemptId,
                        Path.GetFileName(path), pastTerminalWindow, retainedMtpAttemptOwnerKeys);
                    if (!agesOutOfProtection)
                    {
                        attemptDecisions.AddFile(new EvidenceRetentionDecision(
                            family,
                            EvidenceRetentionAction.Preserved,
                            path,
                            goal.GoalId,
                            ownerResolution,
                            protectedOwner.Failed ? "last-failing-attempt" : "final-attempt",
                            protectedOwner.AttemptId,
                            protectedOwner.Ordinal,
                            OwnershipSource: owner.Source));
                        continue;
                    }
                }

                if (IsAcceptanceSequenceIndex(path))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.Preserved,
                        path,
                        goal.GoalId,
                        ownerResolution,
                        "authoritative-ownership-index"));
                    continue;
                }

                if (requiresSummaryForReclaim && summaryStamp is null)
                {
                    // TRX has its own verdict above, including missing or ambiguous ownership.
                    if (!FinishedAttemptEvidenceSummary.IsTrx(path))
                        PreserveUnsummarizedFile(path, owner);
                    continue;
                }

                if (path.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase))
                {
                    var identity = owner.Attempt;
                    if (identity is not null &&
                        (retainedTrxAttemptIds.Contains(identity.AttemptId) ||
                         retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goal.GoalId, identity.AttemptId))))
                    {
                        attemptDecisions.AddFile(new EvidenceRetentionDecision(
                            family,
                            EvidenceRetentionAction.Preserved,
                            path,
                            goal.GoalId,
                            ownerResolution,
                            "retained-test-artifact-owner-metadata",
                            identity.AttemptId,
                            identity.Ordinal,
                            OwnershipSource: owner.Source));
                        continue;
                    }
                }

                if (!path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".test-identities.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (owner.Attempt is null)
                    {
                        var legacyOwner = EvidenceRetentionPolicy.ResolveLegacyShadowOwner(attempts, path);
                        var legacyUnattributed = !owner.Ambiguous &&
                            legacyOwner.Attempt is null &&
                            !legacyOwner.Ambiguous;
                        if (!legacyUnattributed)
                        {
                            if (!owner.Ambiguous && !legacyOwner.Ambiguous && pastTerminalWindow &&
                                AttemptDirectoryGoalOwner.TryResolve(root, path, goal.GoalId, out var directoryAttempt))
                            {
                                attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                                    path, goal.GoalId, ownerResolution,
                                    "goal-attributed-artifact-retained", directoryAttempt,
                                    OwnershipSource: EvidenceOwnershipSource.InferredFromDirectory));
                                continue;
                            }
                            attemptDecisions.AddFile(new EvidenceRetentionDecision(
                                family,
                                EvidenceRetentionAction.RetainedUndecidable,
                                path,
                                goal.GoalId,
                                ownerResolution,
                                owner.Ambiguous ? "artifact-owner-ambiguous" : "artifact-owner-unresolved",
                                OwnershipSource: owner.Source));
                            continue;
                        }
                    }

                    var file = new FileInfo(path);
                    candidates.Add((
                        file,
                        SafeLength(path),
                        file.LastWriteTimeUtc,
                        owner.Attempt,
                        owner.Source,
                        goal.GoalId,
                        RequireOwner: owner.Attempt is not null,
                        AgesOutOfProtection: agesOutOfProtection,
                        SummaryStamp: summaryStamp));
                }
            }

            // Reconcile whole-attempt reclamation, TRX reduction and ownership receipts before applying pressure.
            budget.RefreshGoalDirectory(goalDirectory);
            if (!budget.IsGoalMeasurementComplete(goalDirectory) || budget.ContainsReparsePoints(goalDirectory))
            {
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, goal.GoalId, ownerResolution,
                    budget.ContainsReparsePoints(goalDirectory) ? "attempt-evidence-reparse-point" : "goal-directory-sweep-failed"));
                return;
            }
            var totalCandidateBytes = candidates.Sum(candidate => SafeLength(candidate.File.FullName));
            var snapshot = AttemptDirectoryFactSnapshot.Capture(
                goalDirectory, goal.GoalId, attemptDirectoryEnumeratorForTests, attemptRecords);
            var snapshotMatchesDiscovery = snapshot.AttemptFactsUnchanged(attempts);
            var directoryDeleted = 0;
            var retainedPayloadOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            beforeAttemptCandidateDeletion?.Invoke(goalDirectory);
            var refreshedOwnerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goal.GoalId);
            foreach (var candidate in candidates
                .OrderBy(item => item.File.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    item.File.Name.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase))
                .ThenBy(item => item.File.LastWriteTimeUtc)
                .ThenBy(item => item.File.FullName, StringComparer.OrdinalIgnoreCase))
            {
                if (candidate.SummaryStamp is null && !candidate.AgesOutOfProtection &&
                    candidate.Owner is not null && retainedAttemptIds.Contains(candidate.Owner.AttemptId))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                        candidate.File.FullName, goal.GoalId, ownerResolution,
                        "terminal-attempt-unit-retained", candidate.Owner.AttemptId, candidate.Owner.Ordinal));
                    continue;
                }
                if (!attemptRecords.TryRead(out var refreshedAttempts, out var refreshReason))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        refreshReason,
                        candidate.Owner?.AttemptId,
                        candidate.Owner?.Ordinal,
                        OwnershipSource: candidate.OwnershipSource,
                        FactRevision: snapshot.Revision));
                    continue;
                }

                if (refreshedAttempts.Any(attempt => !attempt.Reconciled))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.DeferredLive,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        "attempt-became-unreconciled-before-effect",
                        candidate.Owner?.AttemptId,
                        candidate.Owner?.Ordinal,
                        OwnershipSource: candidate.OwnershipSource,
                        FactRevision: snapshot.Revision));
                    continue;
                }

                if (!snapshotMatchesDiscovery || !snapshot.AttemptFactsUnchanged(refreshedAttempts))
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        "retention-facts-changed-before-effect",
                        candidate.Owner?.AttemptId,
                        candidate.Owner?.Ordinal,
                        OwnershipSource: candidate.OwnershipSource,
                        FactRevision: snapshot.Revision));
                    continue;
                }

                if (!IsPathContainedBy(goalDirectory, candidate.File.FullName))
                {
                    decisions.Add(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        "candidate-path-left-goal-directory",
                        OwnershipSource: candidate.OwnershipSource,
                        FactRevision: snapshot.Revision));
                    continue;
                }

                var refreshedOwner = ResolveCandidateOwner(refreshedOwnerRecords);
                var refreshedLegacyOwner = EvidenceRetentionPolicy.ResolveLegacyShadowOwner(
                    refreshedAttempts,
                    candidate.File.FullName);
                var ownerChanged = candidate.Owner is null
                    ? refreshedOwner.Attempt is not null || refreshedOwner.Ambiguous ||
                      refreshedLegacyOwner.Attempt is not null || refreshedLegacyOwner.Ambiguous
                    : refreshedOwner.Attempt is null ||
                      !refreshedOwner.Attempt.AttemptId.Equals(candidate.Owner.AttemptId, StringComparison.OrdinalIgnoreCase);
                var summarySourceChanged = candidate.SummaryStamp is { } authorizedFile &&
                    !authorizedFile.Matches(goalDirectory, candidate.File.FullName);
                if (ownerChanged || summarySourceChanged)
                {
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        refreshedOwner.RecordFault ?? (summarySourceChanged
                            ? FinishedSummarySourceChangedReason : "artifact-owner-changed-before-effect"),
                        OwnershipSource: refreshedOwner.Source,
                        FactRevision: snapshot.Revision));
                    continue;
                }

                var refreshedProtectedAttemptIds = EvidenceRetentionPolicy.ProtectedAttemptIds(refreshedAttempts);
                var isProtected = refreshedOwner.Attempt is not null &&
                    refreshedProtectedAttemptIds.Contains(refreshedOwner.Attempt.AttemptId) &&
                    !agedFlatAttempts.Contains(refreshedOwner.Attempt);
                var agesOutOfProtection = candidate.AgesOutOfProtection &&
                    refreshedOwner.Attempt is { } protectedOwner && isProtected &&
                    (candidate.SummaryStamp is not null || CanAgeProtectedAttemptFile(goal.GoalId, protectedOwner.AttemptId, candidate.File.Name,
                        TerminalGoalEvidenceAging.IsPastTerminalWindow(goal, refreshedAttempts, now, reclaim),
                        retainedMtpAttemptOwnerKeys));
                var refreshedCountBoundAttemptIds = EvidenceRetentionPolicy.AttemptIdsPastCountBound(
                    refreshedAttempts,
                    ConductorParallelAcceptanceAttemptCoordinator.RetainedAttemptCountPerGoal,
                    refreshedProtectedAttemptIds);
                var age = now - candidate.File.LastWriteTimeUtc;
                var aged = candidate.SummaryStamp is not null || age > AcceptanceArtifactMaxAge;
                var isAttemptMetadata = candidate.File.Name.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase);
                // Removing the record for a retained payload would make that payload unowned on the next sweep.
                var keepsPayloadOwner = isAttemptMetadata && refreshedOwner.Attempt is { } metadataOwner &&
                    retainedPayloadOwners.Contains(metadataOwner.AttemptId);
                var byteBoundEligible =
                    age > WorkerCompressionAge &&
                    (totalCandidateBytes > acceptanceArtifactMaxBytes ||
                        (budget.IsOverBudget && refreshedOwner.Attempt is not null && !isProtected && !keepsPayloadOwner));
                var referencedArtifact =
                    isAttemptMetadata &&
                    refreshedOwner.Attempt is not null &&
                    (retainedTrxAttemptIds.Contains(refreshedOwner.Attempt.AttemptId) ||
                     retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goal.GoalId, refreshedOwner.Attempt.AttemptId)));
                var eligibilityFacts = new EvidenceRetentionFacts(
                    TerminalGoal: goal.IsTerminal,
                    refreshedOwner.Attempt,
                    refreshedOwner.Source,
                    isProtected && !agesOutOfProtection,
                    referencedArtifact,
                    refreshedOwner.Attempt is not null &&
                        refreshedCountBoundAttemptIds.Contains(refreshedOwner.Attempt.AttemptId),
                    aged,
                    byteBoundEligible,
                    snapshot.Revision,
                    candidate.RequireOwner);
                var eligibility = pastUnfinishedLimit && candidate.SummaryStamp is not null
                    ? new EvidenceRetentionEligibility(EvidenceEligibility.DeleteWhenSafe,
                        "finished-attempt-verbose-after-summary", refreshedOwner.Attempt?.AttemptId,
                        refreshedOwner.Attempt?.Ordinal, refreshedOwner.Source, EvidenceRetentionPolicy.Version, snapshot.Revision)
                    : EvidenceRetentionPolicy.EvaluatePath(eligibilityFacts);
                if (eligibility.Disposition != EvidenceEligibility.DeleteWhenSafe)
                {
                    if (age <= WorkerCompressionAge)
                        RetainPayloadOwner(refreshedOwner);
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(
                        family,
                        EvidenceRetentionAction.Preserved,
                        candidate.File.FullName,
                        candidate.GoalId,
                        ownerResolution,
                        eligibility.Reason != "within-retention-bounds" ? eligibility.Reason :
                            totalCandidateBytes > acceptanceArtifactMaxBytes ? "byte-bound-unsatisfiable-fresh-evidence" :
                            keepsPayloadOwner ? "retained-attempt-owner-metadata" : eligibility.Reason,
                        refreshedOwner.Attempt?.AttemptId,
                        refreshedOwner.Attempt?.Ordinal,
                        OwnershipSource: refreshedOwner.Source,
                        FactRevision: snapshot.Revision,
                        Eligibility: eligibility.Disposition));
                    continue;
                }

                if (!snapshot.TryPrepareDeletion(candidate.File.FullName, candidate.Length,
                    candidate.LastWriteTimeUtc, beforeEachAttemptCandidateDeletion, out var refusalReason))
                {
                    RetainPayloadOwner(refreshedOwner);
                    if (refusalReason == "candidate-changed-before-effect")
                        budget.RefreshGoalDirectory(goalDirectory);
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName, candidate.GoalId, ownerResolution,
                        refusalReason, refreshedOwner.Attempt?.AttemptId, refreshedOwner.Attempt?.Ordinal,
                        OwnershipSource: refreshedOwner.Source, FactRevision: snapshot.Revision));
                    continue;
                }

                // The snapshot rechecks attempt facts and file metadata. A fresh scope also sees newly published sidecars.
                var effectOwner = ResolveCandidateOwner(new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goal.GoalId));
                if (effectOwner != refreshedOwner)
                {
                    RetainPayloadOwner(refreshedOwner);
                    RetainPayloadOwner(effectOwner);
                    budget.RefreshGoalDirectory(goalDirectory);
                    attemptDecisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                        candidate.File.FullName, candidate.GoalId, ownerResolution,
                        effectOwner.RecordFault ?? "artifact-owner-changed-before-effect",
                        effectOwner.Attempt?.AttemptId, effectOwner.Attempt?.Ordinal,
                        OwnershipSource: effectOwner.Source, FactRevision: snapshot.Revision));
                    continue;
                }

                // The checked attempt facts and owner still match the inputs to the retention policy.
                var length = candidate.Length;
                var deletion = TryDeleteExclusive(candidate.File.FullName);
                attemptDecisions.AddFile(new EvidenceRetentionDecision(
                    family,
                    deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    candidate.File.FullName,
                    candidate.GoalId,
                    ownerResolution,
                    deletion.Success
                        ? (agesOutOfProtection ? ProtectedVerboseReclaimReason :
                            candidate.SummaryStamp is not null ? "finished-attempt-verbose-after-summary" : eligibility.Reason)
                        : "exclusive-delete-failed",
                    refreshedOwner.Attempt?.AttemptId,
                    refreshedOwner.Attempt?.Ordinal,
                    BytesAttempted: length,
                    BytesReclaimed: deletion.Success ? length : 0,
                    FailureExceptionType: deletion.ExceptionType,
                    OwnershipSource: refreshedOwner.Source,
                    FactRevision: snapshot.Revision,
                    Eligibility: eligibility.Disposition));
                if (deletion.Success)
                {
                    budget.RecordRemoval(goalDirectory, candidate.File.FullName);
                    deleted++;
                    directoryDeleted++;
                    snapshot.RecordDeletion(candidate.File.FullName);
                    totalCandidateBytes = Math.Max(0, totalCandidateBytes - length);
                    if (!attemptRecords.TryRead(out var postEffectAttempts, out var postEffectReason))
                    {
                        attemptDecisions.AddUnexaminedFiles(new EvidenceRetentionDecision(
                            family,
                            EvidenceRetentionAction.RetainedUndecidable,
                            goalDirectory,
                            goal.GoalId,
                            ownerResolution,
                            $"post-effect-fact-refresh-failed:{postEffectReason}",
                            FactRevision: snapshot.Revision),
                            candidates.Select(item => (item.File.FullName, item.Length)));
                        break;
                    }

                    if (postEffectAttempts.Any(attempt => !attempt.Reconciled))
                    {
                        attemptDecisions.AddUnexaminedFiles(new EvidenceRetentionDecision(
                            family,
                            EvidenceRetentionAction.DeferredLive,
                            goalDirectory,
                            goal.GoalId,
                            ownerResolution,
                            "attempt-became-unreconciled-after-effect",
                            FactRevision: snapshot.Revision),
                            candidates.Select(item => (item.File.FullName, item.Length)));
                        break;
                    }
                }
                else
                {
                    RetainPayloadOwner(refreshedOwner);
                }

                void RetainPayloadOwner(RetentionPathOwner owner)
                {
                    if (!isAttemptMetadata && owner.Attempt is { } retainedOwner)
                        retainedPayloadOwners.Add(retainedOwner.AttemptId);
                }

                RetentionPathOwner ResolveCandidateOwner(AcceptanceArtifactOwnerRecord.ReadScope records) =>
                    candidate.SummaryStamp is null
                        ? EvidenceRetentionPolicy.ResolveOwner(refreshedAttempts, candidate.File.FullName, records)
                        : ResolveFinishedAttemptOwner(root, goal.GoalId, refreshedAttempts, candidate.File.FullName, records);
            }
            if (directoryDeleted > 0 && !snapshot.VerifyUnchanged())
            {
                decisions.Add(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                    goalDirectory, goal.GoalId, ownerResolution,
                    "retention-facts-changed-during-sweep", FactRevision: snapshot.Revision));
            }
            // Flat attempts can lose their last file after the whole-attempt cleanup.
            if (directoryDeleted > 0 && IsReclaimableTerminalStatus(goal.Status))
                TryRemoveEmptyAttemptDirectory(goalDirectory, family, goal.GoalId, decisions);

            if (Directory.Exists(goalDirectory) &&
                decisions.FindIndex(decisionStart, decision => decision.Path == goalDirectory) < 0)
            {
                if (pastTerminalWindow && !attemptRecords.TryRead(out attempts, out invalidReason))
                {
                    attemptDecisions.AddDirectory(new EvidenceRetentionDecision(family,
                        EvidenceRetentionAction.RetainedUndecidable, goalDirectory, goalId, ownerResolution, invalidReason));
                }
                else
                {
                    var protectedAttemptRemains = pastTerminalWindow &&
                        attempts.Any(attempt => protectedAttemptIds.Contains(attempt.AttemptId));
                    attemptDecisions.DirectoryExplanations.Add(new EvidenceRetentionDecision(family,
                        EvidenceRetentionAction.Preserved, goalDirectory, goalId, ownerResolution,
                        TerminalGoalEvidenceAging.KeptDirectoryReason(goal, pastTerminalWindow, protectedAttemptRemains)));
                }
            }
            attemptDirectoryPassObserver?.Invoke(new AttemptDirectoryPassStats(
                goalDirectory, candidates.Count, directoryDeleted, snapshot.Enumerations, snapshot.FullPathHashes));

            bool RecordUnfinishedAge(IReadOnlyCollection<RetentionAttemptIdentity> identities)
            {
                var anchor = TerminalGoalEvidenceAging.ResolveUnfinishedAnchor(identities, goalDirectory);
                var pastLimit = TerminalGoalEvidenceAging.IsPastUnfinishedLimit(anchor, now, reclaim);
                attemptDecisions.RecordUnfinishedAttemptAge(family, goalId, pastLimit);
                return pastLimit;
            }

            void PreserveUnfinishedDirectory(string reason, RetentionAttemptIdentity? attempt = null) =>
                attemptDecisions.AddDirectory(new EvidenceRetentionDecision(
                    family, EvidenceRetentionAction.Preserved, goalDirectory, goal.GoalId,
                    ownerResolution,
                    reason, attempt?.AttemptId, attempt?.Ordinal),
                    hasNoAttemptRecords && !goal.IsTerminal ? TerminalGoalMetadataLessAttemptReclaim.NonTerminalByteKey : null);

            void PreserveUnsummarizedFile(string path, RetentionPathOwner owner) =>
                attemptDecisions.AddFile(new EvidenceRetentionDecision(
                    family, EvidenceRetentionAction.Preserved, path, goal.GoalId,
                    ownerResolution,
                    UnfinishedEvidenceNotSummarized, owner.Attempt?.AttemptId, owner.Attempt?.Ordinal,
                    OwnershipSource: owner.Source));

            RetentionPathOwner ResolveArtifactOwner(string path)
            {
                if (finishedReductions is not null)
                {
                    var owner = ResolveFinishedAttemptOwner(root, goal.GoalId, attempts, path, ownerRecords);
                    if (requiresSummaryForReclaim || (!pastUnfinishedLimit && !isPreReview) ||
                        (owner.Attempt is { } attempt && finishedReductions.ContainsKey(attempt.AttemptId)))
                        return owner;
                }

                // Ordinary reclamation must use the same owner lookup as its pre-delete check.
                return EvidenceRetentionPolicy.ResolveOwner(attempts, path, ownerRecords);
            }
        }
    }

    private static bool CanAgeProtectedAttemptFile(
        string goalId, string attemptId, string fileName, bool pastTerminalWindow,
        IReadOnlySet<string> retainedMtpAttemptOwnerKeys) =>
        pastTerminalWindow &&
        !retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goalId, attemptId)) &&
        !ProtectedAttemptEvidenceKeepSet.Contains(attemptId, fileName);

    private static IReadOnlySet<string> SweepMtpResults(
        string? resultsRoot,
        string orchestratorDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        HostSharedCacheOwnership? hostSharedCacheOwnership,
        Action<string>? beforeCandidateDeletionForTests,
        long unattributedMaxBytes,
        int unattributedReclaimsPerSweep,
        Func<int, bool>? processHasExitedForTests,
        StorageRetentionReclaimOptions reclaim,
        List<EvidenceRetentionDecision> decisions)
    {
        var retainedAttemptOwnerKeys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(resultsRoot) || !Directory.Exists(resultsRoot))
        {
            return retainedAttemptOwnerKeys;
        }

        var attemptOwners = BuildMtpAttemptOwnerIndex(orchestratorDirectory, goals);
        var candidates = new List<MtpRetentionCandidate>();
        var unattributed = new List<MtpUnattributedCandidate>();
        foreach (var directory in Directory.EnumerateDirectories(resultsRoot, "*", SearchOption.TopDirectoryOnly))
        {
            if (MtpProcessRootNameRegex().IsMatch(Path.GetFileName(directory)))
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.Preserved,
                    directory,
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    "mtp-process-temp-root-owned-by-reaper"));
                continue;
            }

            if (!TryReadMtpRunOwnership(directory, out var ownership, out var invalidReason))
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.RetainedUndecidable,
                    directory,
                    null,
                    EvidenceOwnerResolution.Unrecorded,
                    invalidReason));
                continue;
            }

            if (!ownership.IsAttributed)
            {
                unattributed.Add(new MtpUnattributedCandidate(
                    directory,
                    ownership.CreatedAt,
                    ownership.OwnerProcessId));
                continue;
            }

            if (!attemptOwners.TryGetValue(ownership.AttemptId, out var owners) || owners.Count != 1)
            {
                if (owners is not null)
                {
                    foreach (var ambiguousOwner in owners)
                    {
                        retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                            ambiguousOwner.Goal.GoalId,
                            ambiguousOwner.Attempt.AttemptId));
                    }
                }
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.RetainedUndecidable,
                    directory,
                    null,
                    owners is null ? EvidenceOwnerResolution.Unmatched : EvidenceOwnerResolution.AmbiguousPrefix,
                    owners is null ? "mtp-attempt-owner-not-recorded" : "mtp-attempt-owner-is-ambiguous",
                    ownership.AttemptId));
                continue;
            }

            var owner = owners[0];
            if (ownership.CreatedAt > now.AddMinutes(5))
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(owner.Goal.GoalId, owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.RetainedUndecidable,
                    directory,
                    owner.Goal.GoalId,
                    owner.Goal.IsTerminal ? EvidenceOwnerResolution.UniqueTerminal : EvidenceOwnerResolution.NonTerminal,
                    "mtp-created-at-is-in-the-future",
                    ownership.AttemptId,
                    owner.Attempt.Ordinal));
                continue;
            }

            if (!owner.Goal.IsTerminal)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(owner.Goal.GoalId, owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.Preserved,
                    directory,
                    owner.Goal.GoalId,
                    EvidenceOwnerResolution.NonTerminal,
                    UnfinishedEvidenceReason(TerminalGoalEvidenceAging.ResolveUnfinishedAnchor([], directory), now, reclaim),
                    ownership.AttemptId,
                    owner.Attempt.Ordinal));
                continue;
            }

            if (!owner.Attempt.Reconciled)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(owner.Goal.GoalId, owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.DeferredLive,
                    directory,
                    owner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "attempt-is-unreconciled",
                    ownership.AttemptId,
                    owner.Attempt.Ordinal));
                continue;
            }

            if (owner.ProtectedAttemptIds.Contains(ownership.AttemptId))
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(owner.Goal.GoalId, owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.Preserved,
                    directory,
                    owner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    owner.Attempt.Failed ? "last-failing-attempt" : "final-attempt",
                    ownership.AttemptId,
                    owner.Attempt.Ordinal));
                continue;
            }

            candidates.Add(new MtpRetentionCandidate(directory, ownership.CreatedAt, owner));
        }

        var ordered = candidates
            .OrderByDescending(candidate => candidate.CreatedAt)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var candidate = ordered[index];
            var aged = now - candidate.CreatedAt >= MtpResultMaxAge;
            var countBound = index >= MtpResultMaxRetainedDirectories;
            if (!aged && !countBound)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    candidate.Owner.Goal.GoalId,
                    candidate.Owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.Preserved,
                    candidate.Path,
                    candidate.Owner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "inside-age-and-count-bounds",
                    candidate.Owner.Attempt.AttemptId,
                    candidate.Owner.Attempt.Ordinal));
                continue;
            }

            beforeCandidateDeletionForTests?.Invoke(candidate.Path);
            using var attemptLease = MutexLease.TryAcquire(AttemptLeaseNameFor(candidate.Owner.GoalDirectory));
            if (attemptLease is null)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    candidate.Owner.Goal.GoalId,
                    candidate.Owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.DeferredLease,
                    candidate.Path,
                    candidate.Owner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "attempt-writer-lease-unavailable",
                    candidate.Owner.Attempt.AttemptId,
                    candidate.Owner.Attempt.Ordinal));
                continue;
            }

            if (!TryRefreshMtpAttemptOwner(candidate.Owner, out var refreshedOwner, out var refreshReason))
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    candidate.Owner.Goal.GoalId,
                    candidate.Owner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.RetainedUndecidable,
                    candidate.Path,
                    candidate.Owner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    refreshReason,
                    candidate.Owner.Attempt.AttemptId,
                    candidate.Owner.Attempt.Ordinal));
                continue;
            }

            if (!refreshedOwner.Attempt.Reconciled)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    refreshedOwner.Goal.GoalId,
                    refreshedOwner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.DeferredLive,
                    candidate.Path,
                    refreshedOwner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "attempt-became-unreconciled",
                    refreshedOwner.Attempt.AttemptId,
                    refreshedOwner.Attempt.Ordinal));
                continue;
            }

            if (refreshedOwner.ProtectedAttemptIds.Contains(refreshedOwner.Attempt.AttemptId))
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    refreshedOwner.Goal.GoalId,
                    refreshedOwner.Attempt.AttemptId));
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.MtpTestRuns,
                    EvidenceRetentionAction.Preserved,
                    candidate.Path,
                    refreshedOwner.Goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    refreshedOwner.Attempt.Failed ? "last-failing-attempt" : "final-attempt",
                    refreshedOwner.Attempt.AttemptId,
                    refreshedOwner.Attempt.Ordinal));
                continue;
            }

            var deletion = TryDeleteDirectory(candidate.Path);
            if (!deletion.Success)
            {
                retainedAttemptOwnerKeys.Add(AttemptOwnerKey(
                    refreshedOwner.Goal.GoalId,
                    refreshedOwner.Attempt.AttemptId));
            }
            decisions.Add(new EvidenceRetentionDecision(
                EvidenceArtifactFamily.MtpTestRuns,
                deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                candidate.Path,
                refreshedOwner.Goal.GoalId,
                EvidenceOwnerResolution.UniqueTerminal,
                deletion.Success
                    ? countBound ? "past-count-bound" : "past-age-bound"
                    : "exclusive-delete-failed",
                refreshedOwner.Attempt.AttemptId,
                refreshedOwner.Attempt.Ordinal,
                deletion.BytesAttempted,
                deletion.Success ? deletion.BytesAttempted : 0,
                deletion.ExceptionType));
        }

        if (hostSharedCacheOwnership is null or { OwnsHostSharedCaches: true })
        {
            SweepUnattributedMtpRuns(
                unattributed,
                now,
                Math.Max(0, unattributedMaxBytes),
                Math.Max(0, unattributedReclaimsPerSweep),
                processHasExitedForTests,
                decisions);
        }
        else
        {
            decisions.Add(new(EvidenceArtifactFamily.MtpTestRuns, EvidenceRetentionAction.Preserved,
                hostSharedCacheOwnership.OwnerRoot ?? "none", null, EvidenceOwnerResolution.Unrecorded,
                HostSharedCacheSkipReason));
        }

        return retainedAttemptOwnerKeys;
    }

    private static void SweepUnattributedMtpRuns(
        IReadOnlyCollection<MtpUnattributedCandidate> candidates,
        DateTimeOffset now,
        long maxBytes,
        int maxReclaims,
        Func<int, bool>? processHasExitedForTests,
        List<EvidenceRetentionDecision> decisions)
    {
        var measurable = new List<MtpUnattributedMeasuredCandidate>(candidates.Count);
        foreach (var candidate in candidates
                     .OrderBy(item => item.CreatedAt)
                     .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (candidate.CreatedAt > now || now - candidate.CreatedAt < MtpUnattributedMinAge)
            {
                decisions.Add(UnattributedDecision(
                    candidate,
                    EvidenceRetentionAction.Preserved,
                    "mtp-unattributed-is-young"));
                continue;
            }

            if (candidate.OwnerProcessId is int ownerProcessId &&
                GetMtpOwnerRetentionReason(ownerProcessId, processHasExitedForTests) is { } reason)
            {
                decisions.Add(UnattributedDecision(
                    candidate,
                    EvidenceRetentionAction.Preserved,
                    reason));
                continue;
            }

            var measurement = TryMeasureDirectory(candidate.Path);
            if (!measurement.Success)
            {
                decisions.Add(UnattributedDecision(
                    candidate,
                    EvidenceRetentionAction.RetainedUndecidable,
                    "mtp-unattributed-size-is-unreadable",
                    failureExceptionType: measurement.ExceptionType));
                continue;
            }

            measurable.Add(new MtpUnattributedMeasuredCandidate(candidate, measurement.Bytes));
        }

        var retainedBytes = measurable.Aggregate(
            0L,
            (total, candidate) => candidate.Bytes > long.MaxValue - total
                ? long.MaxValue
                : total + candidate.Bytes);
        var reclaimed = 0;
        foreach (var measured in measurable)
        {
            var candidate = measured.Candidate;
            var pastAgeBound = now - candidate.CreatedAt >= MtpUnattributedMaxAge;
            var pastSizeBound = retainedBytes > maxBytes;
            if (!pastAgeBound && !pastSizeBound)
            {
                decisions.Add(UnattributedDecision(
                    candidate,
                    EvidenceRetentionAction.Preserved,
                    "mtp-unattributed-inside-age-and-size-bounds"));
                continue;
            }

            if (reclaimed >= maxReclaims)
            {
                decisions.Add(UnattributedDecision(
                    candidate,
                    EvidenceRetentionAction.Preserved,
                    "mtp-unattributed-deferred-to-next-sweep"));
                continue;
            }

            var deletion = TryDeleteDirectory(candidate.Path);
            decisions.Add(UnattributedDecision(
                candidate,
                deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                deletion.Success
                    ? pastAgeBound ? "mtp-unattributed-past-age-bound" : "mtp-unattributed-past-size-bound"
                    : "exclusive-delete-failed",
                deletion.BytesAttempted,
                deletion.Success ? deletion.BytesAttempted : 0,
                deletion.ExceptionType));
            if (deletion.Success)
            {
                reclaimed++;
                retainedBytes = Math.Max(0, retainedBytes - measured.Bytes);
            }
        }
    }

    private static EvidenceRetentionDecision UnattributedDecision(
        MtpUnattributedCandidate candidate,
        EvidenceRetentionAction action,
        string reason,
        long bytesAttempted = 0,
        long bytesReclaimed = 0,
        string? failureExceptionType = null) =>
        new(
            EvidenceArtifactFamily.MtpTestRuns,
            action,
            candidate.Path,
            null,
            EvidenceOwnerResolution.Unrecorded,
            reason,
            AttemptId: "unowned",
            BytesAttempted: bytesAttempted,
            BytesReclaimed: bytesReclaimed,
            FailureExceptionType: failureExceptionType);

    private static string? GetMtpOwnerRetentionReason(int processId, Func<int, bool>? processHasExitedForTests)
    {
        var liveness = processHasExitedForTests is null
            ? ProcessLivenessProbe.Probe(processId)
            : ReadMtpOwnerLivenessForTests(processId, processHasExitedForTests);
        return liveness switch
        {
            ProcessLiveness.Live => "mtp-unattributed-owner-is-live",
            ProcessLiveness.Exited => null,
            ProcessLiveness.Unknown => "mtp-unattributed-owner-liveness-unknown",
            _ => throw new InvalidOperationException("Unexpected process liveness result.")
        };
    }

    private static ProcessLiveness ReadMtpOwnerLivenessForTests(int processId, Func<int, bool> readHasExited)
    {
        if (processId <= 0)
            return ProcessLiveness.Exited;

        try
        {
            return readHasExited(processId) ? ProcessLiveness.Exited : ProcessLiveness.Live;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return ProcessLiveness.Exited;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return ProcessLiveness.Live;
        }
    }

    private static bool TryRefreshMtpAttemptOwner(
        MtpAttemptOwner owner,
        out MtpAttemptOwner refreshed,
        out string reason)
    {
        if (!TryReadAttemptIdentities(
                owner.GoalDirectory,
                owner.Goal.GoalId,
                out var attempts,
                out reason))
        {
            refreshed = default!;
            return false;
        }

        var matches = attempts
            .Where(attempt => attempt.AttemptId.Equals(owner.Attempt.AttemptId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1)
        {
            refreshed = default!;
            reason = matches.Length == 0
                ? "mtp-attempt-owner-disappeared-before-deletion"
                : "mtp-attempt-owner-became-ambiguous-before-deletion";
            return false;
        }

        refreshed = new MtpAttemptOwner(
            owner.Goal,
            matches[0],
            owner.GoalDirectory,
            EvidenceRetentionPolicy.ProtectedAttemptIds(attempts));
        reason = string.Empty;
        return true;
    }

    private static string AttemptOwnerKey(string goalId, string attemptId) =>
        $"{goalId.ToUpperInvariant()}\n{attemptId.ToUpperInvariant()}";

    private static Dictionary<string, List<MtpAttemptOwner>> BuildMtpAttemptOwnerIndex(
        string orchestratorDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals)
    {
        var index = new Dictionary<string, List<MtpAttemptOwner>>(StringComparer.OrdinalIgnoreCase);
        foreach (var familyDirectory in new[] { "acceptance-gate-attempts", "pre-review-evidence-attempts" })
        {
            var root = Path.Combine(orchestratorDirectory, familyDirectory);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var goalDirectory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
            {
                var goalId = Path.GetFileName(goalDirectory);
                var matchingGoals = goals
                    .Where(goal => goal.GoalId.Equals(goalId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matchingGoals.Length != 1 ||
                    !TryReadAttemptIdentities(goalDirectory, goalId, out var attempts, out _))
                {
                    continue;
                }

                var protectedIds = EvidenceRetentionPolicy.ProtectedAttemptIds(attempts);
                foreach (var attempt in attempts)
                {
                    if (!index.TryGetValue(attempt.AttemptId, out var owners))
                    {
                        owners = [];
                        index.Add(attempt.AttemptId, owners);
                    }

                    owners.Add(new MtpAttemptOwner(
                        matchingGoals[0],
                        attempt,
                        goalDirectory,
                        protectedIds));
                }
            }
        }

        return index;
    }

    private static bool TryReadMtpRunOwnership(
        string directory,
        out MtpRunOwnership ownership,
        out string reason)
    {
        var sidecarPath = Path.Combine(directory, ".mtp-run-ownership.json");
        try
        {
            if (!File.Exists(sidecarPath))
            {
                ownership = default!;
                reason = "mtp-ownership-sidecar-not-recorded";
                return false;
            }

            using var stream = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (!root.TryGetProperty("schemaVersion", out var schemaVersion) ||
                !schemaVersion.TryGetInt32(out var version) ||
                version != 1 ||
                !root.TryGetProperty("attemptId", out var attemptIdValue) ||
                attemptIdValue.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(attemptIdValue.GetString()) ||
                !root.TryGetProperty("machineName", out var machineNameValue) ||
                machineNameValue.ValueKind != JsonValueKind.String ||
                !Environment.MachineName.Equals(machineNameValue.GetString(), StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("createdAt", out var createdAtValue) ||
                !createdAtValue.TryGetDateTimeOffset(out var createdAt))
            {
                ownership = default!;
                reason = "mtp-ownership-sidecar-is-invalid";
                return false;
            }

            var attemptId = attemptIdValue.GetString()!;
            if (!attemptId.Equals(Path.GetFileName(attemptId), StringComparison.Ordinal))
            {
                ownership = default!;
                reason = "mtp-ownership-attempt-is-unrecorded";
                return false;
            }

            int? ownerProcessId = null;
            if (root.TryGetProperty("ownerProcessId", out var ownerProcessIdValue) &&
                ownerProcessIdValue.ValueKind == JsonValueKind.Number &&
                ownerProcessIdValue.TryGetInt32(out var parsedOwnerProcessId) &&
                parsedOwnerProcessId > 0)
            {
                ownerProcessId = parsedOwnerProcessId;
            }

            ownership = new MtpRunOwnership(
                attemptId,
                createdAt,
                IsAttributed: !attemptId.Equals("unowned", StringComparison.OrdinalIgnoreCase),
                ownerProcessId);
            reason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ownership = default!;
            reason = "mtp-ownership-sidecar-is-unreadable";
            return false;
        }
    }

    internal static bool TryReadAttemptIdentities(
        string goalDirectory,
        string expectedGoalId,
        out IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        out string reason) =>
        AttemptRecordPassCache.TryReadFresh(goalDirectory, expectedGoalId, out attempts, out reason);

    private static AttemptIdentityRead ReadAttemptRecord(string path, string goalDirectory, string expectedGoalId,
        CachedAttemptRecord? cached, Action<string>? parseObserver)
    {
        using var stream = OpenAttemptRecord(path);
        if (cached?.ParsedMetadata is { } parsed)
            return BuildAttemptIdentity(parsed, path, goalDirectory, expectedGoalId, cached);

        parseObserver?.Invoke(path);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        if (AttemptRecordForwardReader.Read(bytes, path, goalDirectory, expectedGoalId, out var read) ==
            AttemptRecordForwardReader.ReadStatus.Completed)
        {
            if (cached is not null)
            {
                cached.ParsedMetadata = null;
                cached.IdentityRead = read;
            }
            return read;
        }

        buffer.Position = 0;
        return ReadAttemptRecordWithDocument(buffer, path, goalDirectory, expectedGoalId, cached);
    }

    private static FileStream OpenAttemptRecord(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static AttemptIdentityRead ReadAttemptRecordForTests(string path, string goalDirectory,
        string expectedGoalId) => ReadAttemptRecord(path, goalDirectory, expectedGoalId, null, null);

    internal static AttemptIdentityRead ReadAttemptRecordWithDocumentForTests(string path, string goalDirectory,
        string expectedGoalId)
    {
        using var stream = OpenAttemptRecord(path);
        return ReadAttemptRecordWithDocument(stream, path, goalDirectory, expectedGoalId, null);
    }

    private static AttemptIdentityRead ReadAttemptRecordWithDocument(Stream stream, string path, string goalDirectory,
        string expectedGoalId, CachedAttemptRecord? cached)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(stream);
        }
        catch (JsonException ex)
        {
            var read = new AttemptIdentityRead(null, $"attempt-metadata-unreadable:{ex.GetType().Name}");
            if (cached is not null) cached.IdentityRead = read;
            return read;
        }

        using (document)
            return BuildAttemptIdentity(document.RootElement, path, goalDirectory, expectedGoalId, cached);
    }

    private static AttemptIdentityRead BuildAttemptIdentity(JsonElement root, string path, string goalDirectory,
        string expectedGoalId, CachedAttemptRecord? cached)
    {
        var read = BuildAttemptIdentity(root, path, goalDirectory, expectedGoalId, out var blockedByHolder);
        if (cached is not null)
        {
            // Holder state comes from the lease or process, so evaluate it again on each refresh.
            cached.ParsedMetadata = read.Identity is not null &&
                (root.TryGetProperty("holderContractVersion", out _) || root.TryGetProperty("executionProtocol", out _))
                ? cached.ParsedMetadata ?? root.Clone()
                : null;
            cached.IdentityRead = read;
        }
        return blockedByHolder ? read with { Identity = read.Identity! with { Reconciled = false } } : read;
    }

    private static AttemptIdentityRead BuildAttemptIdentity(JsonElement root, string path, string goalDirectory,
        string expectedGoalId, out bool blockedByHolder)
    {
        blockedByHolder = false;
        if (!root.TryGetProperty("attemptId", out var attemptIdValue) ||
            attemptIdValue.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("goalId", out var goalIdValue) ||
            goalIdValue.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("ordinal", out var ordinalValue) ||
            !ordinalValue.TryGetInt32(out var ordinal) ||
            !root.TryGetProperty("startedAt", out var startedAtValue) ||
            !startedAtValue.TryGetDateTimeOffset(out var startedAt) ||
            !root.TryGetProperty("outcome", out var outcomeValue))
        {
            return new(null, MissingAttemptIdentity);
        }

        var attemptId = attemptIdValue.GetString()!;
        var serializedGoalId = goalIdValue.GetString();
        if (!MatchesAttemptRecordIdentity(path, goalDirectory, expectedGoalId, attemptId, serializedGoalId))
        {
            return new(null, MismatchedAttemptIdentity);
        }

        var failed = outcomeValue.ValueKind == JsonValueKind.Number && outcomeValue.TryGetInt32(out var numeric)
            ? numeric == (int)ConductorParallelAcceptanceAttemptOutcome.Failed
            : outcomeValue.ValueKind == JsonValueKind.String &&
              outcomeValue.GetString()?.Equals("failed", StringComparison.OrdinalIgnoreCase) == true;
        var reconciled = root.TryGetProperty("reconciledAt", out var reconciledAt) &&
            reconciledAt.ValueKind == JsonValueKind.String &&
            reconciledAt.TryGetDateTimeOffset(out _);
        blockedByHolder = AcceptanceHolderPreventsRetention(root);
        var declaredPaths = ReadDeclaredAttemptPaths(root, goalDirectory);
        var lifecycleRevision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.GetRawText())))
            .ToLowerInvariant();
        return new(new RetentionAttemptIdentity(attemptId, ordinal, startedAt, failed, reconciled,
            declaredPaths.Count == 0 ? null : declaredPaths, lifecycleRevision), null);
    }

    internal const string MissingAttemptIdentity = "attempt-metadata-missing-authoritative-identity";
    internal const string MismatchedAttemptIdentity = "attempt-metadata-canonical-identity-mismatch";

    internal static bool MatchesAttemptRecordIdentity(string path, string goalDirectory, string expectedGoalId,
        string attemptId, string? serializedGoalId)
    {
        var expectedAttemptId = Path.GetFileName(path)[..^".attempt.json".Length];
        return expectedGoalId.Equals(Path.GetFileName(goalDirectory), StringComparison.OrdinalIgnoreCase) &&
            expectedGoalId.Equals(serializedGoalId, StringComparison.OrdinalIgnoreCase) &&
            expectedAttemptId.Equals(attemptId, StringComparison.OrdinalIgnoreCase);
    }

    internal readonly record struct AttemptIdentityRead(RetentionAttemptIdentity? Identity, string? Failure);
    private readonly record struct AttemptRecordFile(string Path, AttemptRecordStamp? Stamp);
    private readonly record struct AttemptRecordStamp(Guid FileId, long Length, long LastWriteTime);

    private sealed class CachedAttemptRecord(AttemptRecordStamp stamp)
    {
        internal AttemptRecordStamp Stamp { get; } = stamp;
        internal JsonElement? ParsedMetadata { get; set; }
        internal AttemptIdentityRead? IdentityRead { get; set; }
    }

    internal sealed class AttemptRecordPassCache(string directory, string goalId, Action<string>? parseObserver = null)
    {
        private readonly Dictionary<string, CachedAttemptRecord> _records = new(StringComparer.Ordinal);

        internal bool TryRead(out IReadOnlyCollection<RetentionAttemptIdentity> attempts, out string reason) =>
            TryReadIdentities(directory, goalId, this, out attempts, out reason);

        internal static bool TryReadFresh(string directory, string goalId,
            out IReadOnlyCollection<RetentionAttemptIdentity> attempts, out string reason) =>
            TryReadIdentities(directory, goalId, null, out attempts, out reason);

        private static bool TryReadIdentities(string directory, string goalId, AttemptRecordPassCache? cache,
            out IReadOnlyCollection<RetentionAttemptIdentity> attempts, out string reason)
        {
            var result = new List<RetentionAttemptIdentity>();
            try
            {
                var records = cache?.ReadFileStamps() ?? EnumerateAttemptRecordPaths(directory);
                foreach (var record in records)
                {
                    var read = cache is null
                        ? ReadAttemptRecord(record.Path, directory, goalId, null, null)
                        : cache.ReadIdentity(record);
                    if (read.Identity is not { } identity)
                    {
                        attempts = [];
                        reason = read.Failure!;
                        return false;
                    }
                    result.Add(identity);
                }

                if (result.Count == 0)
                {
                    attempts = [];
                    reason = TerminalGoalMetadataLessAttemptReclaim.NoAttemptMetadataReason;
                    return false;
                }

                attempts = result;
                reason = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                attempts = [];
                reason = $"attempt-metadata-unreadable:{ex.GetType().Name}";
                return false;
            }
        }

        internal bool HolderDirectoryPreventsRetention(out string? invalidReason, out bool hasNoAttemptRecords)
        {
            invalidReason = null;
            hasNoAttemptRecords = true;
            try
            {
                foreach (var file in ReadFileStamps())
                {
                    hasNoAttemptRecords = false;
                    var bytes = File.ReadAllBytes(file.Path);
                    // Both readers skip a UTF-8 BOM. Keep text decoding for other encodings
                    // and malformed UTF-8, where the holder and identity readers can differ.
                    ReadOnlyMemory<byte> json = bytes;
                    if (json.Span.StartsWith(Encoding.UTF8.Preamble))
                        json = json[Encoding.UTF8.Preamble.Length..];
                    var canShare = Utf8.IsValid(json.Span);
                    parseObserver?.Invoke(file.Path);
                    using var document = canShare
                        ? JsonDocument.Parse(json)
                        : JsonDocument.Parse(ReadHolderText(bytes));
                    var root = document.RootElement;
                    if (AcceptanceHolderPreventsRetention(root)) return true;
                    if (canShare && GetRecord(file) is { } record)
                        record.ParsedMetadata = root.Clone();
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                InvalidDataException or InvalidOperationException or FormatException)
            {
                hasNoAttemptRecords = false;
                invalidReason = $"attempt-metadata-unreadable:{ex.GetType().Name}";
                return true;
            }
        }

        private static string ReadHolderText(byte[] bytes)
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            return reader.ReadToEnd();
        }

        private CachedAttemptRecord? GetRecord(AttemptRecordFile file)
        {
            if (file.Stamp is not { } stamp)
            {
                _records.Remove(file.Path);
                return null;
            }
            if (!_records.TryGetValue(file.Path, out var record) || record.Stamp != stamp)
                _records[file.Path] = record = new CachedAttemptRecord(stamp);
            return record;
        }

        private AttemptIdentityRead ReadIdentity(AttemptRecordFile file)
        {
            var record = GetRecord(file);
            if (record?.IdentityRead is not { } read)
                return ReadAttemptRecord(file.Path, directory, goalId, record, parseObserver);
            // A lock or access change can make an unchanged record unreadable.
            using var access = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return record.ParsedMetadata is { } metadata && AcceptanceHolderPreventsRetention(metadata)
                ? read with { Identity = read.Identity! with { Reconciled = false } }
                : read;
        }

        private IEnumerable<AttemptRecordFile> ReadFileStamps()
        {
            // Use the content reader when the filesystem cannot report a trustworthy file id.
            var records = OperatingSystem.IsWindows() ? TryReadWindowsAttemptRecordStamps(directory) : null;
            if (records is not null) return records;
            _records.Clear();
            return EnumerateAttemptRecordPaths(directory);
        }
    }

    private static IEnumerable<AttemptRecordFile> EnumerateAttemptRecordPaths(string directory) =>
        Directory.EnumerateFiles(directory, AttemptReceiptEnumerator.SearchPattern, SearchOption.TopDirectoryOnly)
            .Select(path => new AttemptRecordFile(path, null));

    private static List<AttemptRecordFile>? TryReadWindowsAttemptRecordStamps(string directory)
    {
        const uint listDirectory = 1;
        const uint backupSemantics = 0x02000000;
        const int fileIdExtdDirectoryInfo = 19;
        const int noMoreFiles = 18;
        using var handle = OpenAttemptRecordDirectory(directory, listDirectory,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;

        // FILE_ID_EXTD_DIR_INFO returns file id, length and last-write time alongside each name.
        // Read the directory in batches without opening every record to check those fields.
        var records = new List<AttemptRecordFile>();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (GetAttemptRecordDirectoryInfo(handle, fileIdExtdDirectoryInfo, buffer, (uint)buffer.Length))
            {
                var offset = 0;
                AttemptRecordDirectoryEntry info;
                do
                {
                    var entry = buffer.AsSpan(offset);
                    info = MemoryMarshal.Read<AttemptRecordDirectoryEntry>(entry);
                    var name = MemoryMarshal.Cast<byte, char>(entry.Slice(AttemptRecordDirectoryEntry.Size, info.FileNameLength));
                    if ((info.Attributes & FileAttributes.Directory) == 0 &&
                        name.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var stamp = info.FileId == Guid.Empty || (info.Attributes & FileAttributes.ReparsePoint) != 0
                            ? (AttemptRecordStamp?)null
                            : new(info.FileId, info.Length, info.LastWriteTime);
                        records.Add(new AttemptRecordFile(Path.Join(directory, name.ToString()), stamp));
                    }
                    offset += info.NextEntryOffset;
                } while (info.NextEntryOffset != 0);
            }
            return Marshal.GetLastPInvokeError() == noMoreFiles ? records : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = AttemptRecordDirectoryEntry.Size)]
    private readonly struct AttemptRecordDirectoryEntry
    {
        internal const int Size = 88;
        [FieldOffset(0)] internal readonly int NextEntryOffset;
        [FieldOffset(24)] internal readonly long LastWriteTime;
        [FieldOffset(40)] internal readonly long Length;
        [FieldOffset(56)] internal readonly FileAttributes Attributes;
        [FieldOffset(60)] internal readonly int FileNameLength;
        [FieldOffset(72)] internal readonly Guid FileId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenAttemptRecordDirectory(string path, uint access, FileShare share,
        IntPtr security, FileMode creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttemptRecordDirectoryInfo(SafeFileHandle directory, int informationClass,
        [Out] byte[] buffer, uint bufferSize);

    private static IReadOnlyList<string> ReadDeclaredAttemptPaths(JsonElement root, string goalDirectory)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var propertyName in AttemptRecordForwardReader.DeclaredPathProperties)
        {
            if (root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
            {
                AddDeclaredPath(paths, goalDirectory, value.GetString());
            }
        }

        if (root.TryGetProperty("normalizedTestResultPaths", out var normalizedPaths) && normalizedPaths.ValueKind == JsonValueKind.Array)
            foreach (var value in normalizedPaths.EnumerateArray())
                if (value.ValueKind == JsonValueKind.String) AddDeclaredPath(paths, goalDirectory, value.GetString());
        if (root.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
            foreach (var check in checks.EnumerateArray())
                if (check.ValueKind == JsonValueKind.Object)
                    foreach (var path in ReadDeclaredAttemptPaths(check, goalDirectory)) paths.Add(path);

        if (root.TryGetProperty("testResultPaths", out var testResultPaths) &&
            testResultPaths.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in testResultPaths.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    foreach (var path in NormalizedTestResultRetentionPaths.WithNormalizedPeer(value.GetString()))
                    {
                        AddDeclaredPath(paths, goalDirectory, path);
                    }
                }
            }
        }

        return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static void AddDeclaredPath(HashSet<string> paths, string goalDirectory, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        try
        {
            var goalRoot = Path.GetFullPath(goalDirectory);
            var fullPath = Path.GetFullPath(candidate, goalRoot);
            var relative = Path.GetRelativePath(goalRoot, fullPath);
            if (!Path.IsPathRooted(relative) &&
                !relative.Equals("..", StringComparison.Ordinal) &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                paths.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Ignore an invalid optional declaration. Legacy inference is used only when no valid declaration remains.
        }
    }

    internal static bool TryWriteTrxReceipt(
        string trxPath,
        string sweepId,
        string goalId,
        string attemptId,
        DateTimeOffset recordedAt,
        out bool receiptInapplicable,
        bool refreshExisting = false)
    {
        receiptInapplicable = false;
        var receiptPath = trxPath + ".test-identities.json";
        if (!refreshExisting && File.Exists(receiptPath))
        {
            try
            {
                using var existing = JsonDocument.Parse(File.ReadAllText(receiptPath));
                return existing.RootElement.TryGetProperty("source", out var source) &&
                    string.Equals(source.GetString(), Path.GetFileName(trxPath), StringComparison.OrdinalIgnoreCase) &&
                    existing.RootElement.TryGetProperty("testIdentities", out var identities) &&
                    identities.ValueKind == JsonValueKind.Array && identities.GetArrayLength() > 0 &&
                    identities.EnumerateArray().All(HasRequiredFailureSignature);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }

        var temporaryPath = receiptPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var input = new FileStream(trxPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var trxBytes = input.Length;
            var document = XDocument.Load(input, LoadOptions.None);
            var counters = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Counters");
            if (counters is null)
            {
                return false;
            }

            var identities = document.Descendants()
                .Where(element => element.Name.LocalName == "UnitTestResult")
                .Select(element =>
                {
                    var outcome = element.Attribute("outcome")?.Value;
                    var isFailure = string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase);
                    var errorInfo = element.Descendants()
                        .FirstOrDefault(descendant => descendant.Name.LocalName == "ErrorInfo");
                    var failureMessage = errorInfo?.Descendants()
                        .FirstOrDefault(descendant => descendant.Name.LocalName == "Message")?.Value;
                    var stackTrace = errorInfo?.Descendants()
                        .FirstOrDefault(descendant => descendant.Name.LocalName == "StackTrace")?.Value;
                    return new
                    {
                        name = element.Attribute("testName")?.Value,
                        outcome,
                        failureMessage = isFailure ? BoundTrxReceiptText(failureMessage) : null,
                        topStackFrame = isFailure ? FirstNonEmptyLine(stackTrace) : null
                    };
                })
                .Where(identity => !string.IsNullOrWhiteSpace(identity.name))
                .Distinct()
                .OrderBy(identity => identity.name, StringComparer.Ordinal)
                .ToArray();
            if (identities.Length == 0 ||
                identities.Any(identity =>
                    string.Equals(identity.outcome, "Failed", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(identity.failureMessage) || string.IsNullOrWhiteSpace(identity.topStackFrame))))
            {
                receiptInapplicable = true;
                return false;
            }
            var receipt = new
            {
                policyVersion = EvidenceRetentionPolicy.Version,
                sweepId,
                goalId,
                attemptId,
                source = Path.GetFileName(trxPath),
                trxBytes,
                recordedAt,
                total = counters.Attribute("total")?.Value,
                executed = counters.Attribute("executed")?.Value,
                passed = counters.Attribute("passed")?.Value,
                failed = counters.Attribute("failed")?.Value,
                testIdentities = identities
            };
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(receipt));
            File.Move(temporaryPath, receiptPath, overwrite: refreshExisting);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or JsonException)
        {
            TryDelete(temporaryPath);
            return false;
        }
    }

    internal static bool IsAcceptanceSequenceIndex(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("attempt-sequence.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathContainedBy(string directory, string path) =>
        IsContainedRelativePath(Path.GetRelativePath(Path.GetFullPath(directory), Path.GetFullPath(path)));

    internal static bool IsContainedRelativePath(string relative) =>
        !Path.IsPathRooted(relative) &&
        !relative.Equals("..", StringComparison.Ordinal) &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
        !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

    private static int SweepPrompts(
        string orchestratorDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now,
        StorageRetentionReclaimOptions reclaim,
        List<EvidenceRetentionDecision> decisions)
    {
        var root = Path.Combine(orchestratorDirectory, "prompts");
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var ownersByPath = goals
            .SelectMany(goal => (goal.PromptPaths ?? []).Select(path => (Path: Path.GetFullPath(path), Goal: goal)))
            .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Goal).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
        {
            var fullPath = Path.GetFullPath(path);
            if (!ownersByPath.TryGetValue(fullPath, out var owners) || owners.Length != 1)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.Prompts,
                    EvidenceRetentionAction.RetainedUndecidable,
                    path,
                    null,
                    owners is { Length: > 1 } ? EvidenceOwnerResolution.AmbiguousPrefix : EvidenceOwnerResolution.Unrecorded,
                    owners is { Length: > 1 } ? "prompt-path-has-multiple-recorded-owners" : "prompt-path-is-unrecorded"));
                continue;
            }

            var goal = owners[0];
            if (!goal.IsTerminal)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.Prompts,
                    EvidenceRetentionAction.Preserved,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.NonTerminal,
                    UnfinishedEvidenceReason(File.GetLastWriteTimeUtc(path), now, reclaim)));
                continue;
            }

            if (now - File.GetLastWriteTimeUtc(path) <= WorkerDeletionAge)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.Prompts,
                    EvidenceRetentionAction.Preserved,
                    path,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "within-grace-period"));
                continue;
            }

            var length = SafeLength(path);
            var deletion = TryDeleteExclusive(path);
            decisions.Add(new EvidenceRetentionDecision(
                EvidenceArtifactFamily.Prompts,
                deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                path,
                goal.GoalId,
                EvidenceOwnerResolution.UniqueTerminal,
                deletion.Success ? "past-deletion-age" : "exclusive-delete-failed",
                BytesAttempted: length,
                BytesReclaimed: deletion.Success ? length : 0,
                FailureExceptionType: deletion.ExceptionType));
            if (deletion.Success)
            {
                deleted++;
            }
        }

        return deleted;
    }

    private static void RecordGoalEventPreservation(
        string orchestratorDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        List<EvidenceRetentionDecision> decisions)
    {
        var root = GoalEventFilePaths.EventsDirectory(orchestratorDirectory);
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            var goalId = Path.GetFileNameWithoutExtension(path);
            var owners = goals.Where(goal => goal.GoalId.Equals(goalId, StringComparison.OrdinalIgnoreCase)).ToArray();
            decisions.Add(new EvidenceRetentionDecision(
                EvidenceArtifactFamily.GoalEvents,
                owners.Length == 1 ? EvidenceRetentionAction.Preserved : EvidenceRetentionAction.RetainedUndecidable,
                path,
                owners.Length == 1 ? owners[0].GoalId : null,
                owners.Length == 1
                    ? owners[0].IsTerminal ? EvidenceOwnerResolution.UniqueTerminal : EvidenceOwnerResolution.NonTerminal
                    : EvidenceOwnerResolution.Unmatched,
                owners.Length == 1 ? "replay-contract-requires-raw-jsonl" : "goal-event-owner-unmatched"));
        }
    }

    private static bool HasRequiredFailureSignature(JsonElement identity)
    {
        if (!identity.TryGetProperty("outcome", out var outcome) ||
            !string.Equals(outcome.GetString(), "Failed", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return identity.TryGetProperty("failureMessage", out var message) &&
            !string.IsNullOrWhiteSpace(message.GetString()) &&
            identity.TryGetProperty("topStackFrame", out var topStackFrame) &&
            !string.IsNullOrWhiteSpace(topStackFrame.GetString());
    }

    private static string? BoundTrxReceiptText(string? value)
    {
        const int maxLength = 4096;
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? null
            : trimmed.Length <= maxLength
                ? trimmed
                : trimmed[..maxLength];
    }

    private static string? FirstNonEmptyLine(string? value) =>
        BoundTrxReceiptText(value?
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault());

    private static int ArchiveGoalJournals(
        string executionDirectory,
        IReadOnlyCollection<StorageRetentionGoal> goals,
        List<EvidenceRetentionDecision> decisions)
    {
        var archived = 0;
        foreach (var goal in goals.Where(goal => goal.IsTerminal))
        {
            var source = GoalOperationJournal.PathFor(executionDirectory, new GoalId(goal.GoalId));
            if (!File.Exists(source))
            {
                continue;
            }

            var journal = GoalOperationJournal.Read(executionDirectory, new GoalId(goal.GoalId));
            if (!GoalOperationJournal.HasRetiredTerminalDisposition(journal))
            {
                continue;
            }

            var destination = GoalOperationJournal.ArchivePathFor(executionDirectory, new GoalId(goal.GoalId));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    destination = Path.Combine(
                        Path.GetDirectoryName(destination)!,
                        $"{goal.GoalId}-{Guid.NewGuid():N}.jsonl");
                }
                File.Move(source, destination);
                archived++;
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.GoalOperationJournals,
                    EvidenceRetentionAction.Preserved,
                    destination,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "retired-journal-archived"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                decisions.Add(new EvidenceRetentionDecision(
                    EvidenceArtifactFamily.GoalOperationJournals,
                    EvidenceRetentionAction.DeferredLocked,
                    source,
                    goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal,
                    "journal-archive-failed",
                    FailureExceptionType: ex.GetType().Name));
            }
        }

        return archived;
    }

    internal static (bool Success, string? ExceptionType) TryDeleteExclusive(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
            }
            File.Delete(path);
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, ex.GetType().Name);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static (bool Success, long Bytes, string? ExceptionType) TryMeasureDirectory(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return (false, 0, nameof(IOException));
            }

            long bytes = 0;
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bytes = checked(bytes + file.Length);
            }

            return (true, bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return (false, 0, ex.GetType().Name);
        }
    }

    private static (bool Success, long BytesAttempted, string? ExceptionType) TryDeleteDirectory(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return (false, 0, nameof(IOException));
            }
            long bytes = 0;
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
                bytes = checked(bytes + file.Length);
            RecursiveDirectoryRemoval.Delete(path, out _, out _,
                new DirectoryRemovalRetry(1, TimeSpan.Zero));
            return (true, bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return (false, 0, ex.GetType().Name);
        }
    }

    private sealed record MtpRunOwnership(
        string AttemptId,
        DateTimeOffset CreatedAt,
        bool IsAttributed,
        int? OwnerProcessId);

    private sealed record MtpUnattributedCandidate(
        string Path,
        DateTimeOffset CreatedAt,
        int? OwnerProcessId);

    private sealed record MtpUnattributedMeasuredCandidate(
        MtpUnattributedCandidate Candidate,
        long Bytes);

    private sealed record MtpAttemptOwner(
        StorageRetentionGoal Goal,
        RetentionAttemptIdentity Attempt,
        string GoalDirectory,
        IReadOnlySet<string> ProtectedAttemptIds);

    private sealed record MtpRetentionCandidate(
        string Path,
        DateTimeOffset CreatedAt,
        MtpAttemptOwner Owner);

    private sealed class MutexLease : IDisposable
    {
        private readonly Mutex _mutex;
        private bool _ownsMutex;

        private MutexLease(Mutex mutex, bool ownsMutex)
        {
            _mutex = mutex;
            _ownsMutex = ownsMutex;
        }

        public static MutexLease? TryAcquire(string name) => TryAcquire(name, TimeSpan.Zero);

        public static MutexLease? TryAcquire(string name, TimeSpan timeout)
        {
            var mutex = new Mutex(false, name);
            try
            {
                var ownsMutex = false;
                try
                {
                    ownsMutex = mutex.WaitOne(timeout);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }

                if (!ownsMutex)
                {
                    mutex.Dispose();
                    return null;
                }

                return new MutexLease(mutex, ownsMutex: true);
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_ownsMutex)
            {
                _mutex.ReleaseMutex();
                _ownsMutex = false;
            }

            _mutex.Dispose();
        }
    }
}
