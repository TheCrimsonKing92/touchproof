using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorParallelAcceptanceAttemptCoordinator
{
    private readonly bool _usesDurableHolderLease;
    internal bool LaunchesDurableHolder =>
        _usesDurableHolderLease && !_runInline && _attemptCompletionGateForTests is null;
    private readonly SpawnProcessIdentity _generationIdentity;
    private readonly Func<int, bool> _isHolderProcessAbsent;
    private readonly Func<DateTimeOffset?> _hostBootTime;
    private readonly AcceptanceHolderLease? _holderLease;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _holderHolds = new();
    private AcceptanceHolderLease HolderLease => _holderLease ?? new(utcNow: _utcNow,
        eventSink: line => _conductEventLogWriter?.Append("acceptance-holder", null, line));

    // Operator preflight observes the same capacity boundary without adopting, releasing,
    // reconciling, or writing receipts. The conductor owns those transitions.
    internal bool ReservesCapacityReadOnly(ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.ExecutionProtocol == "in-process")
            return attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running && !IsReconciled(attempt);
        var binding = AcceptanceHolderBinding.For(attempt);
        if (MissingHolderLeaseReservation(attempt, binding) is { } missing) return missing;
        if (attempt.HolderContractVersion == 1 || File.Exists(binding.LeasePath))
            return ReservesHolderLeaseReadOnly(attempt, binding);
        return LegacyHolderSettlementReason(attempt) is null ||
            attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running && File.Exists(attempt.ResultPath);
    }

    // A holder-contract attempt whose lease file is gone cannot be read. A reconciled one is
    // settled; an unreconciled one keeps its reservation rather than being counted as free.
    private static bool? MissingHolderLeaseReservation(ConductorParallelAcceptanceAttempt attempt,
        AcceptanceHolderBinding binding) =>
        attempt.HolderContractVersion == 1 && AcceptanceHolderLease.IsMissing(binding)
            ? !IsReconciled(attempt)
            : null;

    internal bool OwnsWorkspaceReadOnly(ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.ExecutionProtocol == "in-process")
            return attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running && !IsReconciled(attempt);
        var binding = AcceptanceHolderBinding.For(attempt);
        if (MissingHolderLeaseReservation(attempt, binding) is { } missing) return missing;
        if (attempt.HolderContractVersion == 1 || File.Exists(binding.LeasePath))
            return ReservesHolderLeaseReadOnly(attempt, binding);
        return LegacyHolderSettlementReason(attempt) is null;
    }

    private bool ReservesHolderLeaseReadOnly(
        ConductorParallelAcceptanceAttempt attempt, AcceptanceHolderBinding binding)
    {
        try
        {
            return HolderLease.Read(binding).Phase is not ("Released" or "Cancelled");
        }
        catch (Exception ex) when (attempt.HolderContractVersion == 1 && IsMissingHolderRead(ex, binding))
        {
            return !IsReconciled(attempt);
        }
    }

    private static bool IsMissingHolderRead(Exception ex, AcceptanceHolderBinding binding) =>
        (ex is FileNotFoundException or DirectoryNotFoundException) && AcceptanceHolderLease.IsMissing(binding);

    private static bool IsReconciledMissingHolder(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.HolderContractVersion == 1 && IsReconciled(attempt) &&
        AcceptanceHolderLease.IsMissing(AcceptanceHolderBinding.For(attempt));

    private bool MissingHolderReservesCapacity(ConductorParallelAcceptanceAttempt attempt)
    {
        if (IsReconciled(attempt)) return false;
        RecordHolderHold(attempt, "holder-lease-absent");
        return true;
    }

    private bool ReservesHolderLease(ConductorParallelAcceptanceAttempt attempt)
    {
        var binding = AcceptanceHolderBinding.For(attempt);
        if (AcceptanceHolderLease.IsMissing(binding)) return MissingHolderReservesCapacity(attempt);

        AcceptanceHolderObservation observation;
        try
        {
            if (attempt.OwnerProcessStartedAt is { } started && attempt.OwnerExecutablePath is { } image)
            {
                HolderLease.ValidateRecordedHolder(binding, new(attempt.OwnerProcessId, started, image));
                _ = HolderLease.ReconcileUnclaimed(binding, new(attempt.OwnerProcessId, started, image));
            }
            observation = HolderLease.Observe(binding);
            if (observation.LeaseAbsent && AcceptanceHolderLease.IsMissing(binding))
                return MissingHolderReservesCapacity(attempt);
            if (observation.CanAdopt) _ = HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(attempt.Kind));
        }
        catch (Exception ex) when (IsMissingHolderRead(ex, binding))
        {
            return MissingHolderReservesCapacity(attempt);
        }
        catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is { } fault)
        {
            RecordHolderHold(attempt, fault);
            return true;
        }
        if (observation.ReservesCapacity)
        {
            if (observation.Fault is { } fault) RecordHolderHold(attempt, fault);
            else if (!observation.CanAdopt) RecordHolderHold(attempt, observation.Reason);
            return true;
        }
        if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running) return false;
        // A terminal holder artifact is insufficient until the attempt itself is terminalized.
        using var writer = _tryAcquireAttemptWriterLease(Path.GetDirectoryName(attempt.MetadataPath)!, TimeSpan.Zero);
        if (writer is null)
        {
            RecordHolderHold(attempt, "attempt-writer-lease-busy");
            return true;
        }
        lock (MetadataWriteGate)
        {
            var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
            if (current.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running &&
                !File.Exists(current.ResultPath))
            {
                var terminal = current with
                {
                    Outcome = ConductorParallelAcceptanceAttemptOutcome.ProcessDied,
                    TransientFailureCount = CountConsecutiveTransientFailures(current) + 1,
                    CompletedAt = _utcNow(), Detail = $"holder-tree-settled:{observation.Reason}"
                };
                WriteAttemptFile(terminal);
                AppendTerminalAttemptEvent(terminal);
            }
        }
        return false;
    }

    private bool ReservesLegacyHolder(ConductorParallelAcceptanceAttempt attempt)
    {
        if (!_usesDurableHolderLease)
        {
            // Injected holders obey the same identity fence: publication and reconciliation
            // cannot settle a live or unreadable holder. Fixtures signal holder exit explicitly.
            return _classifyHolder(attempt) != SpawnTrackedProcessStatus.DeadOrRecycled;
        }
        if (LegacyHolderSettlementReason(attempt) is null)
        {
            RecordHolderHold(attempt, "legacy-tree-settlement-unavailable");
            return true;
        }
        if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running &&
            LegacyAcceptanceHolderSettlement.HasTerminalReceipt(AcceptanceHolderBinding.For(attempt),
                attempt.OwnerProcessId, attempt.OwnerProcessStartedAt, attempt.OwnerExecutablePath, attempt.StartedAt))
            return false;
        // Holder settlement is independent of result publication. Terminalize under the
        // existing writer boundary before exposing capacity, preserving any published verdict.
        using var writer = _tryAcquireAttemptWriterLease(Path.GetDirectoryName(attempt.MetadataPath)!, TimeSpan.Zero);
        if (writer is null)
        {
            RecordHolderHold(attempt, "attempt-writer-lease-busy");
            return true;
        }
        lock (MetadataWriteGate)
        {
            var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
            var reason = LegacyHolderSettlementReason(current);
            if (reason is null) return true;
            if (current.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                if (File.Exists(current.ResultPath))
                {
                    // The regular result mapper owns the verdict. Admission waits for its
                    // terminal publication rather than replacing a valid result with failure.
                    return true;
                }
                var terminal = current with
                {
                    Outcome = ConductorParallelAcceptanceAttemptOutcome.ProcessDied,
                    TransientFailureCount = CountConsecutiveTransientFailures(current) + 1,
                    CompletedAt = _utcNow(), Detail = "legacy-holder-settled"
                };
                WriteAttemptFile(terminal);
                AppendTerminalAttemptEvent(terminal);
            }
            var binding = AcceptanceHolderBinding.For(current);
            if (LegacyAcceptanceHolderSettlement.RecordTerminal(binding, current.OwnerProcessId,
                current.OwnerProcessStartedAt, current.OwnerExecutablePath, current.StartedAt,
                _utcNow(), reason))
                _conductEventLogWriter?.Append("acceptance-holder", null,
                    $"ACCEPTANCE_HOLDER_RELEASE attempt={current.AttemptId} slot={binding.Slot} " +
                    $"holder={current.OwnerProcessId} holderStartedAt={current.OwnerProcessStartedAt:O} " +
                    $"holderImage={current.OwnerExecutablePath} receipt={LegacyAcceptanceHolderSettlement.TerminalReceiptPath(binding)} " +
                    $"reason={reason}");
        }
        return false;
    }

    private string? LegacyHolderSettlementReason(ConductorParallelAcceptanceAttempt attempt)
    {
        if (_hostBootTime() is { } boot && LegacyAcceptanceHolderSettlement.PredatesHostBoot(attempt, boot))
            return LegacyAcceptanceHolderSettlement.PredatesHostBootEvidence;

        if (LegacyAcceptanceHolderSettlement.HasPidAbsentTerminalReceipt(attempt))
            return LegacyAcceptanceHolderSettlement.IncompleteIdentityPidAbsentEvidence;

        if (LegacyAcceptanceHolderSettlement.IsAbsent(attempt.OwnerProcessId,
            attempt.OwnerProcessStartedAt, attempt.OwnerExecutablePath, () => _classifyHolder(attempt)))
            return "legacy-holder-absent-or-settled";

        // Owner ruling 2a386d93: only terminal, reconciled v0 parallel attempts can
        // settle an incomplete identity by PID absence. Any process at that PID holds.
        if (attempt.HolderContractVersion == 0 && attempt.ExecutionProtocol == "out-of-process" &&
            attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running && IsReconciled(attempt) &&
            (attempt.OwnerProcessStartedAt is null || string.IsNullOrWhiteSpace(attempt.OwnerExecutablePath)) &&
            attempt.OwnerProcessId > 0 && _isHolderProcessAbsent(attempt.OwnerProcessId))
            return LegacyAcceptanceHolderSettlement.IncompleteIdentityPidAbsentEvidence;

        return !(attempt.OwnerProcessId <= 0 && attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running) &&
            LegacyAcceptanceHolderSettlement.IsSettled(AcceptanceHolderBinding.For(attempt), attempt.OwnerProcessId,
                attempt.OwnerProcessStartedAt, attempt.OwnerExecutablePath, attempt.StartedAt,
                () => _classifyHolder(attempt), attempt.LastHeartbeatAt)
            ? "legacy-holder-absent-or-settled" : null;
    }

    private void RecordHolderHold(ConductorParallelAcceptanceAttempt attempt, AcceptanceHolderLeaseFault fault) =>
        RecordHolderHold(attempt, fault.Format());

    private void AppendTerminalAttemptEvent(ConductorParallelAcceptanceAttempt terminal)
    {
        if (_conductEventLogWriter is null) return;
        var line = AcceptanceAttemptTerminalEvent.Format(terminal);
        try
        {
            _conductEventLogWriter.Append(AcceptanceAttemptTerminalEvent.Kind, null, line);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            TryAppendAttemptLog(terminal.StderrPath, $"acceptance-attempt append failed: {ex.Message}{Environment.NewLine}");
        }
    }

    private void RecordHolderHold(ConductorParallelAcceptanceAttempt attempt, string reason)
    {
        if (_holderHolds.TryGetValue(attempt.AttemptId, out var previous) && previous == reason) return;
        _holderHolds[attempt.AttemptId] = reason;
        _conductEventLogWriter?.Append("acceptance-holder", null,
            $"ACCEPTANCE_HOLDER_HOLD attempt={attempt.AttemptId} slot=slot-{attempt.SlotIndex} " +
            $"holder={attempt.OwnerProcessId} holderStartedAt={attempt.OwnerProcessStartedAt:O} " +
            $"holderImage={attempt.OwnerExecutablePath} generation={_generationIdentity.ProcessId} reason={reason}");
    }

    internal void PrepareHolderDetach()
    {
        if (!_usesDurableHolderLease || !Directory.Exists(_rootDirectory)) return;
        foreach (var attempt in GetIndexedUnreconciledAttempts())
        {
            if (!IsCapacityReservingAttempt(attempt)) continue;
            if (attempt.HolderContractVersion != 1)
            {
                // Legacy metadata and the global census retain the fence across conductor exit.
                // There is no safe containment transfer/cancel proof to fabricate here.
                RecordHolderHold(attempt, "legacy-detach-capacity-fenced");
                continue;
            }
            var binding = AcceptanceHolderBinding.For(attempt);
            try
            {
                if (attempt.OwnerProcessStartedAt is { } started && attempt.OwnerExecutablePath is { } image)
                    HolderLease.ValidateRecordedHolder(binding, new(attempt.OwnerProcessId, started, image));
                if (HolderLease.Read(binding).Generation != _generationIdentity)
                {
                    // Another live conductor still owns this holder. Its durable lease already fences admission.
                    if (!HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(attempt.Kind))) continue;
                }
                if (HolderLease.Detach(binding, _generationIdentity)) continue;
                var unclaimedIdentity = attempt.OwnerProcessStartedAt is { } holderStarted && attempt.OwnerExecutablePath is { } holderImage
                    ? new SpawnProcessIdentity(attempt.OwnerProcessId, holderStarted, holderImage) : null;
                if (!HolderLease.Cancel(binding, _generationIdentity, "detach-not-provable", unclaimedIdentity))
                    throw new InvalidOperationException($"Acceptance detach/cancel settlement unproven: {attempt.AttemptId}.");
            }
            catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is { } fault)
            {
                RecordHolderHold(attempt, fault);
                continue;
            }
            using var writer = _tryAcquireAttemptWriterLease(Path.GetDirectoryName(attempt.MetadataPath)!, TimeSpan.Zero);
            if (writer is null)
                throw new InvalidOperationException($"Acceptance cancel terminal publication blocked: {attempt.AttemptId}.");
            lock (MetadataWriteGate)
            {
                var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
                var emitTerminalEvent = current.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running &&
                    !File.Exists(current.ResultPath);
                var terminal = current with
                {
                    Outcome = ConductorParallelAcceptanceAttemptOutcome.Cancelled,
                    CompletedAt = _utcNow(), Detail = "holder-tree-cancelled-before-detach"
                };
                WriteAttemptFile(terminal);
                if (emitTerminalEvent) AppendTerminalAttemptEvent(terminal);
                File.WriteAllText(current.ExitCodePath, "1");
            }
        }
    }
}
