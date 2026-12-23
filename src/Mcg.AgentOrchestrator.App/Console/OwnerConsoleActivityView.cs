namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal readonly record struct OwnerConsoleActivityView(bool AllEvents)
{
    internal OwnerConsoleActivityView Toggled => new(!AllEvents);
    internal string Label => AllEvents ? "all events" : "outcomes";
    internal string Notice => $"ACTIVITY shows {Label}. Type :outcomes to switch to {Toggled.Label}.";

    internal static bool IsRoutine(OwnerConsoleActivityItem item)
    {
        if (item.Evidence is not [var source, ..]) return false;
        return source.EventKind switch
        {
            // The same transition can also supply evidence for a separate hold-resolution row.
            "goal-lifecycle" => OwnerEventFields.Head(source) is "TaskDispatched" or "TaskCompleted" &&
                !item.Phrase.StartsWith("Moving again: ", StringComparison.Ordinal),
            "provider-hold-placed" or "provider-hold-probe" or "provider-hold-restored" or
                "provider-hold-overdue" or "provider-hold-check" => OwnerProviderHoldNarration.SignInProvider(source) is null,
            _ => false
        };
    }
}
