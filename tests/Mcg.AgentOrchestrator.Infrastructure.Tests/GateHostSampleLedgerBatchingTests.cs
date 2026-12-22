using System.Text;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSampleLedgerBatchingTests
{
    [Fact]
    public void SharedPathBatchesAtThirtySecondsAndCompletesWithOneSummary()
    {
        var clock = new LedgerClock();
        var writes = new List<(int Second, string[] Lines)>();
        var ledger = new GateHostSampleLedger("samples.jsonl", clock, (path, lines) =>
        {
            Assert.Equal("samples.jsonl", path);
            writes.Add((clock.Second, lines));
        });
        var gate = ledger.BeginGate("attempt with a full id");
        var other = ledger.BeginGate("another gate on the same path");
        for (var sample = 1; sample <= 37; sample++)
        {
            clock.Second += 5;
            gate.Rows.Add(Row(gate.AttemptKey, clock.GetUtcNow(), sample == 37 ? 1000ul : (ulong)sample,
                (uint)(1 + 2 * clock.Second)));
            other.Rows.Add(Row(other.AttemptKey, clock.GetUtcNow(), 0, 0));
            ledger.FlushDue(clock.GetTimestamp());
            ledger.FlushDue(clock.GetTimestamp());
        }

        Assert.Equal(new[] { 30, 60, 90, 120, 150, 180 }, writes.Select(write => write.Second));
        Assert.All(writes, write => Assert.Equal(12, write.Lines.Length));
        var final = Row(gate.AttemptKey, clock.GetUtcNow(), 0, 371);
        ledger.Complete(gate, final, "completed", processesAtStart: 1, TimeSpan.FromSeconds(clock.Second));

        Assert.Equal(7, writes.Count);
        var (endedAt, remaining) = writes[^1];
        Assert.Equal(185, endedAt);
        Assert.Equal(2, remaining.Length);
        Assert.Equal(gate.Rows[^1].Serialize(), remaining[0]);
        using var summary = JsonDocument.Parse(remaining[1]);
        var record = summary.RootElement;
        Assert.Equal("summary", record.GetProperty("kind").GetString());
        Assert.Equal(gate.AttemptId, record.GetProperty("gateAttemptId").GetString());
        Assert.Equal(gate.AttemptKey, record.GetProperty("attemptKey").GetString());
        Assert.Matches("^[0-9a-f]{32}$", gate.AttemptKey);
        Assert.Equal(37, record.GetProperty("sampleCount").GetInt32());
        Assert.Equal(0, record.GetProperty("wideCpuReadWindowCount").GetInt32());
        Assert.Equal(2, record.GetProperty("launchesPerSecond").GetDouble());
        var resources = record.GetProperty("resources");
        string[] resourcesByOffset = ["busyMillicores", "committedBytes", "commitLimitBytes", "activeProcesses",
            "userTimeTicks", "kernelTimeTicks", "peakProcessBytes", "peakJobBytes", "readBytes", "writeBytes",
            "createP50Ticks", "createP95Ticks", "createMaxTicks", "waitP50Ticks", "waitP95Ticks", "waitMaxTicks"];
        for (var offset = 0; offset < resourcesByOffset.Length; offset++)
            CheckResource(resources.GetProperty(resourcesByOffset[offset]), (ulong)(1000 + offset), (ulong)(36 + offset));
        CheckResource(resources.GetProperty("processesCreated"), 371, 371);
        Assert.False(ledger.IsEmpty);
    }

    [Fact]
    public void CompleteCountsOnlyRowsWiderThanTheSharedCpuReadWindowBound()
    {
        var clock = new LedgerClock();
        var writes = new List<string[]>();
        var ledger = new GateHostSampleLedger("samples.jsonl", clock, (_, lines) => writes.Add(lines));
        var gate = ledger.BeginGate("attempt");
        var bound = GateHostSampler.MaximumCpuReadWindow;
        var tick = TimeSpan.FromTicks(1);
        var row = Row(gate.AttemptKey, clock.GetUtcNow(), 1000, 1);
        gate.Rows.Add(row with { CpuReadWindow = bound + tick, Flags = GateHostSampleFlags.CpuUnavailable });
        gate.Rows.Add(row with { CpuReadWindow = bound });
        gate.Rows.Add(row);
        gate.Rows.Add(row with
        {
            CpuReadWindow = bound - tick,
            BusyMillicores = (ulong)Environment.ProcessorCount * 1000 + 1001,
            Flags = GateHostSampleFlags.CpuUnavailable
        });
        clock.Second = 30;
        ledger.FlushDue(clock.GetTimestamp());

        var final = row with
        {
            ObservedAt = clock.GetUtcNow(),
            CpuReadWindow = bound + tick,
            Flags = GateHostSampleFlags.CpuUnavailable
        };
        ledger.Complete(gate, final, "completed", processesAtStart: 1, TimeSpan.FromSeconds(clock.Second));

        Assert.Equal(2, writes.Count);
        Assert.Equal(4, writes[0].Length);
        using var summary = JsonDocument.Parse(Assert.Single(writes[1]));
        Assert.Equal("summary", summary.RootElement.GetProperty("kind").GetString());
        Assert.Equal(4, summary.RootElement.GetProperty("sampleCount").GetInt32());
        Assert.Equal(2, summary.RootElement.GetProperty("wideCpuReadWindowCount").GetInt32());
    }

    [Fact]
    public void SamplesUseFixedUtf8WidthWithUnavailableAndMaximumValues()
    {
        var small = new GateHostSampleRow(new string('1', 32), DateTimeOffset.MinValue, 0,
            GateHostSampleFlags.JobUnavailable, 0, 0, 0, default, default);
        var max = new GateHostSampleRow(new string('f', 32), DateTimeOffset.MaxValue, 99,
            GateHostSampleFlags.Cancelled, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue,
            new(uint.MaxValue, uint.MaxValue, ulong.MaxValue, ulong.MaxValue, true,
                ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue),
            new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue));
        var smallJson = small.Serialize();
        var maxJson = max.Serialize();
        Assert.Equal(Encoding.UTF8.GetByteCount(smallJson), Encoding.UTF8.GetByteCount(maxJson));
        using var unavailable = JsonDocument.Parse(smallJson);
        using var maximum = JsonDocument.Parse(maxJson);
        Assert.Equal("00000000000000000000", unavailable.RootElement.GetProperty("processesCreated").GetString());
        Assert.Equal(ulong.MaxValue.ToString(), maximum.RootElement.GetProperty("writeBytes").GetString());
    }

    [Fact]
    public void SamplesAppendFixedWidthCpuReadWindowAndKeepExistingFields()
    {
        var row = Row(new string('1', 32), DateTimeOffset.UnixEpoch, 1, 2) with
        {
            DiskQueueDepthMilli = 17,
            CpuReadWindow = TimeSpan.FromMilliseconds(50) + TimeSpan.FromTicks(1)
        };
        var json = row.Serialize();
        const string expected = """
            {"kind":"sample","version":1,"attemptKey":"11111111111111111111111111111111","observedAt":"1970-01-01T00:00:00.0000000+00:00","phase":"01","flags":"000",
            "busyMillicores":"00000000000000000001","committedBytes":"00000000000000000002","commitLimitBytes":"00000000000000000003",
            "processesCreated":"00000000000000000002","activeProcesses":"00000000000000000004","userTimeTicks":"00000000000000000005","kernelTimeTicks":"00000000000000000006",
            "peakProcessBytes":"00000000000000000007","peakJobBytes":"00000000000000000008","readBytes":"00000000000000000009","writeBytes":"00000000000000000010",
            "createP50Ticks":"00000000000000000011","createP95Ticks":"00000000000000000012","createMaxTicks":"00000000000000000013",
            "waitP50Ticks":"00000000000000000014","waitP95Ticks":"00000000000000000015","waitMaxTicks":"00000000000000000016",
            "diskQueueDepthMilli":"00000000000000000017","cpuReadWindowMs":"0000000000000050.0001"}
            """;
        Assert.Equal(expected.ReplaceLineEndings(""), json);
        Assert.Equal(Encoding.UTF8.GetByteCount(json),
            Encoding.UTF8.GetByteCount((row with { CpuReadWindow = null }).Serialize()));
        Assert.Equal(Encoding.UTF8.GetByteCount(json),
            Encoding.UTF8.GetByteCount((row with { CpuReadWindow = TimeSpan.MaxValue }).Serialize()));
    }

    private static void CheckResource(JsonElement resource, ulong peak, ulong p95)
    {
        Assert.Equal(peak, resource.GetProperty("peak").GetUInt64());
        Assert.Equal(p95, resource.GetProperty("p95").GetUInt64());
    }

    private static GateHostSampleRow Row(string key, DateTimeOffset time, ulong x, uint created) =>
        new(key, time, 1, GateHostSampleFlags.None, x, x + 1, x + 2,
            new(created, (uint)x + 3, x + 4, x + 5, true, x + 6, x + 7, x + 8, x + 9),
            new(x + 10, x + 11, x + 12, x + 13, x + 14, x + 15));

    private sealed class LedgerClock : TimeProvider
    {
        internal int Second { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimeSpan.FromSeconds(Second).Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Second);
    }
}
