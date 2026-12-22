using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class LiveProgressEvidenceReclaim
{
    private const string LiveReason = "live-progress-invocation-live";
    private const string HeldReason = "live-progress-held-by";
    private const string UnavailableReason = "live-progress-liveness-evidence-unavailable";
    private const string ReconciledReason = "live-progress-attempt-reconciled";
    private const string StaleReason = "live-progress-stale-unheld";

    internal static HashSet<string> Sweep(
        string goalDirectory, EvidenceArtifactFamily family, string goalId, DateTimeOffset now,
        Action<EvidenceRetentionDecision> record)
    {
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timeout = AcceptanceCheckTimeouts.DefaultTimeout;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var path in Directory.EnumerateFiles(goalDirectory, "*", options))
        {
            var decision = Evaluate(path, goalDirectory, family, goalId, now, timeout);
            if (decision?.Action == EvidenceRetentionAction.Deleted)
            {
                // Recheck the metadata, file stamp and holders before the exclusive delete.
                decision = Evaluate(path, goalDirectory, family, goalId, now, timeout);
                if (decision?.Action == EvidenceRetentionAction.Deleted)
                {
                    var deletion = StorageRetentionMaintenance.TryDeleteExclusive(path);
                    decision = deletion.Success
                        ? decision with { BytesReclaimed = decision.BytesAttempted }
                        : decision with
                    {
                        Action = EvidenceRetentionAction.DeferredLocked,
                        Reason = "live-progress-delete-failed",
                        FailureExceptionType = deletion.ExceptionType
                    };
                }
            }
            if (decision is null)
                continue;

            if (decision.Action != EvidenceRetentionAction.Deleted)
                retained.Add(path);
            record(decision);
        }
        return retained;
    }

    internal static EvidenceRetentionDecision? Evaluate(
        string path, string goalDirectory, EvidenceArtifactFamily family, string goalId,
        DateTimeOffset now, TimeSpan timeout, Func<string, FileHandleHolderObservation>? readHolders = null)
    {
        if (GateAttemptFileKinds.Classify(path) is not { Retention: GateAttemptFileKinds.Lifetime.LiveProgress } kind)
            return null;

        var (attemptId, outcome) = ReadOwningOutcome(path, goalDirectory, goalId, kind);
        long length;
        bool stale;
        try
        {
            var file = new FileInfo(path);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return Decision(EvidenceRetentionAction.RetainedUndecidable, UnavailableReason);
            length = file.Length;
            stale = now - file.LastWriteTimeUtc > timeout;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Decision(EvidenceRetentionAction.RetainedUndecidable, UnavailableReason);
        }

        var observation = (readHolders ?? FileHandleHolders.Read)(path);
        if (observation.Failure is not null)
            return Decision(EvidenceRetentionAction.RetainedUndecidable, UnavailableReason);

        var held = observation.Holders.Count > 0;
        if (outcome == ConductorParallelAcceptanceAttemptOutcome.Running && (!stale || held))
        {
            var reason = held ? $"{LiveReason}; {HeldReason}:{observation.Format()}" : LiveReason;
            return Decision(EvidenceRetentionAction.DeferredLive, reason);
        }
        if (held)
            return Decision(EvidenceRetentionAction.DeferredLocked, $"{HeldReason}:{observation.Format()}");
        if (outcome is not null && outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
            return Decision(EvidenceRetentionAction.Deleted, ReconciledReason, length);
        if (stale)
            return Decision(EvidenceRetentionAction.Deleted, StaleReason, length);

        return Decision(EvidenceRetentionAction.RetainedUndecidable, UnavailableReason);

        EvidenceRetentionDecision Decision(EvidenceRetentionAction action, string reason, long bytes = 0) =>
            new(family, action, path, goalId, EvidenceOwnerResolution.Unrecorded, reason, attemptId,
                BytesAttempted: bytes);
    }

    private static (string? AttemptId, ConductorParallelAcceptanceAttemptOutcome? Outcome) ReadOwningOutcome(
        string path, string goalDirectory, string goalId, GateAttemptFileKinds.Kind kind)
    {
        try
        {
            var records = AttemptIds(path, goalDirectory, kind)
                .Select(id => Path.Combine(goalDirectory, id + AttemptRecordGroup.MetadataSuffix))
                .Where(AttemptRecordExists)
                .Take(2)
                .ToArray();
            if (records.Length != 1)
                return (null, null);

            using var stream = new FileStream(records[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var metadata = document.RootElement;
            if (!metadata.TryGetProperty("attemptId", out var idValue) || idValue.GetString() is not { } attemptId ||
                !metadata.TryGetProperty("goalId", out var goalValue) ||
                !StorageRetentionMaintenance.MatchesAttemptRecordIdentity(records[0], goalDirectory, goalId,
                    attemptId, goalValue.GetString()) ||
                !metadata.TryGetProperty("outcome", out var outcomeValue) || ReadOutcome(outcomeValue) is not { } outcome)
                return (null, null);

            if (outcome == ConductorParallelAcceptanceAttemptOutcome.Running)
                return (attemptId, outcome);

            var reconciled = outcome == ConductorParallelAcceptanceAttemptOutcome.Reconciled ||
                (metadata.TryGetProperty("reconciledAt", out var value) &&
                 value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _));
            return (attemptId, reconciled && !StorageRetentionMaintenance.AcceptanceHolderPreventsRetention(metadata)
                ? outcome : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or InvalidDataException or FormatException)
        {
            return (null, null);
        }
    }

    private static ConductorParallelAcceptanceAttemptOutcome? ReadOutcome(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
            Enum.IsDefined((ConductorParallelAcceptanceAttemptOutcome)number))
            return (ConductorParallelAcceptanceAttemptOutcome)number;

        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } name &&
            Enum.TryParse<ConductorParallelAcceptanceAttemptOutcome>(name, ignoreCase: true, out var outcome) &&
            Enum.IsDefined(outcome) && outcome.ToString().Equals(name, StringComparison.OrdinalIgnoreCase))
            return outcome;

        return null;
    }

    private static IEnumerable<string> AttemptIds(string path, string goalDirectory, GateAttemptFileKinds.Kind kind)
    {
        const string receiptsSuffix = ".receipts";
        var relative = Path.GetRelativePath(goalDirectory, path);
        if (!StorageRetentionMaintenance.IsContainedRelativePath(relative))
            yield break;

        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (separator >= 0)
        {
            var directory = relative[..separator];
            yield return directory;
            if (directory.EndsWith(receiptsSuffix, StringComparison.OrdinalIgnoreCase))
                yield return directory[..^receiptsSuffix.Length];
            yield break;
        }

        // Only flat artifacts with a dotted suffix in the catalog can carry an attempt prefix.
        if (!kind.FileNamePattern.StartsWith("*.", StringComparison.Ordinal))
            yield break;

        var stemLength = relative.Length - (kind.FileNamePattern.Length - 1);
        if (stemLength <= 0)
            yield break;

        yield return relative[..stemLength];
    }

    private static bool AttemptRecordExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The attempt record is not a regular file.");
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}
