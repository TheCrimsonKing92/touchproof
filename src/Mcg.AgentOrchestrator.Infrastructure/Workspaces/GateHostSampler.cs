using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GateHostSampler(TimeProvider clock, GateHostSampler.INativeReader native,
    Action<string, string[]>? append = null)
{
    private static readonly TimeSpan SamplePeriod = TimeSpan.FromSeconds(5);
    // Limit counter-read timing uncertainty to 50 ms, 1% of the normal five-second sample period.
    internal static readonly TimeSpan MaximumCpuReadWindow = TimeSpan.FromMilliseconds(50);
    private static readonly GateHostSampler Shared = new(TimeProvider.System, new WindowsNativeReader(TimeProvider.System));
    private static readonly GateHostSampler Disabled = new(TimeProvider.System, new WindowsNativeReader(TimeProvider.System));
    private static readonly AsyncLocal<GateHostSampler?> Override = new();
    private readonly object _lock = new();
    private readonly List<Registration> _gates = [];
    private readonly Dictionary<string, GateHostSampleLedger> _ledgers = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _periodTicks = 5 * clock.TimestampFrequency;
    private ITimer? _timer;
    private object? _timerEpoch;

    internal static GateHostSampler? Current
    {
        get
        {
            var sampler = Override.Value;
            return ReferenceEquals(sampler, Disabled) ? null : sampler ?? (OperatingSystem.IsWindows() ? Shared : null);
        }
    }

    internal static IDisposable PushSampler(GateHostSampler sampler)
    {
        var scope = new RestoreScope(Override.Value);
        Override.Value = sampler;
        return scope;
    }

    internal static IDisposable DisableSampler() => PushSampler(Disabled);

    internal Registration Register(string path, string attemptId, AcceptanceGatePhaseAccountant accountant,
        LaunchLockTelemetry.Capture capture)
    {
        lock (_lock)
        {
            var now = clock.GetTimestamp();
            var ledger = _ledgers.GetValueOrDefault(path) ?? new GateHostSampleLedger(path, clock, append);
            var rows = ledger.BeginGate(attemptId);
            Observation? observation = null;
            Registration? gate = null;
            try
            {
                observation = BeginObservation(rows.AttemptKey, capture, now);
                gate = new Registration(path, accountant, ledger, rows, observation, now + _periodTicks);
                _ledgers[path] = ledger;
                _gates.Add(gate);
                EnsureTimer();
                ScheduleNext();
                return gate;
            }
            catch
            {
                if (gate is not null)
                    _gates.Remove(gate);
                ledger.Remove(rows);
                observation?.Dispose();
                if (ledger.IsEmpty)
                    _ledgers.Remove(path);
                if (_gates.Count == 0)
                    StopTimer();
                throw;
            }
        }
    }

    internal void Complete(Registration gate, string outcome)
    {
        lock (_lock)
        {
            if (!_gates.Remove(gate))
                return;

            try
            {
                if (_gates.Count == 0)
                    StopTimer();
                var now = clock.GetTimestamp();
                var final = ReadGate(gate, ReadHostSafely(), now, clock.GetUtcNow());
                gate.Ledger.Complete(gate.Samples, final, outcome, gate.Observation.InitialProcessCount,
                    clock.GetElapsedTime(gate.Observation.StartedAt, now));
            }
            finally
            {
                gate.Ledger.Remove(gate.Samples);
                if (gate.Ledger.IsEmpty)
                    _ledgers.Remove(gate.Path);
                gate.Observation.Dispose();
            }
        }
    }

    private void EnsureTimer()
    {
        if (_timer is not null)
            return;

        _timerEpoch = new object();
        // Never retain an accountant or launch capture through the timer's ExecutionContext.
        if (ExecutionContext.IsFlowSuppressed())
        {
            CreateTimer();
            return;
        }
        using (ExecutionContext.SuppressFlow())
            CreateTimer();
    }

    private void CreateTimer() =>
        _timer = clock.CreateTimer(Tick, _timerEpoch, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void StopTimer()
    {
        var timer = _timer;
        _timerEpoch = null;
        _timer = null;
        timer?.Dispose();
    }

    private void ScheduleNext()
    {
        var next = long.MaxValue;
        foreach (var gate in _gates)
            next = Math.Min(next, gate.NextSample);
        var now = clock.GetTimestamp();
        // System timers use whole milliseconds. Round up so a callback cannot spin before its deadline.
        var delay = next <= now ? TimeSpan.Zero :
            TimeSpan.FromMilliseconds(Math.Ceiling(clock.GetElapsedTime(now, next).TotalMilliseconds));
        _timer!.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Tick(object? epoch)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(epoch, _timerEpoch))
                return;

            try
            {
                var now = clock.GetTimestamp();
                var observedAt = clock.GetUtcNow();
                HostReading? host = null;
                foreach (var gate in _gates)
                {
                    if (gate.NextSample > now)
                        continue;

                    // Coalesce missed periods. A late callback cannot reconstruct earlier observations.
                    gate.NextSample = now - (now - gate.NextSample) % _periodTicks + _periodTicks;
                    try
                    {
                        host ??= ReadHostSafely();
                        gate.Samples.Rows.Add(ReadGate(gate, host.Value, now, observedAt));
                    }
                    catch { /* A failed sample cannot affect this gate or the other registrations. */ }
                }
                foreach (var ledger in _ledgers.Values)
                {
                    try { ledger.FlushDue(now); }
                    catch { /* The ledger is best-effort observational data. */ }
                }
            }
            catch { /* Timer exceptions must stay off the gate and process failure paths. */ }
            finally
            {
                try { ScheduleNext(); }
                catch { /* A failed timer must not terminate the holder. */ }
            }
        }
    }

    private GateHostSampleRow ReadGate(Registration gate, HostReading host, long now, DateTimeOffset observedAt) =>
        gate.Observation.TakeSample(clock, host, now, observedAt,
            gate.Accountant.SamplePhase, gate.Accountant.SampleCancelled);

    private HostReading ReadHostSafely()
    {
        try { return native.ReadHost(); }
        catch { return default; }
    }

    internal Observation BeginObservation(string attemptKey, LaunchLockTelemetry.Capture capture, long now,
        string? jobName = null)
    {
        var job = native.OpenJob(jobName);
        try { return new Observation(attemptKey, capture, job, clock, ReadHostSafely(), now); }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal sealed class Registration(string path, AcceptanceGatePhaseAccountant accountant,
        GateHostSampleLedger ledger, GateHostSampleLedger.GateRows rows, Observation observation, long nextSample)
    {
        internal string Path { get; } = path;
        internal AcceptanceGatePhaseAccountant Accountant { get; } = accountant;
        internal GateHostSampleLedger Ledger { get; } = ledger;
        internal GateHostSampleLedger.GateRows Samples { get; } = rows;
        internal Observation Observation { get; } = observation;
        internal long NextSample { get; set; } = nextSample;
    }

    internal sealed class Observation : IDisposable
    {
        private const int LaunchCapacity = 4096;
        private readonly string _attemptKey;
        private readonly LaunchLockTelemetry.Capture _capture;
        private readonly IJobReader _job;
        private readonly long[] _create = new long[LaunchCapacity];
        private readonly long[] _wait = new long[LaunchCapacity];
        private (ulong BusyTicks, long Timestamp)? _cpuBaseline;
        private ulong? _diskQueueTicks;
        private long _diskQueueGeneration;
        private long _previousTimestamp;

        internal Observation(string attemptKey, LaunchLockTelemetry.Capture capture, IJobReader job,
            TimeProvider clock, HostReading baseline, long timestamp)
        {
            _attemptKey = attemptKey;
            _capture = capture;
            _job = job;
            _cpuBaseline = ReadCpuBaseline(clock, baseline, out _);
            _diskQueueTicks = baseline.DiskQueueTicks;
            _diskQueueGeneration = baseline.DiskQueueGeneration;
            _previousTimestamp = timestamp;
            StartedAt = timestamp;
            InitialProcessCount = ReadJobSafely().ProcessesCreated;
            _capture.Samples.Clear();
        }

        internal long StartedAt { get; }
        internal uint? InitialProcessCount { get; }

        internal GateHostSampleRow TakeSample(TimeProvider clock, HostReading host, long now,
            DateTimeOffset observedAt, string? phase, bool cancelled)
        {
            var flags = cancelled ? GateHostSampleFlags.Cancelled : GateHostSampleFlags.None;
            ulong busyMillicores = 0;
            var previousCpu = _cpuBaseline;
            _cpuBaseline = ReadCpuBaseline(clock, host, out var cpuReadWindow);
            var cpuAvailable = false;
            if (previousCpu is { } previous && _cpuBaseline is { } current)
            {
                var cpuElapsedTicks = clock.GetElapsedTime(previous.Timestamp, current.Timestamp).Ticks;
                if (cpuElapsedTicks <= 0)
                {
                    _cpuBaseline = null;
                }
                else if (current.BusyTicks >= previous.BusyTicks)
                {
                    var busyDelta = (UInt128)(current.BusyTicks - previous.BusyTicks);
                    // Compare before truncating to millicores. Allow one core for counter quantization.
                    var maxBusyCores = (uint)Environment.ProcessorCount + 1u;
                    cpuAvailable = busyDelta <= (UInt128)maxBusyCores * (ulong)cpuElapsedTicks;
                    var measuredMillicores = busyDelta * 1000 / (ulong)cpuElapsedTicks;
                    if (measuredMillicores <= ulong.MaxValue)
                        busyMillicores = (ulong)measuredMillicores;
                }
            }
            if (!cpuAvailable)
                flags |= GateHostSampleFlags.CpuUnavailable;

            var elapsedTicks = clock.GetElapsedTime(_previousTimestamp, now).Ticks;
            ulong? diskQueueDepthMilli = null;
            if (_diskQueueGeneration == host.DiskQueueGeneration && elapsedTicks > 0 &&
                _diskQueueTicks is { } diskBefore && host.DiskQueueTicks is { } diskAfter && diskAfter >= diskBefore)
            {
                var depth = (UInt128)(diskAfter - diskBefore) * 1000 / (ulong)elapsedTicks;
                if (depth <= ulong.MaxValue)
                    diskQueueDepthMilli = (ulong)depth;
            }
            if (diskQueueDepthMilli is null)
                flags |= GateHostSampleFlags.DiskQueueUnavailable;
            _diskQueueTicks = host.DiskQueueTicks;
            _diskQueueGeneration = host.DiskQueueGeneration;
            _previousTimestamp = now;

            if (!host.CommitAvailable)
                flags |= GateHostSampleFlags.CommitUnavailable;
            var job = ReadJobSafely();
            if (job.ProcessesCreated is null)
                flags |= GateHostSampleFlags.JobUnavailable;
            if (!job.MemoryAvailable)
                flags |= GateHostSampleFlags.JobMemoryUnavailable;
            var launch = ReadLaunchTimings();
            if (launch is null)
                flags |= GateHostSampleFlags.LaunchTimingUnavailable;
            return new(_attemptKey, observedAt, PhaseCode(phase), flags, busyMillicores, host.CommittedBytes,
                host.CommitLimitBytes, job, launch.GetValueOrDefault(), diskQueueDepthMilli, cpuReadWindow);
        }

        private static (ulong BusyTicks, long Timestamp)? ReadCpuBaseline(TimeProvider clock, HostReading host,
            out TimeSpan? readWindow)
        {
            readWindow = null;
            if (host.CpuReadStartedTimestamp is not { } start || host.CpuReadEndedTimestamp is not { } end || end < start)
                return null;

            var window = clock.GetElapsedTime(start, end);
            if (window < TimeSpan.Zero)
                return null;

            readWindow = window;
            return window <= MaximumCpuReadWindow && host.BusyTicks is { } busyTicks
                ? (busyTicks, start + (end - start) / 2)
                : null;
        }

        private JobReading ReadJobSafely()
        {
            try { return _job.Read(); }
            catch { return default; }
        }

        private LaunchReading? ReadLaunchTimings()
        {
            var samples = _capture.Samples;
            var available = samples.Count;
            var count = 0;
            while (count < available && samples.TryDequeue(out var sample))
            {
                if (count < LaunchCapacity)
                {
                    _create[count] = sample.CreateTicks;
                    _wait[count] = sample.WaitTicks;
                }
                count++;
            }
            // Mark an overflow unavailable rather than reporting percentiles from a truncated interval.
            if (count == 0 || count > LaunchCapacity)
                return null;

            var create = _create.AsSpan(0, count);
            var wait = _wait.AsSpan(0, count);
            create.Sort();
            wait.Sort();
            var p50 = (count - 1) / 2;
            var p95 = (count * 95 - 1) / 100;
            return new(ToTimeTicks(create[p50]), ToTimeTicks(create[p95]), ToTimeTicks(create[^1]),
                ToTimeTicks(wait[p50]), ToTimeTicks(wait[p95]), ToTimeTicks(wait[^1]));
        }

        private static ulong ToTimeTicks(long ticks) =>
            (ulong)(Math.Max(ticks, 0) * ((double)TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency));

        public void Dispose() => _job.Dispose();
    }

    private static int PhaseCode(string? phase) => phase switch
    {
        null => 0,
        AcceptanceGatePhaseNames.GatePlan => 1,
        AcceptanceGatePhaseNames.PlanConstruction => 2,
        AcceptanceGatePhaseNames.SharedPrebuild => 3,
        AcceptanceGatePhaseNames.LaneExecution => 4,
        AcceptanceGatePhaseNames.CheckExecution => 5,
        AcceptanceGatePhaseNames.PolicySynthesis => 6,
        AcceptanceGatePhaseNames.StructuralCoverage => 7,
        AcceptanceGatePhaseNames.AdvisoryAndTamper => 8,
        AcceptanceGatePhaseNames.Finalize => 9,
        AcceptanceGatePhaseNames.ShadowObservation => 10,
        _ => 99
    };

    internal readonly record struct HostReading(ulong? BusyTicks, bool CommitAvailable,
        ulong CommittedBytes, ulong CommitLimitBytes, ulong? DiskQueueTicks = null, long DiskQueueGeneration = 0,
        long? CpuReadStartedTimestamp = null, long? CpuReadEndedTimestamp = null);

    internal readonly record struct JobReading(uint? ProcessesCreated, uint ActiveProcesses,
        ulong UserTimeTicks, ulong KernelTimeTicks, bool MemoryAvailable,
        ulong PeakProcessBytes, ulong PeakJobBytes, ulong ReadBytes, ulong WriteBytes);

    internal readonly record struct LaunchReading(ulong CreateP50Ticks, ulong CreateP95Ticks, ulong CreateMaxTicks,
        ulong WaitP50Ticks, ulong WaitP95Ticks, ulong WaitMaxTicks);

    internal interface INativeReader
    {
        HostReading ReadHost();
        IJobReader OpenJob(string? name);
    }

    internal interface IJobReader : IDisposable
    {
        JobReading Read();
    }

    internal sealed class WindowsNativeReader(TimeProvider? clock = null) : INativeReader
    {
        private const int JobObjectBasicAndIoAccountingInformation = 8;
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectQuery = 0x0004;
        private static readonly uint PerformanceSize = (uint)Marshal.SizeOf<PerformanceInformation>();
        private static readonly uint AccountingSize = (uint)Marshal.SizeOf<BasicAndIoAccounting>();
        private static readonly uint ExtendedLimitSize = (uint)Marshal.SizeOf<ExtendedLimitInformation>();
        private static readonly GateHostDiskQueueReader DiskQueue = new();
        private readonly TimeProvider _clock = clock ?? TimeProvider.System;

        public HostReading ReadHost()
        {
            var cpuReadStarted = _clock.GetTimestamp();
            var cpuAvailable = GetSystemTimes(out var idle, out var kernel, out var user);
            var cpuReadEnded = _clock.GetTimestamp();
            var memory = new PerformanceInformation { Size = PerformanceSize };
            var commitAvailable = GetPerformanceInfo(ref memory, PerformanceSize);
            var (diskQueueTicks, diskQueueGeneration) = DiskQueue.ReadCumulativeQueueTicks();
            return new(cpuAvailable ? kernel.Ticks - idle.Ticks + user.Ticks : null, commitAvailable,
                (ulong)memory.CommitTotal * memory.PageSize, (ulong)memory.CommitLimit * memory.PageSize,
                diskQueueTicks, diskQueueGeneration, cpuReadStarted, cpuReadEnded);
        }

        // A holder is already in its acceptance job. A null handle queries its immediate job.
        public IJobReader OpenJob(string? name) => new WindowsJobReader(
            name is null ? null : OpenJobObjectW(JobObjectQuery, inherit: false, name));

        private sealed class WindowsJobReader(SafeFileHandle? handle) : IJobReader
        {
            public JobReading Read()
            {
                if (handle is { IsInvalid: true })
                    return default;

                // The registration owns this handle and serializes reads and disposal.
                var job = handle?.DangerousGetHandle() ?? IntPtr.Zero;
                var available = QueryBasicAndIo(job, JobObjectBasicAndIoAccountingInformation,
                    out var accounting, AccountingSize, IntPtr.Zero);
                var memoryAvailable = QueryExtendedLimit(job, JobObjectExtendedLimitInformation,
                    out var memory, ExtendedLimitSize, IntPtr.Zero);
                return new(available ? accounting.Basic.Total : null, accounting.Basic.Active,
                    accounting.Basic.User, accounting.Basic.Kernel, memoryAvailable,
                    memory.PeakProcessMemoryUsed, memory.PeakJobMemoryUsed,
                    accounting.Io.ReadTransferCount, accounting.Io.WriteTransferCount);
            }

            public void Dispose() => handle?.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint Low, High;
            public readonly ulong Ticks => ((ulong)High << 32) | Low;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PerformanceInformation
        {
            public uint Size;
            public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable;
            public nuint SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
            public uint HandleCount, ProcessCount, ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicAccounting
        {
            public ulong User, Kernel, PeriodUser, PeriodKernel;
            public uint Faults, Total, Active, Terminated;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicAndIoAccounting
        {
            public BasicAccounting Basic;
            public IoCounters Io;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation Basic;
            public IoCounters Io;
            public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

        [DllImport("psapi.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(ref PerformanceInformation info, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle OpenJobObjectW(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
            string name);

        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryBasicAndIo(IntPtr job, int kind, out BasicAndIoAccounting info,
            uint length, IntPtr returned);

        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryExtendedLimit(IntPtr job, int kind, out ExtendedLimitInformation info,
            uint length, IntPtr returned);
    }

    private sealed class RestoreScope(GateHostSampler? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }
}
