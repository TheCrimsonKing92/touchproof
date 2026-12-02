using System.Globalization;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsHostCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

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
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                report.Gates,
                headroom = new Dictionary<string, object>
                {
                    [GateHostHeadroomReport.BusyCores] = JsonCapacity(report.Cpu),
                    [GateHostHeadroomReport.CommittedBytes] = JsonCapacity(report.Memory)
                },
                report.Binding,
                report.Skipped,
                report.Owners
            }, JsonOptions));
            return;
        }

        foreach (var gate in report.Gates)
            PrintGate(output, gate);
        PrintCapacity(output, GateHostHeadroomReport.BusyCores, report.Cpu);
        PrintCapacity(output, GateHostHeadroomReport.CommittedBytes, report.Memory);
        output.WriteLine($"binding={report.Binding}");
        output.WriteLine(FormattableString.Invariant($"skipped={report.Skipped}"));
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
        output.WriteLine(string.Join('\t', cells));
    }

    private static void PrintCapacity(TextWriter output, string resource, GateHostHeadroomReport.Prediction? prediction)
    {
        output.WriteLine(prediction is null
            ? $"resource={resource}\tstatus=unavailable"
            : FormattableString.Invariant($"resource={resource}\tstatus=available\tB={prediction.B:R}\tD={prediction.D:R}\tC={prediction.C:R}\tlimit={prediction.Limit:R}\tpredictedUsage={prediction.PredictedUsage:R}\theadroom={prediction.Headroom:R}"));
    }

    private static string Number(JsonElement number)
    {
        if (number.TryGetUInt64(out var unsigned)) return unsigned.ToString(CultureInfo.InvariantCulture);
        if (number.TryGetInt64(out var signed)) return signed.ToString(CultureInfo.InvariantCulture);
        var value = number.GetDouble();
        return double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : number.GetRawText();
    }

    private static string Cell(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
