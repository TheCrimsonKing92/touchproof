namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneEffectiveParallelism
{
    // Fitted on the 41 lanes in lane-wall-replay-fixture-2026-12-14.json.
    // The actual/predicted wall ratio had a median of 1.001 and a p90 of 1.350.
    private const double Minimum = 2.9;
    private const double Maximum = 13;
    private const double PerUnit = 0.28;

    internal static double For(int nonRunAloneUnitCount) =>
        Math.Clamp(nonRunAloneUnitCount * PerUnit, Minimum, Maximum);
}
