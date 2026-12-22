using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

[Flags]
internal enum GateHostSampleFlags
{
    None = 0,
    CpuUnavailable = 1,
    CommitUnavailable = 2,
    JobUnavailable = 4,
    JobMemoryUnavailable = 8,
    LaunchTimingUnavailable = 16,
    Cancelled = 32,
    DiskQueueUnavailable = 64
}

internal readonly record struct GateHostSampleRow(
    string AttemptKey, DateTimeOffset ObservedAt, int Phase, GateHostSampleFlags Flags,
    ulong BusyMillicores, ulong CommittedBytes, ulong CommitLimitBytes,
    GateHostSampler.JobReading Job, GateHostSampler.LaunchReading Launch, ulong? DiskQueueDepthMilli = null,
    TimeSpan? CpuReadWindow = null)
{
    // Quoted decimals preserve the fixed width while remaining valid JSON.
    internal string Serialize() => new StringBuilder(800)
        .Append(CultureInfo.InvariantCulture, $"{{\"kind\":\"sample\",\"version\":1,\"attemptKey\":\"{AttemptKey}\",\"observedAt\":\"{ObservedAt:O}\",\"phase\":\"{Phase:D2}\",\"flags\":\"{(int)Flags:D3}\"")
        .Append(CultureInfo.InvariantCulture, $",\"busyMillicores\":\"{BusyMillicores:D20}\",\"committedBytes\":\"{CommittedBytes:D20}\",\"commitLimitBytes\":\"{CommitLimitBytes:D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"processesCreated\":\"{Job.ProcessesCreated.GetValueOrDefault():D20}\",\"activeProcesses\":\"{Job.ActiveProcesses:D20}\",\"userTimeTicks\":\"{Job.UserTimeTicks:D20}\",\"kernelTimeTicks\":\"{Job.KernelTimeTicks:D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"peakProcessBytes\":\"{Job.PeakProcessBytes:D20}\",\"peakJobBytes\":\"{Job.PeakJobBytes:D20}\",\"readBytes\":\"{Job.ReadBytes:D20}\",\"writeBytes\":\"{Job.WriteBytes:D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"createP50Ticks\":\"{Launch.CreateP50Ticks:D20}\",\"createP95Ticks\":\"{Launch.CreateP95Ticks:D20}\",\"createMaxTicks\":\"{Launch.CreateMaxTicks:D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"waitP50Ticks\":\"{Launch.WaitP50Ticks:D20}\",\"waitP95Ticks\":\"{Launch.WaitP95Ticks:D20}\",\"waitMaxTicks\":\"{Launch.WaitMaxTicks:D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"diskQueueDepthMilli\":\"{DiskQueueDepthMilli.GetValueOrDefault():D20}\"")
        .Append(CultureInfo.InvariantCulture, $",\"cpuReadWindowMs\":\"{CpuReadWindow.GetValueOrDefault().Ticks / (decimal)TimeSpan.TicksPerMillisecond:0000000000000000.0000}\"}}")
        .ToString();
}

internal sealed class GateHostSampleLedger(
    string path, TimeProvider clock, Action<string, string[]>? append = null)
{
    internal const string FileName = "gate-host-samples.jsonl";
    private static readonly TimeSpan WritePeriod = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly List<GateRows> _gates = [];
    private long _lastPeriodicWrite = clock.GetTimestamp();

    internal static string ResolveStorePath(string worktreePath) =>
        Path.Combine(HostLedgerStateDirectory.Resolve(worktreePath), FileName);

    internal GateRows BeginGate(string attemptId)
    {
        var gate = new GateRows(attemptId);
        _gates.Add(gate);
        return gate;
    }

    internal bool IsEmpty => _gates.Count == 0;

    internal void FlushDue(long now)
    {
        if (clock.GetElapsedTime(_lastPeriodicWrite, now) < WritePeriod)
            return;

        var count = 0;
        foreach (var gate in _gates)
            count += gate.PendingCount;
        if (count == 0)
            return;

        _lastPeriodicWrite = now;
        var lines = new string[count];
        var offset = 0;
        foreach (var gate in _gates)
            offset += gate.CopyPendingTo(lines.AsSpan(offset));
        Write(lines);
    }

    internal void Complete(GateRows gate, GateHostSampleRow final, string outcome, uint? processesAtStart, TimeSpan elapsed)
    {
        Remove(gate);
        var lines = new string[gate.PendingCount + 1];
        gate.CopyPendingTo(lines);
        double? launchesPerSecond = elapsed > TimeSpan.Zero && processesAtStart is { } start &&
            final.Job.ProcessesCreated is { } end && end >= start ? (end - start) / elapsed.TotalSeconds : null;
        var wideCpuReadWindowCount = gate.Rows.Count(IsWideCpuReadWindow) + (IsWideCpuReadWindow(final) ? 1 : 0);
        var summary = new Summary("summary", 1, gate.AttemptKey, gate.AttemptId, final.ObservedAt, outcome,
            gate.Rows.Count, launchesPerSecond, Summarize(gate.Rows, final), wideCpuReadWindowCount);
        lines[^1] = JsonSerializer.Serialize(summary, JsonOptions);
        Write(lines);
    }

    internal void Remove(GateRows gate) => _gates.Remove(gate);

    private static bool IsWideCpuReadWindow(GateHostSampleRow row) =>
        row.CpuReadWindow is { } window && window > GateHostSampler.MaximumCpuReadWindow;

    private void Write(string[] lines)
    {
        if (append is not null)
        {
            append(path, lines);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedJsonlFile.AppendLines(path, lines);
    }

    private static Dictionary<string, ResourceSummary> Summarize(List<GateHostSampleRow> rows, GateHostSampleRow final)
    {
        var resources = new Dictionary<string, ResourceSummary>();
        var values = new ulong[rows.Count + 1];

        Add("busyMillicores", GateHostSampleFlags.CpuUnavailable, static r => r.BusyMillicores);
        Add("committedBytes", GateHostSampleFlags.CommitUnavailable, static r => r.CommittedBytes);
        Add("commitLimitBytes", GateHostSampleFlags.CommitUnavailable, static r => r.CommitLimitBytes);
        Add("diskQueueDepthMilli", GateHostSampleFlags.DiskQueueUnavailable, static r => r.DiskQueueDepthMilli);
        Add("processesCreated", GateHostSampleFlags.JobUnavailable, static r => r.Job.ProcessesCreated.GetValueOrDefault());
        Add("activeProcesses", GateHostSampleFlags.JobUnavailable, static r => r.Job.ActiveProcesses);
        Add("userTimeTicks", GateHostSampleFlags.JobUnavailable, static r => r.Job.UserTimeTicks);
        Add("kernelTimeTicks", GateHostSampleFlags.JobUnavailable, static r => r.Job.KernelTimeTicks);
        Add("readBytes", GateHostSampleFlags.JobUnavailable, static r => r.Job.ReadBytes);
        Add("writeBytes", GateHostSampleFlags.JobUnavailable, static r => r.Job.WriteBytes);
        Add("peakProcessBytes", GateHostSampleFlags.JobMemoryUnavailable, static r => r.Job.PeakProcessBytes);
        Add("peakJobBytes", GateHostSampleFlags.JobMemoryUnavailable, static r => r.Job.PeakJobBytes);
        Add("createP50Ticks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.CreateP50Ticks);
        Add("createP95Ticks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.CreateP95Ticks);
        Add("createMaxTicks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.CreateMaxTicks);
        Add("waitP50Ticks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.WaitP50Ticks);
        Add("waitP95Ticks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.WaitP95Ticks);
        Add("waitMaxTicks", GateHostSampleFlags.LaunchTimingUnavailable, static r => r.Launch.WaitMaxTicks);
        return resources;

        void Add(string name, GateHostSampleFlags unavailable, Func<GateHostSampleRow, ulong?> select)
        {
            var count = 0;
            foreach (var row in rows)
            {
                if ((row.Flags & unavailable) == 0 && select(row) is { } value)
                    values[count++] = value;
            }
            if ((final.Flags & unavailable) == 0 && select(final) is { } finalValue)
                values[count++] = finalValue;
            if (count == 0)
                return;

            var observed = values.AsSpan(0, count);
            observed.Sort();
            resources.Add(name, new(observed[^1], observed[(int)Math.Ceiling(count * 0.95) - 1]));
        }
    }

    internal sealed class GateRows(string attemptId)
    {
        private int _flushed;
        internal string AttemptId { get; } = attemptId;
        internal string AttemptKey { get; } = Guid.TryParseExact(attemptId, "N", out var id)
            ? id.ToString("N")
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attemptId)).AsSpan(0, 16));
        internal List<GateHostSampleRow> Rows { get; } = new(capacity: 720);
        internal int PendingCount => Rows.Count - _flushed;

        internal int CopyPendingTo(Span<string> lines)
        {
            var count = PendingCount;
            for (var i = 0; i < count; i++)
                lines[i] = Rows[_flushed + i].Serialize();

            // Advance before append so a partial I/O failure cannot replay rows.
            _flushed = Rows.Count;
            Rows.EnsureCapacity(Rows.Count + 6);
            return count;
        }
    }

    private sealed record Summary(string Kind, int Version, string AttemptKey, string GateAttemptId,
        DateTimeOffset ObservedAt, string Outcome, int SampleCount, double? LaunchesPerSecond,
        Dictionary<string, ResourceSummary> Resources, int WideCpuReadWindowCount);

    private readonly record struct ResourceSummary(ulong Peak, ulong P95);
}
