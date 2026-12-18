using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostOwnerSplitReportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-owner-split-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void FiveGateAndFiveNoGateWindowsConserveAlignedSamplesAndPrintEveryOwnerAndResource()
    {
        Directory.CreateDirectory(_root);
        var gatePath = Path.Combine(_root, GateHostSampleLedger.FileName);
        var attributionPath = HostAttributionStore.Beside(gatePath);
        var store = new HostAttributionStore(attributionPath);
        var ledgerLines = new List<string>();
        var samples = new List<HostAttributionSample>();
        for (var i = 0; i < 5; i++)
        {
            var start = DateTimeOffset.UnixEpoch.AddSeconds(i * 20);
            foreach (var (seconds, gate) in new[] { (5, false), (10, false), (15, true), (20, true) })
            {
                var sample = Sample(start.AddSeconds(seconds), gate, seconds % 10);
                samples.Add(sample);
                store.Append(sample);
            }
            var attemptId = $"g{i}";
            var attemptKey = $"key-{attemptId}";
            ledgerLines.Add(LedgerSample(attemptKey, start.AddSeconds(15)));
            ledgerLines.Add(LedgerSample(attemptKey, start.AddSeconds(20)));
            ledgerLines.Add(LedgerSummary(attemptId, attemptKey, start.AddSeconds(20), sampleCount: 2));
        }
        File.WriteAllLines(gatePath, ledgerLines);

        Assert.Equal(samples.Select(sample => sample.ObservedAt),
            HostAttributionStore.Read(attributionPath).Select(sample => sample.ObservedAt));

        var report = GateHostHeadroomReport.Read(gatePath, 5, 24);
        Assert.Equal(5, report.Owners.Count(window => window.Kind == "gate"));
        Assert.Equal(5, report.Owners.Count(window => window.Kind == "no-gate"));
        foreach (var window in report.Owners)
        {
            Assert.Equal(2, window.Split.SampleCount);
            var aligned = samples.Where(row => row.ObservedAt >= window.Start && row.ObservedAt <= window.End).ToArray();
            Assert.Equal(2, aligned.Length);
            Assert.All(aligned, row => Assert.Equal(window.Kind == "gate", row.GateRunning));
            AssertConservation(aligned, resource => resource.BusyMillicores);
            AssertConservation(aligned, resource => resource.CommittedBytes);
            Assert.Equal(window.Kind == "gate" ? 4m : 0m, window.Split.Owners!["gate"]["busyCores"].Peak);
            Assert.Equal(1.005m, window.Split.Owners["workerModel"]["busyCores"].P95);
        }

        var owners = new[] { "workerModel", "workerBuildTest", "evidence", "repair", "gate", "conductor", "nonOrchestrator" };
        var resources = new[] { "busyCores", "committedBytes", "processesCreated", "readBytes", "writeBytes" };
        var text = Execute(gatePath);
        using var json = JsonDocument.Parse(Execute(gatePath, "--json"));
        var windows = json.RootElement.GetProperty("owners").EnumerateArray().ToArray();
        Assert.Equal(10, windows.Length);
        foreach (var window in windows)
        {
            var prefix = $"window={window.GetProperty("id").GetString()}\tkind={window.GetProperty("kind").GetString()}\tconductorPid=17";
            var split = window.GetProperty("split");
            Assert.Equal("available", split.GetProperty("status").GetString());
            foreach (var owner in owners)
            foreach (var resource in resources)
            {
                var cell = split.GetProperty("owners").GetProperty(owner).GetProperty(resource);
                Assert.Contains($"{prefix}\towner={owner}\tresource={resource}\tstatus={cell.GetProperty("status").GetString()}",
                    text, StringComparison.Ordinal);
                if (owner != "nonOrchestrator" || resource != "processesCreated")
                {
                    Assert.Equal(JsonValueKind.Number, cell.GetProperty("peak").ValueKind);
                    Assert.Equal(JsonValueKind.Number, cell.GetProperty("p95").ValueKind);
                }
            }
            foreach (var resource in resources)
            {
                var largest = split.GetProperty("largest").GetProperty(resource).GetString();
                Assert.Equal(resource == "processesCreated" ? "workerBuildTest" : "nonOrchestrator", largest);
                Assert.Contains($"{prefix}\tresource={resource}\tlargest={largest}", text, StringComparison.Ordinal);
            }

            var remainder = split.GetProperty("owners").GetProperty("nonOrchestrator");
            Assert.Equal("measured: SystemPerformanceInformation", remainder.GetProperty("readBytes").GetProperty("source").GetString());
            Assert.Equal("measured: SystemPerformanceInformation", remainder.GetProperty("writeBytes").GetProperty("source").GetString());
            var creations = remainder.GetProperty("processesCreated");
            Assert.Equal("unavailable", creations.GetProperty("status").GetString());
            Assert.Equal("unavailable: no exact host-wide counter", creations.GetProperty("source").GetString());
            Assert.False(creations.TryGetProperty("peak", out _));
        }
        Assert.Contains("source=measured: SystemPerformanceInformation", text, StringComparison.Ordinal);
        Assert.Contains("source=unavailable: no exact host-wide counter", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SparseGateSamplesThirtySecondsApartAreAllAttributedToTheMeasuredGateWindow()
    {
        Directory.CreateDirectory(_root);
        var gatePath = Path.Combine(_root, GateHostSampleLedger.FileName);
        var store = new HostAttributionStore(HostAttributionStore.Beside(gatePath));
        var start = DateTimeOffset.UnixEpoch;
        var middle = start.AddSeconds(30);
        var end = start.AddSeconds(60);
        const string attemptId = "sparse";
        const string attemptKey = "key-sparse";
        File.WriteAllLines(gatePath, new[]
        {
            LedgerSample(attemptKey, start),
            LedgerSample(attemptKey, middle),
            LedgerSample(attemptKey, end),
            LedgerSummary(attemptId, attemptKey, end, sampleCount: 3)
        });
        store.Append(Sample(start, gate: false, variation: 0));
        store.Append(Sample(middle, gate: false, variation: 0));
        store.Append(Sample(end, gate: false, variation: 0));

        var report = GateHostHeadroomReport.Read(gatePath, 5, 24);
        var window = Assert.Single(report.Owners);
        Assert.Equal("gate", window.Kind);
        Assert.Equal(attemptId, window.Id);
        Assert.Equal(start, window.Start);
        Assert.Equal(end, window.End);
        Assert.Equal(3, window.Split.SampleCount);
    }

    [Fact]
    public void GateWithoutMeasuredWallSecondsReportsUnavailableAndCoversNoSamples()
    {
        Directory.CreateDirectory(_root);
        var gatePath = Path.Combine(_root, GateHostSampleLedger.FileName);
        var store = new HostAttributionStore(HostAttributionStore.Beside(gatePath));
        var start = DateTimeOffset.UnixEpoch.AddSeconds(5);
        var end = start.AddSeconds(5);
        const string attemptId = "single";
        const string attemptKey = "key-single";
        File.WriteAllLines(gatePath, new[]
        {
            LedgerSample(attemptKey, end),
            LedgerSummary(attemptId, attemptKey, end, sampleCount: 2)
        });
        store.Append(Sample(start, gate: false, variation: 0));
        store.Append(Sample(end, gate: false, variation: 0));

        var report = GateHostHeadroomReport.Read(gatePath, 5, 24);
        var gateWindow = Assert.Single(report.Owners, window => window.Kind == "gate");
        Assert.Equal(attemptId, gateWindow.Id);
        Assert.Equal("unavailable", gateWindow.Split.Status);
        Assert.Null(gateWindow.Start);
        Assert.Null(gateWindow.End);
        var noGateWindow = Assert.Single(report.Owners, window => window.Kind == "no-gate");
        Assert.Equal(2, noGateWindow.Split.SampleCount);
    }

    private static void AssertConservation(HostAttributionSample[] samples, Func<HostAttributionMeters, ulong?> read)
    {
        foreach (var row in samples)
        {
            var host = (double)read(row.Host)!.Value;
            var sum = row.Owners.Values.Sum(value => (double)read(value)!.Value);
            Assert.InRange(Math.Abs(sum - host) / host, 0, .05);
        }
        var meanHost = samples.Average(row => (double)read(row.Host)!.Value);
        var sumOfMeans = samples[0].Owners.Keys.Sum(owner => samples.Average(row => (double)read(row.Owners[owner])!.Value));
        Assert.InRange(Math.Abs(sumOfMeans - meanHost) / meanHost, 0, .05);
    }

    private static string LedgerSample(string attemptKey, DateTimeOffset observedAt) =>
        JsonSerializer.Serialize(new { kind = "sample", version = 1, attemptKey, observedAt });

    private static string LedgerSummary(string attemptId, string attemptKey, DateTimeOffset observedAt, int sampleCount) =>
        JsonSerializer.Serialize(new
        {
            kind = "summary", version = 1, gateAttemptId = attemptId, attemptKey, outcome = "passed", sampleCount,
            observedAt, launchesPerSecond = 0, resources = new { }
        });

    private static HostAttributionSample Sample(DateTimeOffset timestamp, bool gate, int variation)
    {
        var host = new HostAttributionMeters(16_000, 10_000, null, 5000, 5000);
        var owners = new Dictionary<string, HostAttributionMeters>
        {
            ["workerModel"] = new((ulong)(1000 + variation), 500, 1, 200, 200),
            ["workerBuildTest"] = new(2000, 300, 8, 300, 400),
            ["evidence"] = new(500, 100, 1, 30, 20),
            ["repair"] = new(500, 100, 2, 30, 20),
            ["gate"] = gate ? new(4000, 1000, 3, 500, 500) : HostAttributionMeters.Zero,
            ["conductor"] = new(200, 100, 0, 100, 100)
        };
        owners["nonOrchestrator"] = host.Remainder(owners.Values.Aggregate(HostAttributionMeters.Zero,
            (total, current) => total.Add(current)));
        return new(timestamp, 17, gate, host, owners);
    }

    private static string Execute(string path, params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsHostCommand.Execute(["gate-stats", "host", .. flags], path, output, 24);
        return output.ToString();
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
            return;
        File.Delete(Path.Combine(_root, GateHostSampleLedger.FileName));
        File.Delete(HostAttributionStore.Beside(Path.Combine(_root, GateHostSampleLedger.FileName)));
        Directory.Delete(_root);
    }
}
