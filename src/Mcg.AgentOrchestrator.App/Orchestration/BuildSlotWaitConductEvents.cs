using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BuildSlotWaitConductEvents
{
    internal const string EventKind = "build-slot-wait";
    private static readonly JsonNamingPolicy Names = JsonNamingPolicy.KebabCaseLower;

    internal static string Name<T>(T value) where T : struct, Enum => Names.ConvertName(value.ToString());

    internal static BuildSlotWaitObservation? CreateObservation(ConductEventLogWriter? writer, string? goalId,
        BuildSlotRequesterKind kind, string key, CancellationToken deadline = default, CancellationToken callerCancellation = default) =>
        writer is null ? null : new(kind, key, record => Append(writer, goalId, record), deadline, callerCancellation);

    private static void Append(ConductEventLogWriter writer, string? goalId, BuildSlotWaitRecord record)
    {
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"kind={Name(record.Kind)} waitMs={record.WaitMs} outcome={Name(record.Outcome)} busyAtRequest={record.BusyAtRequest} slotCount={record.SlotCount}");
        if (!writer.AppendRequired(EventKind, goalId, detail, record.TerminalUtc, $"{EventKind}:{record.Key}:{Guid.NewGuid():N}"))
            Console.Error.WriteLine($"BUILD_SLOT_WAIT_EVENT_APPEND_UNCONFIRMED kind={Name(record.Kind)} key={record.Key}");
    }
}
