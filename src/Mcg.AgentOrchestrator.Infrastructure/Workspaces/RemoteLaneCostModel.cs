using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

// A cost unit is one average CPU core during testing, excluding build and queue time.
internal sealed class RemoteLaneCostModel
{
    internal const double DefaultCost = 2.0;
    internal const double MinimumCost = 0.5;
    internal const double LightCostCeiling = 1.0;
    internal const double HeavyCostFloor = 1.5;
    private readonly Dictionary<(string Lane, string Executor), double[]> _samples;

    private RemoteLaneCostModel(Dictionary<(string Lane, string Executor), double[]> samples) => _samples = samples;

    internal static RemoteLaneCostModel Build(IEnumerable<RemoteExecutorHealthRecord> records) => new(records
        .Where(record => record.Outcome == RemoteLaneOutcomeCode.Accepted &&
            record.RemoteTestHostCpuSeconds is { } cpu && double.IsFinite(cpu) && cpu >= 0 &&
            record.Phases?.TestSeconds is { } wall && double.IsFinite(wall) && wall > 0)
        .Select(record => (record.Lane, record.ExecutorId,
            Ratio: record.RemoteTestHostCpuSeconds!.Value / record.Phases!.TestSeconds!.Value))
        .Where(sample => double.IsFinite(sample.Ratio))
        .GroupBy(sample => (sample.Lane, sample.ExecutorId))
        .ToDictionary(group => group.Key, group => group.Select(sample => sample.Ratio).Order().ToArray()));

    internal (double Cost, int Samples) Estimate(string? lane, string executorId)
    {
        if (lane is null || !_samples.TryGetValue((lane, executorId), out var values)) return (DefaultCost, 0);
        return (Math.Max(MinimumCost, Median(values)), values.Length);
    }

    internal static double Median(double[] sorted) => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] :
        sorted[sorted.Length / 2 - 1] / 2 + sorted[sorted.Length / 2] / 2;

    internal sealed class MemoryEstimates
    {
        private const int BytesPerMb = 1_048_576;
        private static readonly Regex BalancedLane = new(@"(^|\s)Balanced [0-9]+\z");

        private readonly Dictionary<(string Lane, string Executor), (double Mb, int Samples)> _lanes;
        private readonly Dictionary<string, (double Mb, int Samples)> _balancedExecutors;

        internal MemoryEstimates(IEnumerable<RemoteExecutorHealthRecord> records)
        {
            var samples = records.Where(record => !string.IsNullOrWhiteSpace(record.Lane) &&
                    !string.IsNullOrWhiteSpace(record.ExecutorId) &&
                    record.RemoteTestHostPeakWorkingSetBytes is { } bytes && double.IsFinite(bytes) && bytes > 0)
                .ToLookup(record => (record.Lane, record.ExecutorId),
                    record => record.RemoteTestHostPeakWorkingSetBytes!.Value);
            _lanes = samples.ToDictionary(group => group.Key, group => EstimateP90(group));
            _balancedExecutors = samples.Where(group => BalancedLane.IsMatch(group.Key.Lane))
                .GroupBy(group => group.Key.ExecutorId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => EstimateP90(group.SelectMany(lane => lane)), StringComparer.Ordinal);
        }

        internal (double Mb, int Samples) EstimateMemoryMb(string? lane, string executorId, int budgetMb)
        {
            if (lane is not null && _lanes.TryGetValue((lane, executorId), out var laneEstimate)) return laneEstimate;
            return _balancedExecutors.TryGetValue(executorId, out var executorEstimate) ? executorEstimate : (budgetMb, 0);
        }

        private static (double Mb, int Samples) EstimateP90(IEnumerable<double> bytes)
        {
            var sorted = bytes.Order().ToArray();
            var peak = sorted[(int)Math.Ceiling(0.9 * sorted.Length) - 1];
            return (Math.Max(1, Math.Ceiling(peak / BytesPerMb)), sorted.Length);
        }
    }
}
