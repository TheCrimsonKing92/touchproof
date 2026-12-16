using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Bounds diagnostic text for the conductor's compact record formats.</summary>
internal static class ConductorDiagnosticText
{
    internal static string Sanitize(string value)
    {
        var s = value.Replace(' ', '_').Replace('\t', '_').Replace('\n', '_').Replace('\r', '_');
        return s.Length > 40 ? s[..40] : s;
    }

    internal static string SanitizeReason(string value)
    {
        const int maxReasonLength = 512;
        var sanitized = value.Replace(' ', '_').Replace('\t', '_').Replace('\n', '_').Replace('\r', '_');
        return sanitized.Length > maxReasonLength ? sanitized[..maxReasonLength] : sanitized;
    }

    internal static string BoundSingleLine(string value) =>
        OneLineText.Flatten(value, new(CollapseCrLf: false, ReplaceTab: true, ReplaceNel: false, MaxLength: 512));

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
