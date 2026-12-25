using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.ReadModels;

internal sealed record ExperimentGateHostSummary(string Kind, int Version, string GateAttemptId,
    double? LaunchesPerSecond, Dictionary<string, ExperimentGateHostSummary.Resource?>? Resources)
{
    internal sealed record Resource(ulong? Peak, ulong? P95);

    internal double? Measurement(ExperimentHostPrecondition condition)
    {
        if (condition.Metric == "launches-per-second")
            return LaunchesPerSecond is { } rate && double.IsFinite(rate) ? rate : null;

        var busy = condition.Metric == "busy-cores";
        var resource = Resources?.GetValueOrDefault(busy ? "busyMillicores" : "activeProcesses");
        var value = condition.Statistic == "peak" ? resource?.Peak : resource?.P95;
        return value / (busy ? 1000d : 1d);
    }
}

internal static class ExperimentHostPreconditionReading
{
    // Defer the mixed sample/summary ledger scan until a keep actually needs host evidence.
    internal static IEnumerable<ExperimentGateHostSummary> ReadSummaries(string path)
    {
        foreach (var line in SharedJsonlFile.ReadLines(path))
        {
            if (!line.Contains("\"summary\"", StringComparison.Ordinal)) continue;
            ExperimentGateHostSummary? row;
            try { row = JsonSerializer.Deserialize<ExperimentGateHostSummary>(line, JsonSerializerOptions.Web); }
            catch (JsonException) { continue; }
            if (row is { Kind: "summary", Version: 1 } && !string.IsNullOrWhiteSpace(row.GateAttemptId))
                yield return row;
        }
    }

    internal static string? Unmet(ExperimentRecord record, IReadOnlyList<ExperimentHostPrecondition> conditions,
        ExperimentHostLedgers ledgers, DateTimeOffset since, DateTimeOffset until)
    {
        var summaries = new Dictionary<string, ExperimentGateHostSummary>(StringComparer.Ordinal);
        foreach (var row in ledgers.HostSummaries ?? []) summaries[row.GateAttemptId] = row;

        var baseline = record.Spec.Baseline;
        foreach (var condition in conditions)
        {
            var gates = baseline.Kind switch
            {
                ExperimentBaselineKind.AlternatingGates =>
                    ExperimentAlternatingGateReading.SelectedGates(record.Id, ledgers, since, until, condition.Arm),
                ExperimentBaselineKind.BeforeAfterWindow when condition.Arm == "before" =>
                    ledgers.CompletedGates(baseline.Since!.Value, since, baseline.MinGateSeconds),
                ExperimentBaselineKind.BeforeAfterWindow when condition.Arm == "after" =>
                    ledgers.CompletedGates(since, until, baseline.MinGateSeconds),
                _ => throw new InvalidDataException("Invalid host precondition baseline or arm.")
            };
            var values = gates
                .Select(gate => gate.GateAttemptId).Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.Ordinal)
                .Select(key => summaries.GetValueOrDefault(key)?.Measurement(condition))
                .OfType<double>().Order().ToArray();
            double? median = values.Length == 0 ? null : ExperimentAlternatingGateReading.Median(values);
            if (values.Length >= 3 && (condition.Op switch
                {
                    "<" => median < condition.Threshold,
                    "<=" => median <= condition.Threshold,
                    ">" => median > condition.Threshold,
                    ">=" => median >= condition.Threshold,
                    _ => throw new InvalidDataException("Invalid host precondition operator.")
                })) continue;

            var count = values.Length < 3 ? " (insufficient data, need 3)" : "";
            var statistic = condition.Metric == "launches-per-second" ? "" : $" {condition.Statistic}";
            var observed = median?.ToString(CultureInfo.InvariantCulture) ?? "unavailable";
            var required = FormattableString.Invariant($"{condition.Op} {condition.Threshold}");
            return $"{condition.Metric}{statistic} arm={condition.Arm} median={observed} over {values.Length} gates{count}, required {required}";
        }
        return null;
    }
}
