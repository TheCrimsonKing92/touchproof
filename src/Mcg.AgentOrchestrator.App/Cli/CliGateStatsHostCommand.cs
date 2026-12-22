using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsHostCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly (string Ticks, string Milliseconds)[] LatencyResources =
    [
        ("createP50Ticks", "createP50Ms"),
        ("createP95Ticks", "createP95Ms"),
        ("waitP95Ticks", "waitP95Ms")
    ];

    internal static void Execute(IReadOnlyList<string> args, string storePath, TextWriter output) =>
        Execute(args, storePath, output, Environment.ProcessorCount);

    internal static void Execute(IReadOnlyList<string> args, string storePath, TextWriter output, int processorCount)
    {
        int? last = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--last" when last is null && ++i < args.Count &&
                    int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0:
                    last = count;
                    break;
                default:
                    throw new ArgumentException(CliCommandHelp.GateStatsUsage);
            }
        }

        var report = GateHostHeadroomReport.Read(storePath, last ?? 10, processorCount);
        var totalWideCpuReadWindowCount = GateHostHeadroomReport.TotalWideCpuReadWindowCount(report.Gates);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                gates = report.Gates.Select(JsonGate),
                headroom = new Dictionary<string, object>
                {
                    [GateHostHeadroomReport.BusyCores] = JsonCapacity(report.Cpu),
                    [GateHostHeadroomReport.CommittedBytes] = JsonCapacity(report.Memory),
                    [GateHostHeadroomReport.SpawnLatency] = JsonSpawnLatency(report.SpawnLatency)
                },
                report.Binding,
                report.Skipped,
                report.RejectedCpuDemands,
                report.RejectedBusyPeaks,
                report.Owners,
                totalWideCpuReadWindowCount
            }, JsonOptions));
            return;
        }

        foreach (var gate in report.Gates)
            PrintGate(output, gate);
        PrintCapacity(output, GateHostHeadroomReport.BusyCores, report.Cpu);
        PrintCapacity(output, GateHostHeadroomReport.CommittedBytes, report.Memory);
        PrintSpawnLatency(output, report.SpawnLatency);
        output.WriteLine($"binding={report.Binding}");
        output.WriteLine(FormattableString.Invariant($"skipped={report.Skipped}"));
        output.WriteLine($"total-wide-cpu-read-window-count={totalWideCpuReadWindowCount?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}");
        foreach (var rejection in report.RejectedCpuDemands)
            output.WriteLine(FormattableString.Invariant($"rejectedCpuDemand\tattemptId={Cell(rejection.AttemptId)}\tattemptKey={Cell(rejection.AttemptKey)}\tdemand={rejection.Demand:R}\tC={processorCount}"));
        foreach (var rejection in report.RejectedBusyPeaks)
            output.WriteLine(FormattableString.Invariant($"rejectedBusyPeak\tattemptId={Cell(rejection.AttemptId)}\tattemptKey={Cell(rejection.AttemptKey ?? "-")}\tbusyCores={rejection.BusyCores:R}\tC={processorCount}\treason={Cell(rejection.Reason)}"));
        foreach (var window in report.Owners)
            PrintOwnerWindow(output, window);
    }

    private static void PrintOwnerWindow(TextWriter output, GateHostOwnerWindow window)
    {
        var prefix = $"window={Cell(window.Id)}\tkind={Cell(window.Kind)}";
        if (window.ConductorPid is { } pid)
            prefix += FormattableString.Invariant($"\tconductorPid={pid}");
        var split = window.Split;
        output.WriteLine($"{prefix}\townerSplit={split.Status}");
        if (split.Owners is null || split.Largest is null)
            return;

        foreach (var (owner, resources) in split.Owners)
            foreach (var (resource, cell) in resources)
            {
                var stats = cell.Peak.HasValue && cell.P95.HasValue
                    ? $"\tpeak={Number(JsonSerializer.SerializeToElement(cell.Peak.Value))}\tp95={Number(JsonSerializer.SerializeToElement(cell.P95.Value))}"
                    : "";
                output.WriteLine($"{prefix}\towner={Cell(owner)}\tresource={Cell(resource)}\tstatus={cell.Status}{stats}\tsource={Cell(cell.Source)}");
            }
        foreach (var (resource, owner) in split.Largest)
            output.WriteLine($"{prefix}\tresource={Cell(resource)}\tlargest={Cell(owner ?? "unavailable")}");
    }

    private static object JsonCapacity(GateHostHeadroomReport.Prediction? prediction) => prediction is null
        ? new { status = "unavailable" }
        : new Dictionary<string, object>
        {
            ["status"] = "available",
            ["B"] = prediction.B,
            ["D"] = prediction.D,
            ["C"] = prediction.C,
            ["limit"] = prediction.Limit,
            ["predictedUsage"] = prediction.PredictedUsage,
            ["headroom"] = prediction.Headroom
        };

    private static object JsonSpawnLatency(GateHostSpawnLatencyPrediction? prediction) => prediction is null
        ? new { status = "unavailable" }
        : new Dictionary<string, object?>
        {
            ["status"] = "available",
            ["soloMs"] = prediction.SoloMs,
            ["worstMs"] = prediction.WorstMs,
            ["limitMs"] = prediction.LimitMs,
            ["headroomMs"] = prediction.HeadroomMs,
            ["soloLaunchesPerSecond"] = prediction.SoloLaunchesPerSecond,
            ["pairedLaunchesPerSecond"] = prediction.PairedLaunchesPerSecond
        };

    private static void PrintGate(TextWriter output, GateHostHeadroomReport.Gate gate)
    {
        var cells = new List<string>
        {
            $"attemptId={Cell(gate.AttemptId)}",
            $"outcome={Cell(gate.Outcome)}",
            FormattableString.Invariant($"sampleCount={gate.SampleCount}"),
            $"launchesPerSecond={gate.LaunchesPerSecond?.ToString("R", CultureInfo.InvariantCulture) ?? "-"}"
        };
        foreach (var (name, resource) in gate.Resources)
        {
            cells.Add($"{Cell(name)}.peak={Number(resource.Peak)}");
            cells.Add($"{Cell(name)}.p95={Number(resource.P95)}");
        }
        foreach (var (name, peak, p95) in LatencyMilliseconds(gate))
        {
            cells.Add(FormattableString.Invariant($"{name}.peak={peak:R}"));
            cells.Add(FormattableString.Invariant($"{name}.p95={p95:R}"));
        }
        var kernelCoreSeconds = GateHostHeadroomReport.KernelCoreSeconds(gate);
        cells.Add($"kernelCoreSeconds={kernelCoreSeconds?.ToString("R", CultureInfo.InvariantCulture) ?? "-"}");
        cells.Add($"wide-cpu-read-window-count={gate.WideCpuReadWindowCount?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}");
        output.WriteLine(string.Join('\t', cells));
    }

    private static Dictionary<string, object?> JsonGate(GateHostHeadroomReport.Gate gate)
    {
        var result = new Dictionary<string, object?>
        {
            ["attemptId"] = gate.AttemptId,
            ["outcome"] = gate.Outcome,
            ["sampleCount"] = gate.SampleCount,
            ["launchesPerSecond"] = gate.LaunchesPerSecond,
            ["resources"] = gate.Resources,
            ["kernelCoreSeconds"] = GateHostHeadroomReport.KernelCoreSeconds(gate)
        };
        foreach (var (name, peak, p95) in LatencyMilliseconds(gate))
            result.Add(name, new { peak, p95 });
        result.Add("wideCpuReadWindowCount", gate.WideCpuReadWindowCount);
        return result;
    }

    private static IEnumerable<(string Name, double Peak, double P95)> LatencyMilliseconds(GateHostHeadroomReport.Gate gate)
    {
        foreach (var (ticks, milliseconds) in LatencyResources)
        {
            if (gate.Resources.TryGetValue(ticks, out var resource) &&
                resource.Peak.TryGetDouble(out var peak) && double.IsFinite(peak) &&
                resource.P95.TryGetDouble(out var p95) && double.IsFinite(p95))
                yield return (milliseconds, peak / TimeSpan.TicksPerMillisecond, p95 / TimeSpan.TicksPerMillisecond);
        }
    }

    private static void PrintCapacity(TextWriter output, string resource, GateHostHeadroomReport.Prediction? prediction)
    {
        output.WriteLine(prediction is null
            ? $"resource={resource}\tstatus=unavailable"
            : FormattableString.Invariant($"resource={resource}\tstatus=available\tB={prediction.B:R}\tD={prediction.D:R}\tC={prediction.C:R}\tlimit={prediction.Limit:R}\tpredictedUsage={prediction.PredictedUsage:R}\theadroom={prediction.Headroom:R}"));
    }

    private static void PrintSpawnLatency(TextWriter output, GateHostSpawnLatencyPrediction? prediction)
    {
        const string resource = GateHostHeadroomReport.SpawnLatency;
        if (prediction is null)
        {
            output.WriteLine($"resource={resource}\tstatus=unavailable");
            return;
        }

        var soloRate = prediction.SoloLaunchesPerSecond?.ToString("R", CultureInfo.InvariantCulture) ?? "-";
        var pairedRate = prediction.PairedLaunchesPerSecond?.ToString("R", CultureInfo.InvariantCulture) ?? "-";
        var latency = FormattableString.Invariant($"soloMs={prediction.SoloMs:R}\tworstMs={prediction.WorstMs:R}\tlimitMs={prediction.LimitMs:R}\theadroomMs={prediction.HeadroomMs:R}");
        output.WriteLine($"resource={resource}\tstatus=available\t{latency}\tsoloLaunchesPerSecond={soloRate}\tpairedLaunchesPerSecond={pairedRate}");
    }

    private static string Number(JsonElement number)
    {
        if (number.TryGetUInt64(out var unsigned)) return unsigned.ToString(CultureInfo.InvariantCulture);
        if (number.TryGetInt64(out var signed)) return signed.ToString(CultureInfo.InvariantCulture);
        var value = number.GetDouble();
        return double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : number.GetRawText();
    }

    private static string Cell(string value) => OneLineText.Flatten(value);
}
