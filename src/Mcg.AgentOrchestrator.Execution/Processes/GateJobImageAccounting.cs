using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GateJobImageAccounting
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint NewProcess = 6, ExitProcess = 7, AbnormalExitProcess = 8;
    private const int ErrorInvalidParameter = 87, WaitTimeout = 258;
    private const int HandoffCapacity = 256;
    private const string Unknown = "(unavailable)";
    private static readonly AsyncLocal<LaunchScope?> Current = new();
    private static readonly Dictionary<(int Pid, DateTimeOffset StartedAt), Result> Pending = [];
    private static readonly LinkedList<(int Pid, DateTimeOffset StartedAt)> PendingOrder = [];

    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _port;
    private readonly Hooks? _hooks;
    private readonly Thread _drain;
    private readonly Dictionary<uint, (SafeProcessHandle Handle, Member Member)> _live = [];
    private readonly Dictionary<uint, List<Member>> _history = [];
    private readonly Dictionary<string, int> _unopened = new(StringComparer.Ordinal);
    private readonly HashSet<uint> _unopenedPids = [];
    private volatile bool _abandon;
    private string? _error;

    private GateJobImageAccounting(SafeFileHandle job, SafeFileHandle port, Hooks? hooks)
    {
        _job = job;
        _port = port;
        _hooks = hooks;
        _drain = new Thread(Drain) { IsBackground = true };
    }

    internal static LaunchScope BeginScope(Hooks? hooks = null) => new(hooks);

    internal static LaunchScope? AttachIfRequested(SafeFileHandle job)
    {
        var scope = Current.Value;
        if (scope is null || scope.Attached) return null;
        scope.Attached = true;
        SafeFileHandle? port = null;
        try
        {
            scope.TestHooks?.BeforeAttach?.Invoke(job);
            port = CreatePort();
            if (port.IsInvalid)
            {
                scope.Result = Result.Unavailable("collector-error", NativeError("create-port"));
                return scope;
            }

            if (!AssociatePort(job, port))
            {
                var error = Marshal.GetLastPInvokeError();
                // A valid handle, class and buffer leave an existing association as error 87.
                scope.Result = Result.Unavailable(error == ErrorInvalidParameter ? "job-port-in-use" : "collector-error",
                    NativeError("associate-port", error));
                return scope;
            }

            var collector = new GateJobImageAccounting(job, port, scope.TestHooks);
            collector._drain.UnsafeStart();
            scope.Collector = collector;
            port = null; // The drain now owns this handle.
        }
        catch (Exception error)
        {
            scope.Result = Result.Unavailable("collector-error", error.GetType().Name);
        }
        finally
        {
            port?.Dispose();
        }
        return scope;
    }

    internal sealed class LaunchScope : IDisposable
    {
        private readonly LaunchScope? _previous = Current.Value;
        internal readonly Hooks? TestHooks;
        internal bool Attached;
        internal GateJobImageAccounting? Collector;
        internal Result? Result;

        internal LaunchScope(Hooks? hooks)
        {
            TestHooks = hooks ?? _previous?.TestHooks;
            Current.Value = this;
        }

        public void Dispose() => Current.Value = _previous;

        internal void Complete()
        {
            var collector = Interlocked.Exchange(ref Collector, null);
            if (collector is not null) Result = collector.Complete();
        }

        internal void Publish(int? pid, DateTimeOffset? startedAt)
        {
            if (pid is not { } id || startedAt is not { } start) return;
            try
            {
                var result = Result ?? GateJobImageAccounting.Result.Unavailable("collector-error",
                    OperatingSystem.IsWindows() ? "result-not-found" : "not-windows");
                lock (Pending)
                {
                    var key = (id, start);
                    if (Pending.ContainsKey(key)) PendingOrder.Remove(key);
                    Pending[key] = result;
                    PendingOrder.AddLast(key);
                    if (PendingOrder.Count > HandoffCapacity)
                    {
                        Pending.Remove(PendingOrder.First!.Value);
                        PendingOrder.RemoveFirst();
                    }
                }
            }
            catch (Exception) { /* The receipt reports a missing result if this diagnostic handoff fails. */ }
        }
    }

    internal static TaskProcessResourceAccounting? FinishCommand(
        WorkerProcessJobAccounting? accounting, LaunchScope? scope, int? pid, DateTimeOffset? startedAt)
    {
        scope?.Publish(pid, startedAt);
        return accounting is null ? null : new TaskProcessResourceAccounting(
            accounting.CpuMilliseconds, accounting.PeakMemoryBytes, accounting.IoBytes,
            AccountingSource: accounting.AccountingSource,
            KernelMilliseconds: ReferenceEquals(accounting, WorkerProcessJobAccounting.Empty) ? null : accounting.KernelMilliseconds);
    }

    internal static Result? TryTake(int pid, DateTimeOffset? startedAt)
    {
        if (startedAt is not { } start) return null;
        lock (Pending)
        {
            var key = (pid, start);
            if (!Pending.Remove(key, out var result)) return null;
            PendingOrder.Remove(key);
            return result;
        }
    }

    internal sealed record Hooks(
        Action<SafeFileHandle>? BeforeAttach = null,
        Action<uint, uint>? BeforeOpen = null,
        Action<uint>? Opened = null);

    private Result Complete()
    {
        try
        {
            if (!_port.IsClosed && !PostQueuedCompletionStatus(_port, 0, 0, 0))
                _abandon = true;
            if (!_drain.Join(TimeSpan.FromSeconds(2)))
            {
                _abandon = true;
                return Result.Unavailable("collector-error", "drain-timeout");
            }
            if (_error is not null || _abandon)
                return Result.Unavailable("collector-error", _error ?? "stop-drain");
            if (!OwnedProcessGroup.TryReadBasicAccounting(_job, out var totals))
                return Result.Unavailable("collector-error", "job-accounting");

            var byImage = new Dictionary<string, Totals>(StringComparer.Ordinal);
            var byParent = new Dictionary<(string Parent, string Image), Totals>();
            var attributed = default(Totals);
            foreach (var members in _history.Values)
            {
                foreach (var member in members)
                {
                    var parent = (ParentImage(member), member.Image);
                    byImage[member.Image] = byImage.GetValueOrDefault(member.Image) + member.Totals;
                    byParent[parent] = byParent.GetValueOrDefault(parent) + member.Totals;
                    attributed += member.Totals;
                }
            }
            var reconciliation = Reconcile(totals, attributed, _unopened.Values.Sum());
            return new Result(null, null, Rows(byImage, static image => (null, image)),
                Rows(byParent, static pair => (pair.Parent, pair.Image)), _unopened, reconciliation);
        }
        catch (Exception error)
        {
            _abandon = true;
            return Result.Unavailable("collector-error", error.GetType().Name);
        }
    }

    private void Drain()
    {
        try
        {
            var stopping = false;
            while (!_abandon)
            {
                if (!GetQueuedCompletionStatus(_port, out var message, out var key, out var value, stopping ? 0u : 1000u))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != WaitTimeout) { _error = NativeError("dequeue", error); return; }
                    if (stopping) break;
                    continue;
                }
                if (key == 0) { stopping = true; continue; }
                var pid = (uint)value;
                if (message == NewProcess) OpenMember(pid);
                else if (message is ExitProcess or AbnormalExitProcess)
                {
                    if (_live.Remove(pid, out var tracked))
                    {
                        using (tracked.Handle) tracked.Member.ReadFinal(tracked.Handle);
                    }
                    _unopenedPids.Remove(pid);
                }
            }
            if (!_abandon)
            {
                foreach (var (handle, member) in _live.Values) member.ReadFinal(handle);
            }
        }
        catch (Exception error)
        {
            _error = error.GetType().Name;
        }
        finally
        {
            foreach (var (handle, _) in _live.Values) handle.Dispose();
            _port.Dispose();
        }
    }

    private void OpenMember(uint pid)
    {
        if (_live.ContainsKey(pid) || _unopenedPids.Contains(pid)) return;
        _hooks?.BeforeOpen?.Invoke(pid, QueryLimitedInformation);
        if (_abandon) return;
        var openingAt = DateTime.UtcNow.ToFileTimeUtc();
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                CountUnopened(pid, error switch
                {
                    ErrorInvalidParameter => "exited", 5 => "access-denied", _ => NativeError("error", error)
                });
                return;
            }
            if (!IsProcessInJob(handle, _job, out var inJob))
            {
                CountUnopened(pid, NativeError("membership"));
                return;
            }
            if (!inJob)
            {
                CountUnopened(pid, "not-in-job");
                return;
            }

            var haveTimes = GetProcessTimes(handle, out var created, out var exited, out _, out _);
            // A retained process object can still be opened after exit, after its image is gone.
            if (haveTimes && exited > 0 && exited >= created && exited <= openingAt)
            {
                CountUnopened(pid, "exited");
                return;
            }

            var member = new Member(handle, haveTimes ? created : null);
            if (!_history.TryGetValue(pid, out var generations)) _history.Add(pid, generations = []);
            generations.Add(member);
            _live.Add(pid, (handle, member));
            handle = null!;
            _hooks?.Opened?.Invoke(pid);
        }
        finally { handle?.Dispose(); }
    }

    private void CountUnopened(uint pid, string reason)
    {
        _unopenedPids.Add(pid);
        _unopened[reason] = _unopened.GetValueOrDefault(reason) + 1;
    }

    private string ParentImage(Member child)
    {
        if (child.ParentId is not { } pid || child.Created is not { } created) return Unknown;
        if (!_history.TryGetValue(pid, out var parents))
        {
            // Parent PIDs absent from our history are indistinguishable from undelivered notifications.
            return "(outside-job-or-unopened)";
        }
        return parents.LastOrDefault(p => p.Created is { } start && start <= created &&
            (p.Exited is null or 0 || created <= p.Exited))?.Image ?? Unknown;
    }

    private sealed class Member(SafeProcessHandle handle, long? created)
    {
        internal readonly string Image = ReadImage(handle);
        internal readonly uint? ParentId = NtQueryInformationProcess(handle, 0, out var info,
            Marshal.SizeOf<ProcessBasicInformation>(), out _) >= 0 ? (uint)info.ParentPid : null;
        internal readonly long? Created = created;
        internal long? Exited;
        internal Totals Totals;

        internal void ReadFinal(SafeProcessHandle process)
        {
            var haveTimes = GetProcessTimes(process, out _, out var exited, out var kernel, out var user);
            var haveIo = GetProcessIoCounters(process, out var io);
            Exited = haveTimes ? exited : null;
            Totals = new Totals(1, haveTimes ? user : 0, haveTimes ? kernel : 0,
                haveIo ? (decimal)io.ReadOps + io.WriteOps + io.OtherOps : 0,
                haveIo ? (decimal)io.ReadBytes + io.WriteBytes + io.OtherBytes : 0,
                haveTimes ? 0 : 1, haveIo ? 0 : 1);
        }

        private static string ReadImage(SafeProcessHandle process)
        {
            var image = new StringBuilder(512);
            var length = image.Capacity;
            if (!QueryFullProcessImageNameW(process, 0, image, ref length))
            {
                if (Marshal.GetLastPInvokeError() != 122) return Unknown;
                length = 32768;
                image.EnsureCapacity(length);
                if (!QueryFullProcessImageNameW(process, 0, image, ref length)) return Unknown;
            }
            return Path.GetFileName(image.ToString()).ToLowerInvariant();
        }
    }

    internal readonly record struct JobTotals(long UserTicks, long KernelTicks, uint Processes);

    internal readonly record struct Totals(int Processes, long UserTicks, long KernelTicks,
        decimal IoOps = 0, decimal IoBytes = 0, int MissingTimes = 0, int MissingIo = 0)
    {
        public static Totals operator +(Totals a, Totals b) => new(a.Processes + b.Processes,
            a.UserTicks + b.UserTicks, a.KernelTicks + b.KernelTicks, a.IoOps + b.IoOps, a.IoBytes + b.IoBytes,
            a.MissingTimes + b.MissingTimes, a.MissingIo + b.MissingIo);
    }

    internal static Reconciliation Reconcile(JobTotals job, Totals attributed, int unopened)
    {
        var userResidual = job.UserTicks - attributed.UserTicks;
        var kernelResidual = job.KernelTicks - attributed.KernelTicks;
        var unreported = (long)job.Processes - attributed.Processes - unopened;
        var hasMissingCpu = unopened > 0 || attributed.MissingTimes > 0;
        var userGap = Gap(job.UserTicks, userResidual);
        var kernelGap = Gap(job.KernelTicks, kernelResidual);
        return new Reconciliation(job, attributed, userResidual, kernelResidual, userGap, kernelGap, unopened, unreported,
            job.KernelTicks == 0 ? null : (double)attributed.KernelTicks / job.KernelTicks,
            unreported == 0 && WithinTolerance(job.UserTicks, userResidual, userGap) &&
            WithinTolerance(job.KernelTicks, kernelResidual, kernelGap));

        // An unexplained residual or any over-attribution stays visible in the gap.
        double? Gap(long total, long residual) => total == 0 ? null :
            hasMissingCpu && residual > 0 ? 0 : Math.Abs((double)residual / total);

        static bool WithinTolerance(long total, long residual, double? gap) => total == 0
            ? residual == 0 : gap <= 0.05;
    }

    internal sealed record Reconciliation(JobTotals Job, Totals Attributed, long ResidualUserTicks, long ResidualKernelTicks,
        double? UserGapRatio, double? KernelGapRatio, int Unopened, long Unreported, double? AttributedKernelFraction,
        bool WithinTolerance)
    {
        internal bool ProcessCountExact => Unreported == 0;

        internal object ToReceiptField() => new
        {
            job_user_cpu_s = Seconds(Job.UserTicks), job_kernel_cpu_s = Seconds(Job.KernelTicks),
            job_total_processes = Job.Processes,
            attributed_user_cpu_s = Seconds(Attributed.UserTicks), attributed_kernel_cpu_s = Seconds(Attributed.KernelTicks),
            residual_user_cpu_s = Seconds(ResidualUserTicks), residual_kernel_cpu_s = Seconds(ResidualKernelTicks),
            user_gap_ratio = UserGapRatio, kernel_gap_ratio = KernelGapRatio,
            opened_processes = Attributed.Processes, unopened_processes = Unopened, unreported_processes = Unreported,
            process_count_exact = ProcessCountExact, attributed_kernel_fraction = AttributedKernelFraction,
            within_tolerance = WithinTolerance
        };
    }

    internal sealed record ImageRow(string? Parent, string Image, Totals Totals)
    {
        internal Dictionary<string, object?> ToReceiptField()
        {
            var row = new Dictionary<string, object?>
            {
                ["image"] = Image, ["processes"] = Totals.Processes,
                ["user_cpu_s"] = Seconds(Totals.UserTicks), ["kernel_cpu_s"] = Seconds(Totals.KernelTicks),
                ["io_ops"] = Totals.IoOps, ["io_bytes"] = Totals.IoBytes,
                ["cpu_unavailable_processes"] = Totals.MissingTimes,
                ["io_unavailable_processes"] = Totals.MissingIo
            };
            if (Parent is not null) row["parent_image"] = Parent;
            return row;
        }
    }

    internal sealed record Result(string? UnavailableReason, string? UnavailableDetail, ImageRow[] ByImage,
        ImageRow[] ByParentImage, IReadOnlyDictionary<string, int> Unopened, Reconciliation? Reconciliation)
    {
        internal static Result Unavailable(string reason, string? detail = null) =>
            new(reason, detail, [], [], new Dictionary<string, int>(), null);

        internal object ToReceiptField() => new
        {
            unavailable_reason = UnavailableReason, unavailable_detail = UnavailableDetail,
            by_image = ByImage.Select(row => row.ToReceiptField()).ToArray(),
            by_parent_image = ByParentImage.Select(row => row.ToReceiptField()).ToArray(),
            unopened = new { total = Unopened.Values.Sum(), by_reason = Unopened },
            reconciliation = Reconciliation?.ToReceiptField()
        };
    }

    internal static ImageRow[] Rows<TKey>(Dictionary<TKey, Totals> totals, Func<TKey, (string? Parent, string Image)> names)
        where TKey : notnull
    {
        return totals.Select(pair =>
        {
            var (parent, image) = names(pair.Key);
            return new ImageRow(parent, image, pair.Value);
        }).OrderByDescending(row => row.Totals.KernelTicks).ThenBy(row => row.Image, StringComparer.Ordinal)
            .ThenBy(row => row.Parent, StringComparer.Ordinal).ToArray();
    }

    private static double Seconds(long ticks) => (double)ticks / TimeSpan.TicksPerSecond;

    private static string NativeError(string operation, int? error = null) =>
        operation + "-" + (error ?? Marshal.GetLastPInvokeError()).ToString(CultureInfo.InvariantCulture);

    internal static SafeFileHandle CreatePort() => CreateIoCompletionPort(-1, 0, 0, 1);

    internal static bool AssociatePort(SafeFileHandle job, SafeFileHandle port)
    {
        var association = new PortAssociation { Key = 1, Port = port.DangerousGetHandle() };
        return SetInformationJobObject(job, 7, ref association, Marshal.SizeOf<PortAssociation>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PortAssociation { internal nuint Key; internal nint Port; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal int ExitStatus;
        internal nint Peb;
        internal nuint Affinity;
        internal int Priority;
        internal nuint Pid, ParentPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateIoCompletionPort(nint file, nint port, nuint key, uint concurrency);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref PortAssociation assoc, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint message, out nuint key,
        out nuint value, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PostQueuedCompletionStatus(SafeFileHandle port, uint message, nuint key, nuint value);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool inJob);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder image, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int type, out ProcessBasicInformation info,
        int length, out int used);
}
