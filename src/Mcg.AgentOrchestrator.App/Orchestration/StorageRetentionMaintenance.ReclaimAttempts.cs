using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class StorageRetentionMaintenance
{
    private const string FinishedSummarySourceChangedReason = "finished-attempt-summary-source-changed";

    internal static bool IsReclaimableTerminalStatus(Mcg.AgentOrchestrator.Core.GoalStatus status) =>
        status is Mcg.AgentOrchestrator.Core.GoalStatus.Completed or
            Mcg.AgentOrchestrator.Core.GoalStatus.Cancelled or
            Mcg.AgentOrchestrator.Core.GoalStatus.Superseded;

    private static int SweepOperatorAttemptEntries(
        string directory, EvidenceArtifactFamily family, DateTimeOffset now,
        StorageRetentionReclaimOptions options, AttemptRetentionDecisions decisions)
    {
        var deleted = 0;
        if (options.OwnerlessAttemptMaxAge is not { } ageLimit)
        {
            decisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                directory, null, EvidenceOwnerResolution.Unrecorded,
                "goal-directory-has-no-unique-full-id-owner"));
            return 0;
        }
        FileSystemInfo[] entries;
        try
        {
            var root = new DirectoryInfo(directory);
            root.Refresh();
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Operator attempt root is a reparse point.");
            entries = root.EnumerateFileSystemInfos().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            decisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.DeferredLocked,
                directory, null, EvidenceOwnerResolution.Unrecorded,
                "operator-attempt-enumeration-failed", FailureExceptionType: ex.GetType().Name));
            return 0;
        }
        foreach (var entry in entries)
        {
            var (decision, bytes) = ReclaimAgedEntry(entry, family, null, EvidenceOwnerResolution.Unrecorded,
                "ownerless-operator-attempt-past-age", ageLimit, now);
            decisions.AddEntry(decision, entry, bytes);
            if (decision.Action == EvidenceRetentionAction.Deleted) deleted++;
        }
        TryRemoveEmptyAttemptDirectory(directory, family, null, decisions.Decisions);
        return deleted;
    }

    private static int TryReclaimUnknownGoalDirectory(
        string directory, EvidenceArtifactFamily family, DateTimeOffset now,
        StorageRetentionReclaimOptions options, AttemptRetentionDecisions decisions)
    {
        if (options.OwnerlessAttemptMaxAge is not { } ageLimit)
        {
            decisions.AddDirectory(new EvidenceRetentionDecision(family, EvidenceRetentionAction.RetainedUndecidable,
                directory, null, EvidenceOwnerResolution.Unmatched,
                "goal-directory-has-no-unique-full-id-owner"));
            return 0;
        }
        var entry = new DirectoryInfo(directory);
        var (decision, bytes) = ReclaimAgedEntry(entry, family, null, EvidenceOwnerResolution.Unmatched,
            "unknown-goal-directory-past-age", ageLimit, now);
        decisions.AddEntry(decision, entry, bytes);
        return decision.Action == EvidenceRetentionAction.Deleted ? 1 : 0;
    }

    internal static int ReclaimTerminalGoalAttempts(
        string directory, EvidenceArtifactFamily family, StorageRetentionGoal goal,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts, DateTimeOffset now,
        StorageRetentionReclaimOptions options, List<EvidenceRetentionDecision> decisions,
        ISet<string> retainedAttemptIds, IReadOnlySet<string> retainedMtpAttemptOwnerKeys,
        Action<string>? enumerationObserver = null,
        Func<string, IEnumerable<FileSystemInfo>, IReadOnlyCollection<RetentionAttemptIdentity>,
            StorageRetentionAttemptEntryOwnership>? buildOwnership = null,
        AcceptanceArtifactOwnerRecord.ReadScope? ownerRecords = null,
        ISet<RetentionAttemptIdentity>? agedFlatAttempts = null)
    {
        if (options.TerminalGoalAttemptMaxAge is not { } ageLimit) return 0;
        var deleted = 0;
        var protectedAttemptIds = EvidenceRetentionPolicy.ProtectedAttemptIds(attempts);
        // A failed enumeration must produce a decision for each eligible attempt at its original position.
        var ownership = new Lazy<StorageRetentionAttemptEntryOwnership>(() =>
            (buildOwnership ?? StorageRetentionAttemptEntryOwnership.Build)(directory, EnumerateEntries(), attempts));
        foreach (var attempt in attempts.OrderByDescending(item => item.AttemptId.Length))
        {
            if (retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goal.GoalId, attempt.AttemptId)))
            {
                retainedAttemptIds.Add(attempt.AttemptId);
                continue;
            }
            IReadOnlyList<FileSystemInfo> entries;
            try
            {
                entries = ownership.Value.EntriesFor(attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                decisions.Add(new EvidenceRetentionDecision(family, EvidenceRetentionAction.DeferredLocked,
                    directory, goal.GoalId, EvidenceOwnerResolution.UniqueTerminal,
                    "terminal-attempt-enumeration-failed", attempt.AttemptId, attempt.Ordinal,
                    FailureExceptionType: ex.GetType().Name));
                continue;
            }
            if (entries.Count == 0) continue;
            // Flat non-final files need the file pass's snapshot and owner recheck.
            var flatUnprotected = !entries.Any(entry => entry is DirectoryInfo) &&
                !protectedAttemptIds.Contains(attempt.AttemptId);
            if (flatUnprotected && (goal.TerminalAt is not null ||
                entries.Any(entry => FinishedAttemptEvidenceSummary.IsTrx(entry.FullName))))
                continue;
            // The attempt is one retention unit: a fresh member protects every member.
            var blocksUnitReclaim = false;
            var measurements = entries.Select(entry => TryMeasureEntry(entry, file =>
            {
                if (ownerRecords is null || blocksUnitReclaim)
                    return;

                // Nested sidecars are part of the unit. For flat artifacts the sidecars are sibling entries.
                var isSidecar = AcceptanceArtifactOwnerRecord.IsCommittedPath(file.FullName);
                if (!isSidecar && entry is DirectoryInfo)
                    return;

                var (recordedAttempt, fault) = isSidecar
                    ? ownerRecords.ReadCommittedRecord(file.FullName)
                    : ownerRecords.Read(file.FullName);
                blocksUnitReclaim = fault is not null ||
                    (recordedAttempt is not null &&
                     !recordedAttempt.Equals(attempt.AttemptId, StringComparison.OrdinalIgnoreCase));
            })).ToArray();
            var measureFailed = measurements.Any(measurement => !measurement.Success);
            var withinGrace = !measureFailed &&
                now - measurements.Max(measurement => measurement.Newest) <= MaxAttemptGrace(ageLimit);
            // A fresh sibling (often the metadata) must not shield older disposable files
            // in a flat, unprotected attempt from the existing per-file pass.
            if (flatUnprotected)
            {
                if (!measureFailed && !withinGrace && !blocksUnitReclaim)
                    agedFlatAttempts?.Add(attempt);
                continue;
            }
            if (measureFailed)
            {
                retainedAttemptIds.Add(attempt.AttemptId);
                decisions.Add(new EvidenceRetentionDecision(family, EvidenceRetentionAction.DeferredLocked,
                    directory, goal.GoalId, EvidenceOwnerResolution.UniqueTerminal,
                    "terminal-attempt-measure-failed", attempt.AttemptId, attempt.Ordinal));
                continue;
            }
            if (withinGrace)
            {
                retainedAttemptIds.Add(attempt.AttemptId);
                continue;
            }
            // Let the per-file pass handle invalid records and artifacts recorded by another attempt.
            if (blocksUnitReclaim)
                continue;

            var metadataName = attempt.AttemptId + AttemptRecordGroup.MetadataSuffix;
            var deletionOrder = entries
                .Select(entry => (Entry: entry, Rank: AttemptRecordGroup.RemovalRank(entry.Name, metadataName)))
                .OrderBy(item => item.Rank);
            var deleteFailed = false;
            foreach (var (entry, rank) in deletionOrder)
            {
                // A failed removal protects all remaining record files, including the attempt record itself.
                if (deleteFailed && rank > 0)
                    break;
                var (decision, _) = ReclaimAgedEntry(entry, family, goal.GoalId,
                    EvidenceOwnerResolution.UniqueTerminal, "terminal-goal-attempt-past-age",
                    ageLimit, now, attempt);
                decisions.Add(decision);
                if (decision.Action == EvidenceRetentionAction.Deleted)
                {
                    deleted++;
                }
                else
                {
                    deleteFailed = true;
                    retainedAttemptIds.Add(attempt.AttemptId);
                }
            }
        }
        TryRemoveEmptyAttemptDirectory(directory, family, goal.GoalId, decisions);
        return deleted;

        IEnumerable<FileSystemInfo> EnumerateEntries()
        {
            enumerationObserver?.Invoke(directory);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                yield return entry;
        }
    }

    private static Dictionary<string, IReadOnlyDictionary<string, FinishedAttemptEvidenceSummary.FileStamp>?>?
        PrepareFinishedAttemptSummaries(
            string root, string directory, EvidenceArtifactFamily family, StorageRetentionGoal goal,
            IReadOnlyCollection<RetentionAttemptIdentity> attempts, IReadOnlySet<string> protectedAttemptIds,
            IReadOnlySet<string> retainedMtpAttemptOwnerKeys, bool pastTerminalWindow, bool pastUnfinishedLimit,
            AcceptanceArtifactOwnerRecord.ReadScope ownerRecords, AttemptRetentionDecisions decisions)
    {
        var isPreReview = family == EvidenceArtifactFamily.PreReviewEvidenceAttempts;
        var eligibleAttempts = attempts.Where(attempt =>
        {
            var isProtected = protectedAttemptIds.Contains(attempt.AttemptId);
            return !retainedMtpAttemptOwnerKeys.Contains(AttemptOwnerKey(goal.GoalId, attempt.AttemptId)) &&
                (pastUnfinishedLimit ? !goal.IsTerminal || isProtected : !isPreReview || !isProtected) &&
                (!pastTerminalWindow || isProtected);
        }).ToArray();
        if ((isPreReview || pastUnfinishedLimit) && eligibleAttempts.Length == 0)
            return null;

        var reductions = new Dictionary<string, IReadOnlyDictionary<string, FinishedAttemptEvidenceSummary.FileStamp>?>(
            StringComparer.OrdinalIgnoreCase);
        var inventory = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Owner: ResolveFinishedAttemptOwner(root, goal.GoalId, attempts, path, ownerRecords)))
            .Where(item => item.Owner.Attempt is not null)
            .ToLookup(item => item.Owner.Attempt!.AttemptId, StringComparer.OrdinalIgnoreCase);
        // An existing summary can authorize a retry after the original TRX was removed.
        if (pastUnfinishedLimit && !eligibleAttempts.Any(attempt =>
            inventory[attempt.AttemptId].Any(item => FinishedAttemptEvidenceSummary.IsTrx(item.Path)) ||
            File.Exists(Path.Combine(directory, attempt.AttemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix))))
            return null;

        foreach (var attempt in eligibleAttempts)
        {
            var attemptId = attempt.AttemptId;
            var artifacts = inventory[attemptId];
            var reclaimablePaths = artifacts.Select(item => item.Path).Where(path =>
                IsFinishedAttemptPayload(attemptId, path, pastUnfinishedLimit));
            var coverage = FinishedAttemptEvidenceSummary.TryEnsure(directory, attemptId, reclaimablePaths,
                out var failureExceptionType);
            reductions.Add(attemptId, coverage);
            if (coverage is not null)
                continue;

            foreach (var item in artifacts)
            {
                decisions.AddFile(new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                    item.Path, goal.GoalId,
                    goal.IsTerminal ? EvidenceOwnerResolution.UniqueTerminal : EvidenceOwnerResolution.NonTerminal,
                    FinishedAttemptEvidenceSummary.FailureReason, attemptId, attempt.Ordinal,
                    FailureExceptionType: failureExceptionType, OwnershipSource: item.Owner.Source));
            }
        }
        return reductions;
    }

    private static RetentionPathOwner ResolveFinishedAttemptOwner(
        string root, string goalId, IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        string path, AcceptanceArtifactOwnerRecord.ReadScope ownerRecords)
    {
        if (AcceptanceArtifactOwnerRecord.IsCommittedPath(path))
        {
            var (recordedAttempt, fault) = ownerRecords.ReadCommittedRecord(path);
            var recordedOwner = fault is null ? attempts.FirstOrDefault(attempt =>
                attempt.AttemptId.Equals(recordedAttempt, StringComparison.OrdinalIgnoreCase)) : null;
            return new RetentionPathOwner(recordedOwner, EvidenceOwnershipSource.RecordedAtCreation, fault is not null);
        }

        var owner = EvidenceRetentionPolicy.ResolveOwner(attempts, path, ownerRecords);
        if (owner.Attempt is not null || owner.Ambiguous)
            return owner;

        // Attempt-prefixed sidecars need not be listed in the original artifact declarations.
        owner = EvidenceRetentionPolicy.ResolveLegacyOwner(attempts, path);
        if (owner.Attempt is not null || owner.Ambiguous)
            return owner;

        if (AttemptDirectoryGoalOwner.TryResolve(root, path, goalId, out var directoryAttempt) &&
            attempts.FirstOrDefault(attempt => attempt.AttemptId.Equals(directoryAttempt, StringComparison.OrdinalIgnoreCase))
                is { } directoryOwner)
            return new RetentionPathOwner(directoryOwner, EvidenceOwnershipSource.InferredFromDirectory, Ambiguous: false);

        return owner;
    }

    private static bool IsFinishedAttemptPayload(string attemptId, string path, bool pastUnfinishedLimit)
    {
        var fileName = Path.GetFileName(path);
        if (pastUnfinishedLimit && (fileName.Equals("receipt.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("gate-verdict.json", StringComparison.OrdinalIgnoreCase)))
            return false;

        return !ProtectedAttemptEvidenceKeepSet.Contains(attemptId, fileName) &&
            !AcceptanceArtifactOwnerRecord.IsCommittedPath(path) && !IsAcceptanceSequenceIndex(path) &&
            !(fileName.StartsWith(attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix + ".", StringComparison.OrdinalIgnoreCase) &&
              fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static void TryRemoveEmptyAttemptDirectory(
        string directory, EvidenceArtifactFamily family, string? goalId,
        List<EvidenceRetentionDecision> decisions)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            decisions.Add(new EvidenceRetentionDecision(family, EvidenceRetentionAction.DeferredLocked,
                directory, goalId, EvidenceOwnerResolution.Unrecorded,
                "empty-attempt-directory-delete-failed", FailureExceptionType: ex.GetType().Name));
        }
    }

    private static (EvidenceRetentionDecision Decision, long? RetainedBytes) ReclaimAgedEntry(
        FileSystemInfo entry, EvidenceArtifactFamily family, string? goalId,
        EvidenceOwnerResolution owner, string reason, TimeSpan ageLimit, DateTimeOffset now,
        RetentionAttemptIdentity? attempt = null)
    {
        var measure = TryMeasureEntry(entry);
        if (!measure.Success)
        {
            return (new EvidenceRetentionDecision(family, EvidenceRetentionAction.DeferredLocked,
                entry.FullName, goalId, owner, "attempt-measure-failed",
                attempt?.AttemptId, attempt?.Ordinal, FailureExceptionType: measure.ExceptionType),
                entry is DirectoryInfo ? null : measure.Bytes);
        }
        if (now - measure.Newest <= MaxAttemptGrace(ageLimit))
        {
            return (new EvidenceRetentionDecision(family, EvidenceRetentionAction.Preserved,
                entry.FullName, goalId, owner, "within-grace-period", attempt?.AttemptId, attempt?.Ordinal),
                measure.Bytes);
        }
        var isDirectory = entry is DirectoryInfo;
        var deletion = isDirectory
            ? TryDeleteAttemptDirectory(entry.FullName)
            : DeleteMeasuredFile(entry.FullName, measure.Bytes);
        // Recursive deletion can remove some children before failing. Record the remaining directory bytes.
        long? retainedBytes = deletion.Success ? 0 : isDirectory ? null : measure.Bytes;
        return (new EvidenceRetentionDecision(family,
            deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
            entry.FullName, goalId, owner, deletion.Success ? reason : "attempt-delete-failed",
            attempt?.AttemptId, attempt?.Ordinal, BytesAttempted: measure.Bytes,
            BytesReclaimed: deletion.Success ? measure.Bytes : 0,
            FailureExceptionType: deletion.ExceptionType), retainedBytes);
    }

    private static TimeSpan MaxGrace(TimeSpan configured) =>
        configured > WorkerCompressionAge ? configured : WorkerCompressionAge;

    internal static TimeSpan MaxAttemptGrace(TimeSpan configured) =>
        configured > AcceptanceArtifactMaxAge ? configured : AcceptanceArtifactMaxAge;

    private static (bool Success, long BytesAttempted, string? ExceptionType) DeleteMeasuredFile(
        string path, long bytes)
    {
        var result = TryDeleteExclusive(path);
        return (result.Success, bytes, result.ExceptionType);
    }

    private static (bool Success, long BytesAttempted, string? ExceptionType) TryDeleteAttemptDirectory(string path)
    {
        var measurement = TryMeasureEntry(new DirectoryInfo(path));
        if (!measurement.Success) return (false, 0, measurement.ExceptionType);
        try
        {
            Directory.Delete(path, recursive: true);
            return (true, measurement.Bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, 0, ex.GetType().Name);
        }
    }

    private static (bool Success, DateTimeOffset Newest, long Bytes, string? ExceptionType) TryMeasureEntry(
        FileSystemInfo entry,
        Action<FileInfo>? visitFile = null)
    {
        try
        {
            entry.Refresh();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                return (false, default, 0, nameof(IOException));
            if (entry is FileInfo file)
            {
                visitFile?.Invoke(file);
                return (true, file.LastWriteTimeUtc, file.Length, null);
            }
            var newest = DateTimeOffset.MinValue;
            long bytes = 0;
            var any = false;
            foreach (var child in ((DirectoryInfo)entry).EnumerateFileSystemInfos())
            {
                any = true;
                var measured = TryMeasureEntry(child, visitFile);
                if (!measured.Success) return measured;
                if (measured.Newest > newest) newest = measured.Newest;
                bytes = checked(bytes + measured.Bytes);
            }
            return (true, any ? newest : entry.LastWriteTimeUtc, bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return (false, default, 0, ex.GetType().Name);
        }
    }
}
