using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateHostHeadroomReport
{
    internal const string BusyCores = "busyCores";
    internal const string CommittedBytes = "committedBytes";
    internal const string SpawnLatency = "spawnLatency";

    internal sealed record Resource(JsonElement Peak, JsonElement P95);
    internal sealed record Gate(string AttemptId, string Outcome, int SampleCount, double? LaunchesPerSecond,
        IReadOnlyDictionary<string, Resource> Resources)
    {
        [JsonIgnore]
        public DateTimeOffset? ObservedAt { get; init; }
    }
    internal sealed record Prediction(double B, double D, double C, double Limit, double PredictedUsage, double Headroom);
    internal sealed record Result(IReadOnlyList<Gate> Gates, Prediction? Cpu, Prediction? Memory,
        GateHostSpawnLatencyPrediction? SpawnLatency, string Binding, int Skipped)
    {
        internal IReadOnlyList<GateHostOwnerWindow> Owners { get; init; } = [];
    }

    internal static Result Read(string storePath, int last, int processorCount)
    {
        var report = ReadHeadroom(storePath, last, processorCount);
        try
        {
            var samples = HostAttributionStore.Read(HostAttributionStore.Beside(storePath));
            return report with { Owners = GateHostOwnerSplit.Build(report.Gates, samples) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return report with { Owners = GateHostOwnerSplit.Build(report.Gates, []) };
        }
    }

    private static Result ReadHeadroom(string storePath, int last, int processorCount)
    {
        FileStream stream;
        try
        {
            // Open directly so missing paths can be distinguished from permission and other I/O errors.
            stream = new FileStream(storePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return Parse([], last, processorCount);
        }
        catch (DirectoryNotFoundException)
        {
            return Parse([], last, processorCount);
        }

        using (stream)
        using (var reader = new StreamReader(stream))
            return Parse(ReadLines(reader), last, processorCount);
    }

    private static IEnumerable<string> ReadLines(StreamReader reader)
    {
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    internal static Result Parse(IEnumerable<string> lines, int last, int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(last);
        var recent = new Queue<Gate>();
        var skipped = 0;
        foreach (var line in lines)
        {
            if (!TryReadLine(line, out var gate))
            {
                skipped++;
                continue;
            }

            if (gate is null) continue;
            if (recent.Count == last) recent.Dequeue();
            recent.Enqueue(gate);
        }

        var gates = recent.Reverse().ToArray();
        var commitLimit = 0d;
        foreach (var gate in gates)
            if (TryPeak(gate, "commitLimitBytes", out var peak))
                commitLimit = Math.Max(commitLimit, peak);

        Prediction? cpu = null;
        Prediction? memory = null;
        foreach (var gate in gates)
        {
            if (gate.SampleCount > 0 && TryPeak(gate, "busyMillicores", out var busy) &&
                TryPeak(gate, "userTimeTicks", out var user) && TryPeak(gate, "kernelTimeTicks", out var kernel))
            {
                var jobSeconds = (user + kernel) / TimeSpan.TicksPerSecond;
                var demand = jobSeconds / (gate.SampleCount * 5d);
                cpu = SelectWorst(cpu, busy / 1000, demand, processorCount);
            }

            if (TryPeak(gate, CommittedBytes, out var committed) && TryPeak(gate, "peakJobBytes", out var jobBytes))
                memory = SelectWorst(memory, committed, jobBytes, commitLimit);
        }

        var binding = cpu is null
            ? (memory is null ? "none" : CommittedBytes)
            : (memory is null || cpu.Headroom / cpu.Limit <= memory.Headroom / memory.Limit ? BusyCores : CommittedBytes);
        var capacityBinding = binding == BusyCores ? cpu : memory;
        var spawnLatency = GateHostSpawnLatencyPrediction.From(gates);
        if (spawnLatency is { LimitMs: > 0 } && (capacityBinding is null ||
            spawnLatency.HeadroomMs / spawnLatency.LimitMs < capacityBinding.Headroom / capacityBinding.Limit))
            binding = SpawnLatency;

        return new(gates, cpu, memory, spawnLatency, binding, skipped);
    }

    private static bool TryReadLine(string line, out Gate? gate)
    {
        gate = null;
        try
        {
            var utf8 = Encoding.UTF8.GetBytes(line);
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isKind = reader.ValueTextEquals("kind"u8);
                if (!reader.Read()) return false;
                if (!isKind)
                {
                    reader.Skip();
                    continue;
                }

                if (reader.TokenType != JsonTokenType.String) return false;
                if (reader.ValueTextEquals("sample"u8)) return true;
                if (!reader.ValueTextEquals("summary"u8)) return false;

                using var summary = JsonDocument.Parse(utf8);
                gate = ReadSummary(summary.RootElement);
                return gate is not null;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // A JSON string can have an escape that cannot be decoded as Unicode.
            return false;
        }

        return false;
    }

    private static Gate? ReadSummary(JsonElement summary)
    {
        if (!summary.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != 1 ||
            !summary.TryGetProperty("gateAttemptId", out var attempt) || attempt.ValueKind != JsonValueKind.String ||
            !summary.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String ||
            !summary.TryGetProperty("sampleCount", out var sampleCount) || sampleCount.ValueKind != JsonValueKind.Number ||
            !sampleCount.TryGetInt32(out var count) ||
            !summary.TryGetProperty("launchesPerSecond", out var launchRate) ||
            !summary.TryGetProperty("resources", out var resources) || resources.ValueKind != JsonValueKind.Object)
            return null;

        double? rate = null;
        if (launchRate.ValueKind != JsonValueKind.Null)
        {
            if (launchRate.ValueKind != JsonValueKind.Number || !launchRate.TryGetDouble(out var value) ||
                !double.IsFinite(value)) return null;
            rate = value;
        }

        var values = new SortedDictionary<string, Resource>(StringComparer.Ordinal);
        // The cloned resource object keeps all of its numeric elements alive after the summary is disposed.
        foreach (var resource in resources.Clone().EnumerateObject())
        {
            if (resource.Value.ValueKind != JsonValueKind.Object ||
                !resource.Value.TryGetProperty("peak", out var peak) || peak.ValueKind != JsonValueKind.Number ||
                !resource.Value.TryGetProperty("p95", out var p95) || p95.ValueKind != JsonValueKind.Number)
                return null;
            values[resource.Name] = new(peak, p95);
        }

        var observedAt = summary.TryGetProperty("observedAt", out var observed) &&
            observed.ValueKind == JsonValueKind.String && observed.TryGetDateTimeOffset(out var time)
            ? time : (DateTimeOffset?)null;
        return new(attempt.GetString()!, outcome.GetString()!, count, rate, values) { ObservedAt = observedAt };
    }

    internal static double? KernelCoreSeconds(Gate gate) =>
        TryPeak(gate, "kernelTimeTicks", out var ticks) ? ticks / TimeSpan.TicksPerSecond : null;

    internal static bool TryPeak(Gate gate, string name, out double peak)
    {
        peak = 0;
        return gate.Resources.TryGetValue(name, out var value) && value.Peak.TryGetDouble(out peak) &&
            double.IsFinite(peak) && peak >= 0;
    }

    private static Prediction? SelectWorst(Prediction? current, double hostPeak, double demand, double capacity)
    {
        var limit = 0.8 * capacity;
        if (limit <= 0) return current;
        var baseline = Math.Max(0, hostPeak - demand);
        var predictedUsage = baseline + 2 * demand;
        // Preserve the first observation on a tie because gates are ordered newest first.
        if (!double.IsFinite(predictedUsage) || (current is not null && predictedUsage <= current.PredictedUsage))
            return current;

        return new(baseline, demand, capacity, limit, predictedUsage, limit - predictedUsage);
    }
}
