using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PriorFailureOrderReplay
{
    internal sealed record Lane(string Name, GateLoadSample WallMilliseconds, GateLoadSample CpuMilliseconds);
    internal sealed record LaneExclusion(string Lane, string Reason);
    internal sealed record Cost(double WallMs, double? CpuMs);
    internal sealed record Result(
        string[] RecordedOrder, string[] PriorFirstOrder, Cost? Recorded, Cost? PriorFirst,
        LaneExclusion[] LaneExclusions, string? SkipReason)
    {
        public double? WallDeltaMs => PriorFirst?.WallMs - Recorded?.WallMs;
        public double? CpuDeltaMs => PriorFirst?.CpuMs - Recorded?.CpuMs;
        public double? WallChangePercent => Recorded is not null && PriorFirst is not null
            ? PercentChange(Recorded.WallMs, PriorFirst.WallMs) : null;
    }

    internal static Check[] RecordedChecks(IReadOnlyList<string> names) =>
        // Rank encodes the observed local order. Receipt durations are simulation inputs.
        names.Select((name, index) => new Check
        {
            Name = name,
            SelectedCosts = new(new Dictionary<string, double> { ["recorded-rank"] = names.Count - index })
        }).ToArray();

    internal static string[] PriorFailureOrder(IReadOnlyList<string> recorded, IReadOnlyCollection<string> prior) =>
        LocalAdmissionOrder.Order(RecordedChecks(recorded), remoteEligibleKeys: null, prior)
            .Select(shard => shard.Check.Name).ToArray();

    internal static Result Replay(IReadOnlyList<Lane> recordedOrder, int slotCount,
        IReadOnlyCollection<string> priorFailureLanes, IReadOnlyCollection<string>? failingLanes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        var names = recordedOrder.Select(lane => lane.Name).ToArray();
        var exclusions = recordedOrder.SelectMany(lane => new[]
        {
            SampleExclusion(lane.Name, "wall", lane.WallMilliseconds),
            SampleExclusion(lane.Name, "cpu", lane.CpuMilliseconds)
        }.OfType<LaneExclusion>()).ToArray();
        if (exclusions.Length > 0)
            return new(names, [], null, null, exclusions, "incomplete-lane-samples");

        var lanes = recordedOrder.ToDictionary(lane => lane.Name, lane => lane, StringComparer.Ordinal);
        if (failingLanes is not null && (failingLanes.Count == 0 || failingLanes.Any(name => !lanes.ContainsKey(name))))
            return new(names, [], null, null, [], "failing-check-outside-lane-batch");

        var priorFirstOrder = PriorFailureOrder(names, priorFailureLanes);
        var failures = failingLanes?.ToHashSet(StringComparer.Ordinal);
        var recorded = Simulate(recordedOrder, slotCount, failures);
        var priorFirst = Simulate(priorFirstOrder.Select(name => lanes[name]).ToArray(), slotCount, failures);
        if (!IsFinite(recorded) || !IsFinite(priorFirst))
            return new(names, priorFirstOrder, null, null, [], "cost-overflow");
        return new(names, priorFirstOrder, recorded, priorFirst, [], null);
    }

    internal static double? PercentChange(double recorded, double priorFirst)
    {
        if (recorded <= 0) return null;
        var percent = 100 * ((priorFirst - recorded) / recorded);
        return double.IsFinite(percent) ? percent : null;
    }

    private static LaneExclusion? SampleExclusion(string lane, string kind, GateLoadSample sample)
    {
        if (!sample.IsAvailable)
            return new(lane, $"{kind}-unavailable:{sample.UnavailableReason}");
        return sample.Value is double value && value >= 0 && double.IsFinite(value)
            ? null : new(lane, $"{kind}-invalid-sample");
    }

    private static bool IsFinite(Cost cost) =>
        double.IsFinite(cost.WallMs) && (cost.CpuMs is null || double.IsFinite(cost.CpuMs.Value));

    private static Cost Simulate(IReadOnlyList<Lane> order, int slotCount, HashSet<string>? failures)
    {
        var active = new PriorityQueue<(Lane Lane, double Start), double>();
        var next = 0;
        var now = 0d;
        var completedCpu = 0d;
        while (next < order.Count || active.Count > 0)
        {
            while (next < order.Count && active.Count < slotCount)
            {
                var lane = order[next++];
                active.Enqueue((lane, now), now + lane.WallMilliseconds.Value!.Value);
            }

            active.TryPeek(out _, out now);
            var reachedFailure = false;
            while (active.TryPeek(out var running, out var completion) && completion == now)
            {
                active.Dequeue();
                if (failures is null) continue;
                completedCpu += running.Lane.CpuMilliseconds.Value!.Value;
                reachedFailure |= failures.Contains(running.Lane.Name);
            }

            // All completions at this time count before considering a new admission.
            if (reachedFailure)
            {
                var partialCpu = active.UnorderedItems.Sum(item =>
                    item.Element.Lane.CpuMilliseconds.Value!.Value *
                    Math.Clamp((now - item.Element.Start) / item.Element.Lane.WallMilliseconds.Value!.Value, 0, 1));
                return new(now, completedCpu + partialCpu);
            }
        }
        return new(now, null);
    }
}
