using Mcg.AgentOrchestrator.App.Cli;
using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerEventFields;
using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerActivityNarrator;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerRelaunchDrainNarration
{
    internal static OwnerConsoleActivityItem NarrateItem(OwnerRestartWindow.Drain window,
        IReadOnlyList<OwnerConductEvent> ordered, Func<string?, string> name)
    {
        var drain = ordered[window.LatestIndex];
        var title = name(window.Scheduled.GoalId);
        var reason = Field(drain, "reason") is { Length: > 0 } value ? $" (reason: {value})" : "";
        var elapsed = ConsoleDurationFormat.Format(drain.Timestamp - window.Scheduled.Timestamp);
        var sentence = $"Restart waiting for {window.Workers} running {(window.Workers == 1 ? "worker" : "workers")} " +
            $"and {window.Gates} live {(window.Gates == 1 ? "gate" : "gates")}{reason}; elapsed {elapsed}: {title}";
        return Item(drain, title, ordered, sentence,
            "The conductor is waiting for running work to finish before restarting.",
            "The conductor will restart when the wait clears.") with { Evidence = [window.Scheduled, ..window.Samples] };
    }
}
