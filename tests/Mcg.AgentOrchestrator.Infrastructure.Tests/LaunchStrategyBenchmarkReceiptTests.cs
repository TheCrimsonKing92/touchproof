using System.Text.Json.Nodes;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class LaunchStrategyBenchmarkReceiptTests
{
    private static readonly string[] Strategies =
        ["current-lock", "shared-parent-helper", "per-worker-parent-helper", "creator-processes"];
    private static readonly string[] Workloads = ["small-exe", "git"];
    private static readonly int[] Widths = [1, 2, 4, 8];

    [Fact]
    public void CommittedReceiptContainsEveryCellAndTheDerivedDecision() => Validate(ReadReceipt());

    [Theory]
    [InlineData("cell")]
    [InlineData("returnsPerSecond")]
    [InlineData("createP50Ms")]
    [InlineData("createP95Ms")]
    [InlineData("decision")]
    public void ValidationRejectsMissingEvidenceOrWrongDecision(string defect)
    {
        var receipt = ReadReceipt();
        var cells = receipt["cells"]!.AsArray();
        switch (defect)
        {
            case "cell":
                cells.RemoveAt(0);
                break;
            case "decision":
                receipt["decision"] = receipt["decision"]!.GetValue<string>() == "stop" ? "proceed" : "stop";
                break;
            default:
                cells[0]![defect] = null;
                break;
        }
        var error = Assert.Throws<InvalidDataException>(() => Validate(receipt));
        Assert.Contains(defect, error.Message, StringComparison.Ordinal);
    }

    private static JsonObject ReadReceipt() => JsonNode.Parse(File.ReadAllText(Path.Combine(
        VerifiedRepositoryRoot.Find(), "docs", "triage", "launch-strategy-benchmark-2026-12-21.json")))!.AsObject();

    private static void Validate(JsonObject receipt)
    {
        if (receipt["host"]?["logicalCores"]?.GetValue<int>() is not > 0)
            throw new InvalidDataException("Missing positive host logicalCores.");
        if (receipt["launchesPerCell"]?.GetValue<int>() is not > 0)
            throw new InvalidDataException("Missing positive launchesPerCell.");
        var launches = receipt["launchesPerCell"]!.GetValue<int>();
        var cells = receipt["cells"]?.AsArray() ?? throw new InvalidDataException("Missing cells.");
        var rates = new Dictionary<(string Strategy, string Workload, int Width), double>();
        foreach (var cell in cells)
        {
            if (cell is not JsonObject row ||
                row["strategy"]?.GetValue<string>() is not { } strategy || !Strategies.Contains(strategy) ||
                row["workload"]?.GetValue<string>() is not { } workload || !Workloads.Contains(workload) ||
                row["width"]?.GetValue<int>() is not { } width || !Widths.Contains(width))
                throw new InvalidDataException("Unknown or malformed cell identity.");
            if (row["launches"]?.GetValue<int>() != launches || row["completed"]?.GetValue<int>() != launches)
                throw new InvalidDataException($"Incomplete cell {strategy}/{workload}/{width}.");
            var rate = PositiveMetric(row, "returnsPerSecond");
            var p50 = PositiveMetric(row, "createP50Ms");
            var p95 = PositiveMetric(row, "createP95Ms");
            if (p95 < p50)
                throw new InvalidDataException($"createP95Ms is below createP50Ms for {strategy}/{workload}/{width}.");
            if (!rates.TryAdd((strategy, workload, width), rate))
                throw new InvalidDataException($"Duplicate cell {strategy}/{workload}/{width}.");
        }

        foreach (var strategy in Strategies)
        foreach (var workload in Workloads)
        foreach (var width in Widths)
            if (!rates.ContainsKey((strategy, workload, width)))
                throw new InvalidDataException($"Missing cell {strategy}/{workload}/{width}.");

        var beatsBothWorkloads = Strategies.Skip(1).Any(strategy => Workloads.All(workload =>
            rates[(strategy, workload, 4)] >= 1.5 * rates[("current-lock", workload, 4)]));
        var expected = beatsBothWorkloads ? "proceed" : "stop";
        if (receipt["decision"]?.GetValue<string>() != expected)
            throw new InvalidDataException($"Width-4 cell rates require decision '{expected}'.");
        if (expected == "stop" && (receipt["conclusion"]?.GetValue<string>() is not { } conclusion
            || !conclusion.Contains("inside Windows", StringComparison.Ordinal)
            || !conclusion.Contains("launch-count reduction", StringComparison.Ordinal)
            || !conclusion.Contains("6a44cf84", StringComparison.Ordinal)))
            throw new InvalidDataException("The stop decision requires the Windows limit and launch-count reduction backlog item.");
    }

    private static double PositiveMetric(JsonObject row, string field)
    {
        if (row[field] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) && number > 0)
            return number;
        throw new InvalidDataException($"Missing or invalid {field} for {row["strategy"]}/{row["workload"]}/{row["width"]}.");
    }
}
