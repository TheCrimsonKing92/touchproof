namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GateHostSpawnLatencyPrediction(double SoloMs, double WorstMs, double LimitMs,
    double HeadroomMs, double? SoloLaunchesPerSecond, double? PairedLaunchesPerSecond)
{
    private const double SlowdownFactor = 1.5;

    internal static GateHostSpawnLatencyPrediction? From(IReadOnlyList<GateHostHeadroomReport.Gate> gates)
    {
        var timingCount = 0;
        var soloTicks = double.PositiveInfinity;
        var worstTicks = 0d;
        foreach (var gate in gates)
        {
            if (!GateHostHeadroomReport.TryPeak(gate, "createP95Ticks", out var peak)) continue;

            timingCount++;
            soloTicks = Math.Min(soloTicks, peak);
            worstTicks = Math.Max(worstTicks, peak);
        }

        if (timingCount < 2) return null;

        var soloMs = soloTicks / TimeSpan.TicksPerMillisecond;
        var worstMs = worstTicks / TimeSpan.TicksPerMillisecond;
        var limitMs = SlowdownFactor * soloMs;
        var soloLaunchesPerSecond = gates.Max(gate => gate.LaunchesPerSecond);
        return new(soloMs, worstMs, limitMs, limitMs - worstMs, soloLaunchesPerSecond, 2 * soloLaunchesPerSecond);
    }
}
