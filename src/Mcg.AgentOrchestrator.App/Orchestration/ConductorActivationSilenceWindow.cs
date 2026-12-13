namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorActivationSilenceWindow(TimeSpan Window, TimeSpan Floor, TimeSpan P90, int SampleCount)
{
    internal const int TickHistoryLimit = 20;

    internal static ConductorActivationSilenceWindow Derive(IEnumerable<DateTimeOffset> tickTimes, TimeSpan floor)
    {
        var ticks = tickTimes.Order().TakeLast(TickHistoryLimit).ToArray();
        if (ticks.Length < 2) return AtFloor(floor);

        var spacings = new TimeSpan[ticks.Length - 1];
        for (var i = 0; i < spacings.Length; i++)
            spacings[i] = ticks[i + 1] - ticks[i];

        Array.Sort(spacings);
        var rank = (int)Math.Ceiling(0.9 * spacings.Length);
        var p90 = spacings[rank - 1];
        var doubled = TimeSpan.FromTicks(2 * p90.Ticks);
        return new(doubled > floor ? doubled : floor, floor, p90, spacings.Length);
    }

    internal static ConductorActivationSilenceWindow AtFloor(TimeSpan floor) => new(floor, floor, TimeSpan.Zero, 0);

    internal string Describe() => FormattableString.Invariant(
        $"sampleCount={SampleCount} p90Seconds={P90.TotalSeconds} floorSeconds={Floor.TotalSeconds} windowSeconds={Window.TotalSeconds}");
}
