using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Bounds diagnostic text for the conductor's compact record formats.</summary>
internal static class ConductorDiagnosticText
{
    internal static string Sanitize(string value)
    {
        var s = SanitizeField(value);
        return s.Length > 40 ? s[..40] : s;
    }

    internal static string SanitizeReason(string value)
    {
        const int maxReasonLength = 512;
        var sanitized = SanitizeField(value);
        return sanitized.Length > maxReasonLength ? sanitized[..maxReasonLength] : sanitized;
    }

    internal static string BoundSingleLine(string value) =>
        OneLineText.Flatten(value, new(CollapseCrLf: false, ReplaceTab: true, ReplaceNel: false, MaxLength: 512));

    internal static string SanitizeField(string value) =>
        OneLineText.Flatten(value, new(CollapseCrLf: false, ReplaceTab: true, ReplaceNel: false)).Replace(' ', '_');

    internal static (string EventLine, string ConsoleLine) FormatHandoff(
        int tick, ConductorLoopHandoffResult handoff, string? goalId)
    {
        if (handoff.Started)
        {
            var goal = goalId is null ? string.Empty : $" goal={goalId}";
            return ($"LOOP_HANDOFF tick={tick}{goal} pid={handoff.ProcessId} stdout={SanitizeField(handoff.StdoutPath ?? "")} stderr={SanitizeField(handoff.StderrPath ?? "")} verification={SanitizeField(handoff.VerificationOutcome ?? "unknown")}",
                $"[conduct --loop] Handoff started successor pid={handoff.ProcessId} log={handoff.StdoutPath}");
        }

        if (handoff.Failed)
        {
            return ($"LOOP_HANDOFF_FAILED tick={tick} reason={SanitizeField(handoff.Reason ?? "unknown")} stdout={SanitizeField(handoff.StdoutPath ?? "")} stderr={SanitizeField(handoff.StderrPath ?? "")} verification={SanitizeField(handoff.VerificationOutcome ?? "unknown")}",
                $"[conduct --loop] Handoff failed: {handoff.Reason ?? "unknown"}");
        }

        return ($"LOOP_HANDOFF_SKIPPED tick={tick} reason={SanitizeReason(handoff.Reason ?? "not-started")}",
            $"[conduct --loop] Handoff skipped: {handoff.Reason ?? "not-started"}");
    }

    internal static string FormatBuildLockBlocked(BuildLockAttribution attribution)
    {
        var holders = attribution.Holders.Count == 0
            ? "unknown"
            : string.Join(", ", attribution.Holders.Select(holder =>
                $"pid {holder.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} {holder.ProcessName ?? "unknown"}"));
        return $"path={attribution.Path}; holders: {holders}";
    }

    internal static string FormatContinuableRelaunchFailure(
        int tick, string goalId, ConductorSelfRelaunchResult result, Func<string, string> sanitize) =>
        string.Equals(result.FailedPhase, "handoff", StringComparison.Ordinal)
            ? $"LOOP_HANDOFF_FAILED tick={tick} goal={goalId} phase=handoff rolledBack=true continuing=true reason={sanitize(result.Reason ?? "unknown")}"
            : FormatRelaunchRollback(tick, goalId, result.FailedPhase ?? "build", result.Reason ?? "unknown", sanitize);

    internal static string FormatRelaunchRollback(
        int tick, string goalId, string phase, string reason, Func<string, string> sanitize) =>
        $"LOOP_RELAUNCH_ROLLBACK tick={tick} goal={goalId} phase={sanitize(phase)} " +
        $"rolledBack=true continuing=true reason={sanitize(reason)}";

    internal static string FormatSlotsBusy(DotnetBuildLeaseAcquisition.SlotsBusy slotsBusy)
    {
        var slots = string.Join(
            ",",
            slotsBusy.BusySlots.Select(slot =>
                $"slot-{slot.SlotIndex}:pid-{slot.OwnerProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}"));
        return $"wanted-by={slotsBusy.WantedBy}; busy={slots}";
    }
}
