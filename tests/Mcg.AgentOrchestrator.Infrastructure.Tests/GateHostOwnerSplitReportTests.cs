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
        var summaries = new List<string>();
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
            summaries.Add(JsonSerializer.Serialize(new
            {
                kind = "summary", version = 1, gateAttemptId = $"g{i}", outcome = "passed", sampleCount = 2,
                observedAt = start.AddSeconds(21), launchesPerSecond = 0, resources = new { }
            }));
        }
        File.WriteAllLines(gatePath, summaries);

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
