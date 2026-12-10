namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Retains the restart evidence before the bounded Activity buffer's oldest event.
internal sealed class OwnerRestartHistory(IReadOnlyList<OwnerConductEvent>? initial = null)
{
    internal IReadOnlyList<OwnerConductEvent> Context { get; private set; } = initial ?? [];

    internal void Append(List<OwnerConductEvent> recent, OwnerConductEvent item) =>
        OwnerConsoleStartupActivity.Append(recent, item, OwnerConsoleStartupActivity.MaxRawEvents, Remember);

    private void Remember(OwnerConductEvent item)
    {
        if (!OwnerRestartWindow.IsRelevant(item)) return;
        Context = OwnerRestartWindow.Read(Context.Append(item).Distinct().OrderBy(value => value.Timestamp).ToArray())
            .RetainedEvents;
    }
}
