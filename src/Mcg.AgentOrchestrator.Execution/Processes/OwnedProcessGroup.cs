using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>
/// Owns a spawned process tree without relying on process names. Windows uses a Job Object with
/// KILL_ON_JOB_CLOSE; Unix best-effort isolates the root in its own process group and kills by pgid.
/// </summary>
internal sealed class OwnedProcessGroup : IDisposable
{
    private readonly List<int> _processIds = [];
    private readonly ProcessOwnerRegistry? _ownerRegistry;
    private readonly long _ownerRegistration;
    private readonly string? _ownerJobName;
    private readonly GateJobImageAccounting.LaunchScope? _imageAccounting;
    private SafeFileHandle? _jobHandle;
    private int? _processGroupId;
    private bool _disposed;

    private OwnedProcessGroup(bool allowBreakaway)
    {
        if (OperatingSystem.IsWindows())
        {
            _ownerRegistry = ProcessOwnerRegistry.Current;
            var scope = ProcessOwnerScope.Current;
            _ownerJobName = _ownerRegistry is not null && scope?.HeartbeatPath is { } heartbeatPath
                ? ProcessOwnerRegistry.WorkerJobName(heartbeatPath)
                : null;
            _jobHandle = WindowsJob.CreateKillOnCloseJob(allowBreakaway, _ownerJobName);
            if (_ownerRegistry is not null && TryDuplicateAccountingHandle(out var duplicate))
                _ownerRegistration = _ownerRegistry.Register(scope?.Owner ?? ProcessOwnerKind.Conductor,
                    duplicate, scope?.DispatchPid ?? 0, scope?.HeartbeatPath, _ownerJobName);
            _imageAccounting = GateJobImageAccounting.AttachIfRequested(_jobHandle);
        }
    }

    public IReadOnlyList<int> ProcessIds => _processIds;

    internal bool Contains(SafeProcessHandle process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _jobHandle is not null && WindowsJob.Contains(process, _jobHandle);
    }

    internal bool TerminateAndConfirmEmpty(TimeSpan timeout)
        => TerminateAndConfirmEmpty(timeout, out _);

    internal bool TerminateAndConfirmEmpty(TimeSpan timeout, out IReadOnlyList<int> remainingProcessIds)
    {
        remainingProcessIds = [];
        if (!TryDuplicateAccountingHandle(out var observer)) { Kill(); return false; }
        using (observer)
        {
            // Terminate through the retained job handle explicitly. Closing our original
            // handle cannot be the termination signal while accounting observers retain it.
            var terminationRequested = WindowsJob.TryTerminate(observer);
            Dispose();
            var exited = WaitForJobExit(observer, timeout);
            if (!exited)
                WindowsJob.TryGetActiveProcessIds(observer, out remainingProcessIds);
            return terminationRequested && exited;
        }
    }

    public static OwnedProcessGroup Create() => new(allowBreakaway: true);

    internal static OwnedProcessGroup CreateContained() => new(allowBreakaway: false);

    internal static OwnedProcessGroup Attach(HandleListLaunchedProcess process)
    {
        using var attached = process.AttachProcess();
        return Attach(attached);
    }

    internal HandleListLaunchedProcess StartRedirected(ProcessStartInfo info, bool requestOwnConsole = false,
        Action<HandleListLaunchedProcess>? createdObserver = null) =>
        StartRedirectedCore(info, requestOwnConsole, createdObserver, createNoWindow: true);

    internal HandleListLaunchedProcess StartRedirectedDirect(ProcessStartInfo info, bool requireWindowlessConsole) =>
        StartRedirectedCore(info, requestOwnConsole: false, createdObserver: null,
            createNoWindow: info.CreateNoWindow, requireWindowlessConsole);

    private HandleListLaunchedProcess StartRedirectedCore(ProcessStartInfo info, bool requestOwnConsole,
        Action<HandleListLaunchedProcess>? createdObserver, bool createNoWindow, bool requireWindowlessConsole = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            var portable = HandleListProcessLauncher.Start(info);
            using var attached = portable.AttachProcess();
            Add(attached);
            return portable;
        }
        var original = info.CreateNoWindow;
        try
        {
            info.CreateNoWindow = requireWindowlessConsole ||
                (createNoWindow && ChildConsoleLaunchPolicy.Prepare(requestOwnConsole).ChildCreateNoWindow);
            var process = HandleListProcessLauncher.Start(info, job: _jobHandle, createdObserver: createdObserver);
            _processIds.Add(process.Id);
            return process;
        }
        finally { info.CreateNoWindow = original; }
    }

    public static OwnedProcessGroup Attach(Process process)
    {
        var group = Create();
        try
        {
            group.Add(process);
            return group;
        }
        catch
        {
            group.Dispose();
            throw;
        }
    }

    public static SuspendedProcessStart StartSuspended(ProcessStartInfo startInfo, bool requestOwnConsole = false)
        => StartSuspendedCore(startInfo, null, null, contained: false, inheritableWindowObserver: null, requestOwnConsole);

    internal static SuspendedProcessStart StartSuspended(ProcessStartInfo startInfo,
        ProcessTreeGuiSuppression.ErrorModeAccess errorModeAccess)
        => StartSuspendedCore(startInfo, null, null, contained: false, inheritableWindowObserver: null,
            requestOwnConsole: false, errorModeAccess);

    internal static SuspendedProcessStart StartSuspendedContained(ProcessStartInfo startInfo, bool requestOwnConsole = false)
        => StartSuspendedCore(startInfo, null, null, contained: true, inheritableWindowObserver: null, requestOwnConsole);

    internal static SuspendedRedirectedProcessStart StartSuspendedContainedRedirected(
        ProcessStartInfo startInfo, Action? inheritableWindowObserver = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Suspended redirected owned-process launch is Windows-only.");
        }

        if (startInfo.UseShellExecute ||
            !startInfo.RedirectStandardInput ||
            !startInfo.RedirectStandardOutput ||
            !startInfo.RedirectStandardError)
        {
            throw new InvalidOperationException(
                "Suspended redirected owned-process launch requires UseShellExecute=false and all standard streams redirected.");
        }

        var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var group = CreateContained();
        try
        {
            var processStart = WindowsJob.StartSuspendedInJobWithStandardHandles(
                group._jobHandle!,
                startInfo,
                stdin.ClientSafePipeHandle,
                stdout.ClientSafePipeHandle,
                stderr.ClientSafePipeHandle,
                inheritableWindowObserver);
            stdin.DisposeLocalCopyOfClientHandle();
            stdout.DisposeLocalCopyOfClientHandle();
            stderr.DisposeLocalCopyOfClientHandle();
            group._processIds.Add(processStart.Process.Id);
            var suspended = new SuspendedProcessStart(
                group,
                processStart.Process,
                processStart.ProcessHandle,
                processStart.InitialThread);
            return new SuspendedRedirectedProcessStart(
                suspended,
                stdin,
                stdout,
                stderr,
                startInfo.StandardInputEncoding ?? new UTF8Encoding(false),
                startInfo.StandardOutputEncoding ?? Encoding.UTF8,
                startInfo.StandardErrorEncoding ?? Encoding.UTF8);
        }
        catch
        {
            stdin.Dispose();
            stdout.Dispose();
            stderr.Dispose();
            group.Kill();
            throw;
        }
    }

    /// <param name="inheritableWindowObserver">
    /// Invoked while this launch's inheritable capture-file duplicates exist, immediately before
    /// CreateProcessW. Only the caller that owns this launch can observe its own window; production
    /// callers leave it null.
    /// </param>
    internal static SuspendedProcessStart StartSuspendedWithFileCapture(
        ProcessStartInfo startInfo,
        string stdoutPath,
        string stderrPath,
        Action? inheritableWindowObserver = null, ProcessTreeGuiSuppression.ErrorModeAccess? errorModeAccess = null)
        => StartSuspendedCore(
            startInfo,
            Path.GetFullPath(stdoutPath),
            Path.GetFullPath(stderrPath),
            contained: false,
            inheritableWindowObserver, requestOwnConsole: false, errorModeAccess);

    internal static SuspendedProcessStart StartSuspendedContainedWithFileCapture(
        ProcessStartInfo startInfo,
        string stdoutPath,
        string stderrPath,
        Action? inheritableWindowObserver = null, bool requestOwnConsole = false)
        => StartSuspendedCore(
            startInfo,
            Path.GetFullPath(stdoutPath),
            Path.GetFullPath(stderrPath),
            contained: true,
            inheritableWindowObserver, requestOwnConsole);

    private static SuspendedProcessStart StartSuspendedCore(
        ProcessStartInfo startInfo,
        string? stdoutPath,
        string? stderrPath,
        bool contained,
        Action? inheritableWindowObserver, bool requestOwnConsole,
        ProcessTreeGuiSuppression.ErrorModeAccess? errorModeAccess = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Suspended owned-process launch is Windows-only.");
        }

        if (startInfo.UseShellExecute ||
            startInfo.RedirectStandardInput ||
            startInfo.RedirectStandardOutput ||
            startInfo.RedirectStandardError)
        {
            throw new InvalidOperationException(
                "Suspended owned-process launch requires UseShellExecute=false and no redirected standard streams.");
        }

        var group = contained ? CreateContained() : Create();
        try
        {
            var processStart = WindowsJob.StartSuspendedInJob(
                group._jobHandle!,
                startInfo,
                stdoutPath,
                stderrPath,
                inheritableWindowObserver, requestOwnConsole, errorModeAccess);
            group._processIds.Add(processStart.Process.Id);
            return new SuspendedProcessStart(
                group,
                processStart.Process,
                processStart.ProcessHandle,
                processStart.InitialThread);
        }
        catch
        {
            group.Kill();
            throw;
        }
    }

    internal static string CaptureAssignmentFailureEvidenceForTests(Process candidate)
    {
        using var group = Create();
        return WindowsJob.CaptureAssignmentFailureEvidence(group._jobHandle!, candidate);
    }

    public void Add(Process process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _processIds.Add(process.Id);

        if (OperatingSystem.IsWindows())
        {
            if (_jobHandle is not null && !WindowsJob.AssignProcessToJobObject(_jobHandle, process.Handle))
            {
                var nativeErrorCode = Marshal.GetLastWin32Error();
                var evidence = WindowsJob.CaptureAssignmentFailureEvidence(_jobHandle, process);
                throw new OwnedProcessAttachmentException(
                    nativeErrorCode,
                    "Failed to assign process to owned job object.",
                    evidence);
            }

            return;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            _processGroupId ??= process.Id;
            _ = UnixProcessGroups.TrySetProcessGroup(process.Id, _processGroupId.Value);
        }
    }

    public void Kill()
    {
        if (_disposed)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            if (_jobHandle is not null && !_jobHandle.IsClosed && !_jobHandle.IsInvalid)
            {
                WindowsJob.TryTerminate(_jobHandle);
            }

            Dispose();
            return;
        }

        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && _processGroupId is { } pgid)
        {
            UnixProcessGroups.TryKillProcessGroup(pgid, UnixProcessGroups.SigTerm);
            Thread.Sleep(250);
            UnixProcessGroups.TryKillProcessGroup(pgid, UnixProcessGroups.SigKill);
        }
    }

    public bool TryReadAccounting(out WorkerProcessJobAccounting accounting)
    {
        accounting = WorkerProcessJobAccounting.Empty;
        if (_disposed ||
            !OperatingSystem.IsWindows() ||
            _jobHandle is null ||
            _jobHandle.IsClosed ||
            _jobHandle.IsInvalid)
        {
            return false;
        }

        return WindowsJob.TryReadAccounting(_jobHandle, out accounting);
    }

    internal bool TryGetTotalProcesses(out uint totalProcesses)
    {
        totalProcesses = 0;
        return !_disposed && OperatingSystem.IsWindows() &&
            _jobHandle is { IsClosed: false, IsInvalid: false } &&
            WindowsJob.TryGetTotalProcesses(_jobHandle, out totalProcesses);
    }

    public bool TryGetActiveProcessIds(out IReadOnlyList<int> processIds)
    {
        processIds = [];
        if (_disposed)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return _jobHandle is not null &&
                !_jobHandle.IsClosed &&
                !_jobHandle.IsInvalid &&
                WindowsJob.TryGetActiveProcessIds(_jobHandle, out processIds);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (_processGroupId is { } processGroupId)
            {
                processIds = UnixProcessGroups.ListLiveProcessGroupMembers(processGroupId);
                return true;
            }

            processIds = _processIds
                .Where(IsProcessRunning)
                .ToArray();
            return true;
        }

        return false;
    }

    public bool TryDuplicateAccountingHandle(out SafeFileHandle duplicate)
    {
        duplicate = new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
        if (_disposed ||
            !OperatingSystem.IsWindows() ||
            _jobHandle is null ||
            _jobHandle.IsClosed ||
            _jobHandle.IsInvalid)
        {
            return false;
        }

        return WindowsJob.TryDuplicateCurrentProcessHandle(_jobHandle, out duplicate);
    }

    internal static string QuoteCommandArgument(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '\n', '\r', '"']) < 0)
        {
            return value;
        }

        var quoted = new StringBuilder();
        quoted.Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                quoted.Append('\\', (backslashes * 2) + 1);
                quoted.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                quoted.Append('\\', backslashes);
                backslashes = 0;
            }

            quoted.Append(character);
        }

        if (backslashes > 0)
        {
            quoted.Append('\\', backslashes * 2);
        }

        quoted.Append('"');
        return quoted.ToString();
    }

    /// <summary>
    /// Releases this process group without terminating its members. On Windows the kill-on-close
    /// limit must be cleared before the final job handle is closed; otherwise a logical detach
    /// still kills the worker tree when the conductor exits.
    /// </summary>
    public bool TryDetachWithoutKill(int processId)
    {
        if (_disposed)
        {
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            if (_jobHandle is not { IsClosed: false, IsInvalid: false } job)
                return false;
            // Transfer custody before releasing containment so a conductor exit cannot
            // leave a live dispatch host with a job name that can no longer be opened.
            if (_ownerJobName is not null && !ProcessOwnerAccountingJob.TryKeepNameAliveInChild(job, processId))
                return false;
            if (!WindowsJob.TryDisableKillOnClose(job))
                return false;
        }

        _disposed = true;
        _imageAccounting?.Complete();
        _jobHandle?.Dispose();
        _jobHandle = null;
        _processGroupId = null;
        _ownerRegistry?.KeepUntilEmpty(_ownerRegistration);
        return true;
    }

    public static bool TryReadAccounting(SafeFileHandle jobHandle, out WorkerProcessJobAccounting accounting)
    {
        accounting = WorkerProcessJobAccounting.Empty;
        return OperatingSystem.IsWindows() && WindowsJob.TryReadAccounting(jobHandle, out accounting);
    }

    internal static bool TryGetTotalProcesses(SafeFileHandle jobHandle, out uint totalProcesses)
    {
        totalProcesses = 0;
        return OperatingSystem.IsWindows() && WindowsJob.TryGetTotalProcesses(jobHandle, out totalProcesses);
    }

    internal static bool TryReadBasicAccounting(SafeFileHandle jobHandle, out GateJobImageAccounting.JobTotals totals) =>
        WindowsJob.TryReadBasicAccounting(jobHandle, out totals);

    internal static int ReadProcessExitCode(SafeFileHandle processHandle) =>
        WindowsJob.ReadProcessExitCode(processHandle);

    internal bool WaitForExit(TimeSpan timeout) =>
        OperatingSystem.IsWindows()
            ? _jobHandle is { } job && WaitForJobExit(job, timeout)
            : WaitForMembersToExit(TryGetActiveProcessIds, belongsToGroup: null, timeout);

    // The duplicate job handle lets release paths observe exit after closing the group's own handle.
    public static bool WaitForJobExit(SafeFileHandle jobHandle, TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        return WaitForMembersToExit(
            (out IReadOnlyList<int> ids) => WindowsJob.TryGetActiveProcessIds(jobHandle, out ids),
            process => WindowsJob.Contains(process.SafeHandle, jobHandle), timeout);
    }

    private delegate bool ReadMembers(out IReadOnlyList<int> members);

    private static bool WaitForMembersToExit(ReadMembers readMembers, Func<Process, bool>? belongsToGroup, TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        while (readMembers(out var members))
        {
            if (members.Count == 0)
                return true;
            if (Stopwatch.GetElapsedTime(started) >= timeout)
                return false;
            foreach (var processId in members)
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    if (belongsToGroup is not null && !belongsToGroup(process))
                        continue; // The PID was recycled before the handle could be opened.
                    var remaining = timeout - Stopwatch.GetElapsedTime(started);
                    if (!process.WaitForExit(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                        return false;
                }
                catch (ArgumentException) { } // The process exited before we acquired its handle.
                catch (InvalidOperationException) { } // The process is no longer associated with the handle.
                catch (Win32Exception) { return false; } // No positive evidence of exit.
            }
            // A member can create another child before exiting. Confirm the group itself is empty.
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Kill();
        }

        _disposed = true;
        _ownerRegistry?.Complete(_ownerRegistration);
        _imageAccounting?.Complete();
        _jobHandle?.Dispose();
        _jobHandle = null;
    }

    internal sealed class SuspendedProcessStart : IDisposable
    {
        private SafeFileHandle? _initialThread;
        private SafeFileHandle? _processHandle;
        private bool _transferred;

        internal SuspendedProcessStart(
            OwnedProcessGroup group,
            Process process,
            SafeFileHandle processHandle,
            SafeFileHandle initialThread)
        {
            Group = group;
            Process = process;
            _processHandle = processHandle;
            _initialThread = initialThread;
        }

        internal OwnedProcessGroup Group { get; }
        internal Process Process { get; }
        internal bool HasOwnedExitObservation =>
            _processHandle is { IsClosed: false, IsInvalid: false };

        internal WindowsNativeProcessInspection.ProcessLifecycleIdentityReadResult ReadLifecycleIdentity(int expectedProcessId)
        {
            if (_processHandle is not { IsClosed: false, IsInvalid: false } processHandle)
            {
                return new(null, null, ProcessInspectionStatus.NativeFailure, 0, "process-handle-validation");
            }

            return WindowsNativeProcessInspection.ReadLifecycleIdentity(expectedProcessId, processHandle);
        }

        internal int? TryReadOwnedExitCode()
        {
            var processHandle = RequireExitObservationHandle();
            using var waitHandle = new NativeProcessWaitHandle(processHandle);
            return waitHandle.WaitOne(TimeSpan.Zero)
                ? WindowsJob.ReadProcessExitCode(processHandle)
                : null;
        }

        internal bool WaitForOwnedExit(TimeSpan timeout)
        {
            using var waitHandle = new NativeProcessWaitHandle(RequireExitObservationHandle());
            return waitHandle.WaitOne(timeout);
        }

        internal async Task WaitForOwnedExitAsync(CancellationToken cancellationToken)
        {
            using var waitHandle = new NativeProcessWaitHandle(RequireExitObservationHandle());
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registeredWait = ThreadPool.RegisterWaitForSingleObject(
                waitHandle,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                completion,
                Timeout.InfiniteTimeSpan,
                executeOnlyOnce: true);
            using var cancellationRegistration = cancellationToken.Register(
                static state =>
                {
                    var (source, token) = ((TaskCompletionSource Source, CancellationToken Token))state!;
                    source.TrySetCanceled(token);
                },
                (completion, cancellationToken));
            try
            {
                await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                registeredWait.Unregister(null);
            }
        }

        internal void Resume()
        {
            if (_initialThread is null || _initialThread.IsClosed || _initialThread.IsInvalid)
            {
                throw new InvalidOperationException("Owned process initial thread is unavailable for resume.");
            }

            if (WindowsJob.ResumeThread(_initialThread) == uint.MaxValue)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to resume owned process initial thread.");
            }
        }

        internal void LowerIntegrityBeforeResume()
        {
            if (_initialThread is null || _processHandle is null)
                throw new InvalidOperationException("Low-integrity preparation requires a suspended owned process.");
            WorkerBuildProcessIntegrity.Lower(_processHandle);
        }

        internal Process TransferOwnership()
        {
            _processHandle?.Dispose();
            _processHandle = null;
            _transferred = true;
            return Process;
        }

        internal OwnedProcessStartTransfer TransferOwnedProcess()
        {
            if (_processHandle is null)
            {
                throw new InvalidOperationException("Owned native process handle is unavailable for transfer.");
            }

            var transfer = new OwnedProcessStartTransfer(Process, _processHandle);
            _processHandle = null;
            _transferred = true;
            return transfer;
        }

        public void Dispose()
        {
            _initialThread?.Dispose();
            _initialThread = null;
            if (_transferred)
            {
                return;
            }

            Group.Kill();
            _processHandle?.Dispose();
            _processHandle = null;
            Process.Dispose();
        }

        private SafeFileHandle RequireExitObservationHandle()
        {
            if (!HasOwnedExitObservation)
            {
                throw new InvalidOperationException("Owned process exit handle is unavailable for exit observation.");
            }

            return _processHandle!;
        }

        private sealed class NativeProcessWaitHandle : WaitHandle
        {
            private readonly SafeFileHandle _processHandle;
            private bool _addedRef;

            internal NativeProcessWaitHandle(SafeFileHandle processHandle)
            {
                _processHandle = processHandle;
                try
                {
                    processHandle.DangerousAddRef(ref _addedRef);
                    SafeWaitHandle = new SafeWaitHandle(processHandle.DangerousGetHandle(), ownsHandle: false);
                }
                catch
                {
                    ReleaseProcessHandle();
                    throw;
                }
            }

            protected override void Dispose(bool explicitDisposing)
            {
                base.Dispose(explicitDisposing);
                ReleaseProcessHandle();
            }

            private void ReleaseProcessHandle()
            {
                if (!_addedRef)
                {
                    return;
                }

                _addedRef = false;
                _processHandle.DangerousRelease();
            }
        }
    }

    internal sealed class SuspendedRedirectedProcessStart : IDisposable
    {
        private readonly SuspendedProcessStart _suspended;
        private bool _transferred;

        internal SuspendedRedirectedProcessStart(
            SuspendedProcessStart suspended,
            AnonymousPipeServerStream stdin,
            AnonymousPipeServerStream stdout,
            AnonymousPipeServerStream stderr,
            Encoding inputEncoding,
            Encoding outputEncoding,
            Encoding errorEncoding)
        {
            _suspended = suspended;
            StandardInput = new StreamWriter(stdin, inputEncoding, bufferSize: 1024, leaveOpen: false)
            {
                AutoFlush = true
            };
            StandardOutput = new StreamReader(stdout, outputEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: false);
            StandardError = new StreamReader(stderr, errorEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: false);
        }

        internal Process Process => _suspended.Process;
        internal OwnedProcessGroup Group => _suspended.Group;
        internal StreamWriter StandardInput { get; }
        internal StreamReader StandardOutput { get; }
        internal StreamReader StandardError { get; }

        internal WindowsNativeProcessInspection.ProcessLifecycleIdentityReadResult ReadLifecycleIdentity(
            int expectedProcessId) =>
            _suspended.ReadLifecycleIdentity(expectedProcessId);

        internal SpawnProcessIdentity ReadSuspendedIdentity()
        {
            // The loader has not initialized MainModule. Read the retained launch handle.
            var pid = Process.Id;
            var read = ReadLifecycleIdentity(pid);
            return read.Status == ProcessInspectionStatus.Available &&
                   read.StartedAt is { } started && ProcessImageResolution.IsResolved(read.ExecutablePath)
                ? new(pid, started, read.ExecutablePath!)
                : throw new InvalidOperationException("Suspended holder identity is unavailable.");
        }

        internal void Resume() => _suspended.Resume();

        internal RedirectedOwnedProcessStart TransferOwnership()
        {
            var transfer = _suspended.TransferOwnedProcess();
            _transferred = true;
            return new(
                transfer.Process,
                transfer.ProcessHandle,
                _suspended.Group,
                StandardInput,
                StandardOutput,
                StandardError);
        }

        public void Dispose()
        {
            _suspended.Dispose();
            if (_transferred)
            {
                return;
            }

            StandardInput.Dispose();
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }

    internal sealed record RedirectedOwnedProcessStart(
        Process Process,
        SafeFileHandle ProcessHandle,
        OwnedProcessGroup Group,
        StreamWriter StandardInput,
        StreamReader StandardOutput,
        StreamReader StandardError);

    internal sealed record OwnedProcessStartTransfer(
        Process Process,
        SafeFileHandle ProcessHandle);

    internal static class WindowsJob
    {
        private const int JobObjectBasicAccountingInformation = 1;
        private const int JobObjectBasicProcessIdList = 3;
        private const int JobObjectExtendedLimitInformation = 9;
        private const int JobObjectBasicUiRestrictions = 4;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const uint JobObjectLimitBreakawayOk = 0x00000800;
        private const uint DuplicateSameAccess = 0x00000002;
        private const int ErrorMoreData = 234;
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareDelete = 0x00000004;
        private const uint CreateAlways = 2;
        private const uint FileAttributeNormal = 0x00000080;

        /// <param name="inheritableWindowObserver">
        /// Invoked while this launch's inheritable capture duplicates exist and immediately before
        /// CreateProcessW. Per-launch, so only the caller that owns the launch observes its own window.
        /// </param>
        public static WindowsSuspendedProcess StartSuspendedInJob(
            SafeFileHandle job,
            ProcessStartInfo startInfo,
            string? stdoutPath,
            string? stderrPath,
            Action? inheritableWindowObserver = null, bool requestOwnConsole = false,
            ProcessTreeGuiSuppression.ErrorModeAccess? errorModeAccess = null)
        {
            if (stdoutPath is null || stderrPath is null)
            {
                return StartSuspendedInJobCore(
                    job,
                    startInfo,
                    InheritableStandardHandles.AcquireNone,
                    inheritableWindowObserver, requestOwnConsole, errorModeAccess: errorModeAccess);
            }

            // The capture files are opened NON-inheritable and only duplicated as inheritable for the
            // duration of CreateProcessW. An inheritable handle is process-global: any concurrent
            // CreateProcess with bInheritHandles=TRUE and no PROC_THREAD_ATTRIBUTE_HANDLE_LIST - which is
            // exactly what System.Diagnostics.Process.Start does when it redirects a stream - would
            // otherwise capture a write handle to this canary log and hold it for that unrelated child's
            // whole lifetime, long after the canary's own job object has confirmed exit.
            using var stdoutHandle = CreateOwnedOutputFile(stdoutPath);
            using var stderrHandle = CreateOwnedOutputFile(stderrPath);
            return StartSuspendedInJobCore(
                job,
                startInfo,
                () => InheritableStandardHandles.DuplicateForCapture(stdoutHandle, stderrHandle),
                inheritableWindowObserver, requestOwnConsole, errorModeAccess: errorModeAccess);
        }

        public static WindowsSuspendedProcess StartSuspendedInJobWithStandardHandles(
            SafeFileHandle job,
            ProcessStartInfo startInfo,
            SafePipeHandle stdin,
            SafePipeHandle stdout,
            SafePipeHandle stderr,
            Action? inheritableWindowObserver) =>
            StartSuspendedInJobCore(
                job,
                startInfo,
                () => InheritableStandardHandles.DuplicateForRedirectedPipes(stdin, stdout, stderr),
                inheritableWindowObserver, requestOwnConsole: false);

        public static int ReadProcessExitCode(SafeFileHandle processHandle)
        {
            if (!GetExitCodeProcess(processHandle, out var exitCode))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to read owned process exit code.");
            }

            return unchecked((int)exitCode);
        }

        private static WindowsSuspendedProcess StartSuspendedInJobCore(
            SafeFileHandle job,
            ProcessStartInfo startInfo,
            Func<InheritableStandardHandles> acquireStandardHandles,
            Action? inheritableWindowObserver, bool requestOwnConsole,
            ProcessTreeGuiSuppression.ErrorModeAccess? errorModeAccess = null)
        {
            // Prepare before exposing child handles. Pipe duplicates become inheritable only under
            // the runtime's process-creation monitor, after suppression has taken its own lock.
            var commandLine = new StringBuilder(BuildCommandLine(startInfo));
            var environment = BuildEnvironmentBlock(startInfo.Environment);
            var workingDirectory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? Environment.CurrentDirectory
                : startInfo.WorkingDirectory;

            HandleListProcessLauncher.Creation processInformation;
            var policy = ChildConsoleLaunchPolicy.Prepare(requestOwnConsole);
            ProcessTreeGuiSuppression.EnsureLaunchSuppression(LaunchLockEntryPoint.AcquireSuppressedChildSpawn,
                errorModeAccess ?? ProcessTreeGuiSuppression.ErrorModeAccess.Native);
            var windowStarted = Stopwatch.GetTimestamp();
            long waitTicks = 0;
            long? holdTicks = null;
            long createTicks = 0;
            try
            {
                using var standardHandles = acquireStandardHandles();
                HandleListProcessLauncher.Creation Create()
                {
                    try
                    {
                        return HandleListProcessLauncher.Create(null, commandLine.ToString(), environment,
                            workingDirectory, CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | policy.ChildCreationFlags,
                            standardHandles.StandardInput, standardHandles.StandardOutput, standardHandles.StandardError,
                            standardHandles.InheritedHandles, out createTicks, job);
                    }
                    catch (Win32Exception failure)
                    {
                        throw new OwnedProcessLaunchException(failure.NativeErrorCode,
                            "Failed to start suspended process in owned job object.", CaptureLaunchFailureEvidence(job));
                    }
                }
                if (standardHandles.HasPipe)
                {
                    // Observers can start other processes; never call one with this monitor held.
                    inheritableWindowObserver?.Invoke();
                    var waitStarted = Stopwatch.GetTimestamp();
                    lock (HandleListProcessLauncher.InheritanceLock)
                    {
                        var acquired = Stopwatch.GetTimestamp();
                        waitTicks = acquired - waitStarted;
                        try
                        {
                            standardHandles.MakeInheritable();
                            processInformation = Create();
                        }
                        finally
                        {
                            standardHandles.Dispose();
                            holdTicks = Stopwatch.GetTimestamp() - acquired;
                        }
                    }
                }
                else
                {
                    // Preserve the disk-capture observer's deliberately exposed file window.
                    standardHandles.MakeInheritable();
                    inheritableWindowObserver?.Invoke();
                    processInformation = Create();
                }
            }
            finally
            {
                using var siteScope = LaunchLockSiteCapture.BeginLaunch(startInfo);
                LaunchLockTelemetry.Record(LaunchLockEntryPoint.AcquireSuppressedChildSpawn, waitTicks,
                    holdTicks ?? Stopwatch.GetTimestamp() - windowStarted, createTicks);
            }

            // Inheritable duplicates are already closed here, before the comparatively slow
            // Process.GetProcessById full-table enumeration below.
            var nativeProcess = new SafeFileHandle(processInformation.ProcessHandle, ownsHandle: true);
            LaunchLockChildCpuTracker.Track(nativeProcess);
            var initialThread = new SafeFileHandle(processInformation.ThreadHandle, ownsHandle: true);
            try
            {
                var process = Process.GetProcessById(unchecked((int)processInformation.ProcessId));
                return new WindowsSuspendedProcess(process, nativeProcess, initialThread);
            }
            catch
            {
                nativeProcess.Dispose();
                initialThread.Dispose();
                throw;
            }
        }

        private static SafeFileHandle CreateOwnedOutputFile(string path)
        {
            if (path.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
            {
                var pipeSecurityAttributes = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    bInheritHandle = false
                };
                const uint openExisting = 3;
                var pipeHandle = CreateFileW(
                    path,
                    GenericWrite,
                    FileShareRead | FileShareDelete,
                    ref pipeSecurityAttributes,
                    openExisting,
                    FileAttributeNormal,
                    IntPtr.Zero);
                if (pipeHandle.IsInvalid)
                {
                    var nativeErrorCode = Marshal.GetLastWin32Error();
                    pipeHandle.Dispose();
                    throw new Win32Exception(nativeErrorCode, $"Failed to open owned-process capture file: {path}");
                }

                return pipeHandle;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            var securityAttributes = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = false
            };
            var nativePath = ExtendedLengthPath.Convert(path);
            var handle = CreateFileW(
                nativePath,
                GenericWrite,
                FileShareRead | FileShareDelete,
                ref securityAttributes,
                CreateAlways,
                FileAttributeNormal,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var nativeErrorCode = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(nativeErrorCode, $"Failed to open owned-process capture file: {path}");
            }

            return handle;
        }

        /// <summary>
        /// Owns private duplicates for one CreateProcessW call. Pipe duplicates are exposed and
        /// disposed under the runtime monitor; original pipe handles always remain non-inheritable.
        /// Disk-file captures retain their observable inheritance window for the canary control.
        /// </summary>
        private readonly struct InheritableStandardHandles : IDisposable
        {
            private readonly SafeFileHandle? _ownedStandardInput;
            private readonly SafeFileHandle? _ownedStandardOutput;
            private readonly SafeFileHandle? _ownedStandardError;

            private InheritableStandardHandles(
                IntPtr standardInput,
                IntPtr standardOutput,
                IntPtr standardError,
                IReadOnlyList<IntPtr> inheritedHandles,
                SafeFileHandle? ownedStandardInput,
                SafeFileHandle? ownedStandardOutput,
                SafeFileHandle? ownedStandardError)
            {
                StandardInput = standardInput;
                StandardOutput = standardOutput;
                StandardError = standardError;
                InheritedHandles = inheritedHandles;
                _ownedStandardInput = ownedStandardInput;
                _ownedStandardOutput = ownedStandardOutput;
                _ownedStandardError = ownedStandardError;
            }

            public IntPtr StandardInput { get; }

            public IntPtr StandardOutput { get; }

            public IntPtr StandardError { get; }

            public IReadOnlyList<IntPtr> InheritedHandles { get; }

            public bool HasPipe => InheritedHandles.Any(IsPipe);

            private static bool IsPipe(IntPtr handle)
            {
                var type = GetFileType(handle);
                if (type == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                return type == 3; // FILE_TYPE_PIPE
            }

            public void MakeInheritable()
            {
                if (_ownedStandardInput is not null) HandleListProcessLauncher.MakeInheritable(_ownedStandardInput);
                if (_ownedStandardOutput is not null) HandleListProcessLauncher.MakeInheritable(_ownedStandardOutput);
                if (_ownedStandardError is not null) HandleListProcessLauncher.MakeInheritable(_ownedStandardError);
            }

            public static InheritableStandardHandles AcquireNone() =>
                new(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, [], null, null, null);

            public static InheritableStandardHandles DuplicateForRedirectedPipes(
                SafePipeHandle stdin, SafePipeHandle stdout, SafePipeHandle stderr) => Duplicate(stdin, stdout, stderr);

            public static InheritableStandardHandles DuplicateForCapture(
                SafeFileHandle standardOutput,
                SafeFileHandle standardError) => Duplicate(null, standardOutput, standardError);

            private static InheritableStandardHandles Duplicate(SafeHandle? stdin, SafeHandle stdout, SafeHandle stderr)
            {
                SafeFileHandle? ownedStandardInput = null, ownedStandardOutput = null, ownedStandardError = null;
                try
                {
                    if (stdin is not null) ownedStandardInput = DuplicateForChild(stdin);
                    ownedStandardOutput = DuplicateForChild(stdout);
                    ownedStandardError = DuplicateForChild(stderr);
                    var input = ownedStandardInput?.DangerousGetHandle() ?? IntPtr.Zero;
                    var output = ownedStandardOutput.DangerousGetHandle();
                    var error = ownedStandardError.DangerousGetHandle();
                    return new InheritableStandardHandles(
                        input,
                        output,
                        error,
                        input == IntPtr.Zero ? [output, error] : [input, output, error],
                        ownedStandardInput,
                        ownedStandardOutput,
                        ownedStandardError);
                }
                catch
                {
                    ownedStandardInput?.Dispose();
                    ownedStandardOutput?.Dispose();
                    ownedStandardError?.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                _ownedStandardInput?.Dispose();
                _ownedStandardOutput?.Dispose();
                _ownedStandardError?.Dispose();
            }

            private static SafeFileHandle DuplicateForChild(SafeHandle source)
            {
                var addedRef = false;
                try
                {
                    source.DangerousAddRef(ref addedRef);
                    var currentProcess = GetCurrentProcess();
                    if (!DuplicateHandle(
                            currentProcess,
                            source.DangerousGetHandle(),
                            currentProcess,
                            out var duplicate,
                            0,
                            false,
                            DuplicateSameAccess) ||
                        duplicate.IsInvalid)
                    {
                        var nativeErrorCode = Marshal.GetLastWin32Error();
                        duplicate?.Dispose();
                        throw new Win32Exception(
                            nativeErrorCode,
                            "Failed to duplicate an owned-process capture handle for inheritance.");
                    }

                    return duplicate;
                }
                finally
                {
                    if (addedRef)
                    {
                        source.DangerousRelease();
                    }
                }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(IntPtr handle);

        public static string CaptureAssignmentFailureEvidence(SafeFileHandle ownedJob, Process candidate)
        {
            var parts = new List<string>
            {
                CaptureProbe(
                    "candidate_has_exited=unknown; candidate_exit_code",
                    () => CaptureCandidateExit(candidate)),
                CaptureProbe("owner_in_job", () =>
                {
                using var owner = Process.GetCurrentProcess();
                    return CaptureMembership("owner_in_job", owner.Handle, IntPtr.Zero);
                }),
                CaptureProbe(
                    "candidate_in_job",
                    () => CaptureMembership("candidate_in_job", candidate.Handle, IntPtr.Zero)),
                CaptureProbe("candidate_in_owned_job", () =>
                {
                var addedRef = false;
                try
                {
                    ownedJob.DangerousAddRef(ref addedRef);
                        return CaptureMembership(
                        "candidate_in_owned_job",
                        candidate.Handle,
                            ownedJob.DangerousGetHandle());
                }
                finally
                {
                    if (addedRef)
                    {
                        ownedJob.DangerousRelease();
                    }
                }
                }),
                CaptureProbe(
                    "owner_job_limit_flags",
                    () => CaptureJobFlags("owner_job_limit_flags", IntPtr.Zero, JobObjectExtendedLimitInformation)),
                CaptureProbe(
                    "owner_job_ui_restrictions",
                    () => CaptureJobFlags("owner_job_ui_restrictions", IntPtr.Zero, JobObjectBasicUiRestrictions)),
                CaptureProbe("owned_job_limit_flags", () => CaptureOwnedJobFlags(ownedJob)),
                CaptureProbe(
                    "owned_job_ui_restrictions",
                    () => CaptureOwnedJobFlags(
                        ownedJob,
                        "owned_job_ui_restrictions",
                        JobObjectBasicUiRestrictions))
            };

            return string.Join("; ", parts);
        }

        private static string CaptureLaunchFailureEvidence(SafeFileHandle ownedJob)
        {
            var parts = new List<string>
            {
                CaptureProbe("owner_in_job", () =>
                {
                    using var owner = Process.GetCurrentProcess();
                    return CaptureMembership("owner_in_job", owner.Handle, IntPtr.Zero);
                }),
                CaptureProbe(
                    "owner_job_limit_flags",
                    () => CaptureJobFlags("owner_job_limit_flags", IntPtr.Zero, JobObjectExtendedLimitInformation)),
                CaptureProbe(
                    "owner_job_ui_restrictions",
                    () => CaptureJobFlags("owner_job_ui_restrictions", IntPtr.Zero, JobObjectBasicUiRestrictions)),
                CaptureProbe(
                    "owned_job_limit_flags",
                    () => CaptureOwnedJobFlags(
                        ownedJob,
                        "owned_job_limit_flags",
                        JobObjectExtendedLimitInformation)),
                CaptureProbe(
                    "owned_job_ui_restrictions",
                    () => CaptureOwnedJobFlags(
                        ownedJob,
                        "owned_job_ui_restrictions",
                        JobObjectBasicUiRestrictions))
            };

            return string.Join("; ", parts);
        }

        private static string CaptureProbe(string name, Func<string> probe)
        {
            try
            {
                return probe();
            }
            catch (Exception ex)
            {
                return $"{name}=unknown(probe_exception={ex.GetType().Name}:{Sanitize(ex.Message)})";
            }
        }

        private static string CaptureCandidateExit(Process candidate)
        {
            try
            {
                if (!candidate.HasExited)
                {
                    return "candidate_has_exited=false; candidate_exit_code=not-applicable";
                }

                return $"candidate_has_exited=true; candidate_exit_code={candidate.ExitCode}";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                return $"candidate_has_exited=unknown; candidate_exit_code=unknown({ex.GetType().Name})";
            }
        }

        private static string CaptureMembership(string name, IntPtr process, IntPtr job)
        {
            if (IsProcessInJob(process, job, out var result))
            {
                return $"{name}={result.ToString().ToLowerInvariant()}";
            }

            var error = Marshal.GetLastWin32Error();
            return $"{name}=unknown(native_error_code={error})";
        }

        private static string CaptureJobFlags(string name, IntPtr job, int infoClass)
        {
            if (infoClass == JobObjectExtendedLimitInformation)
            {
                return TryQuery(job, infoClass, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION extended, out var error)
                    ? $"{name}=0x{extended.BasicLimitInformation.LimitFlags:x8}"
                    : $"{name}=unknown(native_error_code={error})";
            }

            return TryQuery(job, infoClass, out JOBOBJECT_BASIC_UI_RESTRICTIONS ui, out var uiError)
                ? $"{name}=0x{ui.UIRestrictionsClass:x8}"
                : $"{name}=unknown(native_error_code={uiError})";
        }

        private static string CaptureOwnedJobFlags(SafeFileHandle job) =>
            CaptureOwnedJobFlags(job, "owned_job_limit_flags", JobObjectExtendedLimitInformation);

        private static string CaptureOwnedJobFlags(SafeFileHandle job, string name, int infoClass)
        {
            var addedRef = false;
            try
            {
                job.DangerousAddRef(ref addedRef);
                return CaptureJobFlags(name, job.DangerousGetHandle(), infoClass);
            }
            catch (ObjectDisposedException)
            {
                return $"{name}=unknown(ObjectDisposedException)";
            }
            finally
            {
                if (addedRef)
                {
                    job.DangerousRelease();
                }
            }
        }

        private static bool TryQuery<T>(IntPtr job, int infoClass, out T value, out int error)
            where T : struct
        {
            value = default;
            error = 0;
            var length = Marshal.SizeOf<T>();
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!QueryInformationJobObject(job, infoClass, buffer, (uint)length, IntPtr.Zero))
                {
                    error = Marshal.GetLastWin32Error();
                    return false;
                }

                value = Marshal.PtrToStructure<T>(buffer);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static string BuildCommandLine(ProcessStartInfo startInfo)
        {
            var commandLine = new StringBuilder(QuoteCommandArgument(startInfo.FileName));
            if (startInfo.ArgumentList.Count > 0)
            {
                foreach (var argument in startInfo.ArgumentList)
                {
                    commandLine.Append(' ');
                    commandLine.Append(QuoteCommandArgument(argument));
                }
            }
            else if (!string.IsNullOrWhiteSpace(startInfo.Arguments))
            {
                commandLine.Append(' ');
                commandLine.Append(startInfo.Arguments);
            }

            return commandLine.ToString();
        }

        private static string BuildEnvironmentBlock(IDictionary<string, string?> environment)
        {
            var builder = new StringBuilder();
            foreach (var pair in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append(pair.Key);
                builder.Append('=');
                builder.Append(pair.Value);
                builder.Append('\0');
            }

            builder.Append('\0');
            return builder.ToString();
        }

        private static string Sanitize(string value) =>
            value.Replace('\r', ' ').Replace('\n', ' ').Trim();

        public static SafeFileHandle CreateKillOnCloseJob(bool allowBreakaway = true, string? name = null)
        {
            var handle = name is null
                ? CreateJobObjectW(IntPtr.Zero, null)
                : CreateJobObjectW(IntPtr.Zero, name);
            return ConfigureJob(handle, Marshal.GetLastWin32Error(), name, allowBreakaway, killOnClose: true);
        }

        internal static SafeFileHandle CreateAccountingJob(string name)
        {
            var handle = CreateJobObjectW(IntPtr.Zero, name);
            return ConfigureJob(handle, Marshal.GetLastWin32Error(), name, allowBreakaway: true, killOnClose: false);
        }

        private static SafeFileHandle ConfigureJob(SafeFileHandle handle, int creationError, string? name,
            bool allowBreakaway, bool killOnClose)
        {
            if (name is not null && creationError == 183)
            {
                handle.Dispose();
                throw new Win32Exception(creationError, "Owned job name is already in use.");
            }
            if (handle.IsInvalid)
            {
                throw new Win32Exception(creationError, "Failed to create owned job object.");
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = (killOnClose ? JobObjectLimitKillOnJobClose : 0) |
                        (allowBreakaway ? JobObjectLimitBreakawayOk : 0)
                }
            };

            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, buffer, (uint)length))
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error, "Failed to configure owned job object.");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return handle;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            SafeFileHandle hJob,
            int jobObjectInfoClass,
            IntPtr lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(
            IntPtr hJob,
            int jobObjectInfoClass,
            IntPtr lpJobObjectInfo,
            uint cbJobObjectInfoLength,
            IntPtr lpReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(SafeFileHandle thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(
            IntPtr processHandle,
            IntPtr jobHandle,
            [MarshalAs(UnmanagedType.Bool)] out bool result);

        internal static bool Contains(SafeProcessHandle process, SafeFileHandle job) =>
            IsProcessInJob(process.DangerousGetHandle(), job.DangerousGetHandle(), out var member) && member;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            ref SECURITY_ATTRIBUTES lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(
            IntPtr hSourceProcessHandle,
            IntPtr hSourceHandle,
            IntPtr hTargetProcessHandle,
            out SafeFileHandle lpTargetHandle,
            uint dwDesiredAccess,
            bool bInheritHandle,
            uint dwOptions);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(SafeFileHandle hJob, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeFileHandle processHandle, out uint exitCode);

        public static bool TryDuplicateCurrentProcessHandle(SafeFileHandle job, out SafeFileHandle duplicate)
        {
            duplicate = new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
            if (job.IsClosed || job.IsInvalid)
            {
                return false;
            }

            var addedRef = false;
            try
            {
                job.DangerousAddRef(ref addedRef);
                var currentProcess = GetCurrentProcess();
                return DuplicateHandle(
                    currentProcess,
                    job.DangerousGetHandle(),
                    currentProcess,
                    out duplicate,
                    0,
                    false,
                    DuplicateSameAccess) &&
                    !duplicate.IsInvalid;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (addedRef)
                {
                    job.DangerousRelease();
                }
            }
        }

        public static bool TryTerminate(SafeFileHandle job) =>
            !job.IsClosed && !job.IsInvalid && TerminateJobObject(job, 1);

        public static bool TryDisableKillOnClose(SafeFileHandle job)
        {
            if (!TryQuery(job, JobObjectExtendedLimitInformation, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION info))
            {
                return false;
            }

            if ((info.BasicLimitInformation.LimitFlags & JobObjectLimitKillOnJobClose) == 0)
            {
                return true;
            }

            info.BasicLimitInformation.LimitFlags &= ~JobObjectLimitKillOnJobClose;
            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                return SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public static bool TryGetActiveProcessCount(SafeFileHandle job, out uint activeProcessCount)
        {
            activeProcessCount = 0;
            if (job.IsClosed || job.IsInvalid)
            {
                return false;
            }

            if (!TryQuery(job, JobObjectBasicAccountingInformation, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION basic))
            {
                return false;
            }

            activeProcessCount = basic.ActiveProcesses;
            return true;
        }

        internal static bool TryGetTotalProcesses(SafeFileHandle job, out uint totalProcesses)
        {
            totalProcesses = 0;
            if (job.IsClosed || job.IsInvalid ||
                !TryQuery(job, JobObjectBasicAccountingInformation, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION basic))
                return false;
            totalProcesses = basic.TotalProcesses;
            return true;
        }

        internal static bool TryReadBasicAccounting(SafeFileHandle job, out GateJobImageAccounting.JobTotals totals)
        {
            totals = default;
            if (job.IsClosed || job.IsInvalid ||
                !TryQuery(job, JobObjectBasicAccountingInformation, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION basic))
                return false;
            totals = new(basic.TotalUserTime, basic.TotalKernelTime, basic.TotalProcesses);
            return true;
        }

        public static bool TryGetActiveProcessIds(SafeFileHandle job, out IReadOnlyList<int> processIds)
        {
            processIds = [];
            if (job.IsClosed || job.IsInvalid)
            {
                return false;
            }

            var capacity = 16;
            while (capacity <= 4096)
            {
                var result = TryQueryProcessIdList(job, capacity, out processIds, out var error);
                if (result)
                {
                    return true;
                }

                if (error != ErrorMoreData)
                {
                    return false;
                }

                capacity *= 2;
            }

            return false;
        }

        public static bool TryReadAccounting(SafeFileHandle job, out WorkerProcessJobAccounting accounting)
        {
            accounting = WorkerProcessJobAccounting.Empty;
            if (job.IsClosed || job.IsInvalid)
            {
                return false;
            }

            if (!TryQuery(job, JobObjectBasicAccountingInformation, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION basic) ||
                !TryQuery(job, JobObjectExtendedLimitInformation, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION extended))
            {
                return false;
            }

            var times = JobAccountingTimeConverter.Convert(basic.TotalUserTime, basic.TotalKernelTime);
            var ioBytes = SaturatingAdd(
                SaturatingAdd(extended.IoInfo.ReadTransferCount, extended.IoInfo.WriteTransferCount),
                extended.IoInfo.OtherTransferCount);
            accounting = new WorkerProcessJobAccounting(
                times.CpuMilliseconds,
                ToInt64(extended.PeakJobMemoryUsed),
                ToInt64(ioBytes),
                KernelMilliseconds: times.KernelMilliseconds);
            return true;
        }

        private static bool TryQuery<T>(SafeFileHandle job, int infoClass, out T value)
            where T : struct
        {
            value = default;
            var addedRef = false;
            var length = Marshal.SizeOf<T>();
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (job.IsClosed || job.IsInvalid)
                {
                    return false;
                }

                try
                {
                    job.DangerousAddRef(ref addedRef);
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                if (!QueryInformationJobObject(job.DangerousGetHandle(), infoClass, buffer, (uint)length, IntPtr.Zero))
                {
                    return false;
                }

                value = Marshal.PtrToStructure<T>(buffer);
                return true;
            }
            finally
            {
                if (addedRef)
                {
                    job.DangerousRelease();
                }

                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool TryQueryProcessIdList(
            SafeFileHandle job,
            int capacity,
            out IReadOnlyList<int> processIds,
            out int error)
        {
            processIds = [];
            error = 0;
            var addedRef = false;
            var length = 8 + (capacity * IntPtr.Size);
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (job.IsClosed || job.IsInvalid)
                {
                    return false;
                }

                try
                {
                    job.DangerousAddRef(ref addedRef);
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                if (!QueryInformationJobObject(job.DangerousGetHandle(), JobObjectBasicProcessIdList, buffer, (uint)length, IntPtr.Zero))
                {
                    error = Marshal.GetLastWin32Error();
                    return false;
                }

                var numberOfAssignedProcesses = Marshal.ReadInt32(buffer);
                var numberOfProcessIdsInList = Marshal.ReadInt32(buffer, 4);
                var count = Math.Min(Math.Min(numberOfAssignedProcesses, numberOfProcessIdsInList), capacity);
                var ids = new List<int>(count);
                for (var i = 0; i < count; i++)
                {
                    var rawPid = Marshal.ReadIntPtr(buffer, 8 + (i * IntPtr.Size)).ToInt64();
                    if (rawPid > 0 && rawPid <= int.MaxValue)
                    {
                        ids.Add((int)rawPid);
                    }
                }

                processIds = ids.Distinct().ToArray();
                return true;
            }
            finally
            {
                if (addedRef)
                {
                    job.DangerousRelease();
                }

                Marshal.FreeHGlobal(buffer);
            }
        }

        private static ulong SaturatingAdd(ulong left, ulong right)
        {
            var result = left + right;
            return result < left ? ulong.MaxValue : result;
        }

        private static long ToInt64(UIntPtr value) => ToInt64(value.ToUInt64());

        private static long ToInt64(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
        {
            public uint UIRestrictionsClass;
        }

        public sealed record WindowsSuspendedProcess(
            Process Process,
            SafeFileHandle ProcessHandle,
            SafeFileHandle InitialThread);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static class UnixProcessGroups
    {
        public const int SigTerm = 15;
        public const int SigKill = 9;

        public static bool TrySetProcessGroup(int processId, int processGroupId)
        {
            try
            {
                return setpgid(processId, processGroupId) == 0;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryKillProcessGroup(int processGroupId, int signal)
        {
            try
            {
                return kill(-processGroupId, signal) == 0;
            }
            catch
            {
                return false;
            }
        }

        public static IReadOnlyList<int> ListLiveProcessGroupMembers(int processGroupId)
        {
            if (processGroupId <= 0)
            {
                return [];
            }

            var members = new List<int>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    int processId;
                    try
                    {
                        processId = process.Id;
                    }
                    catch
                    {
                        continue;
                    }

                    if (!IsProcessRunning(processId) ||
                        !TryGetProcessGroupId(processId, out var candidateProcessGroupId) ||
                        candidateProcessGroupId != processGroupId)
                    {
                        continue;
                    }

                    members.Add(processId);
                }
            }

            return members
                .Distinct()
                .OrderBy(processId => processId)
                .ToArray();
        }

        private static bool TryGetProcessGroupId(int processId, out int processGroupId)
        {
            processGroupId = 0;
            try
            {
                var result = getpgid(processId);
                if (result <= 0)
                {
                    return false;
                }

                processGroupId = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int setpgid(int pid, int pgid);

        [DllImport("libc", SetLastError = true)]
        private static extern int kill(int pid, int sig);

        [DllImport("libc", SetLastError = true)]
        private static extern int getpgid(int pid);
    }
}

internal sealed class OwnedProcessAttachmentException : Win32Exception
{
    public OwnedProcessAttachmentException(int nativeErrorCode, string operationMessage, string jobEvidence)
        : base(nativeErrorCode, operationMessage)
    {
        OperationMessage = operationMessage;
        JobEvidence = jobEvidence;
    }

    public string OperationMessage { get; }
    public string JobEvidence { get; }
}

internal sealed class OwnedProcessLaunchException : Win32Exception
{
    public OwnedProcessLaunchException(int nativeErrorCode, string operationMessage, string jobEvidence)
        : base(nativeErrorCode, ComposeMessage(nativeErrorCode, operationMessage, jobEvidence))
    {
        OperationMessage = operationMessage;
        JobEvidence = jobEvidence;
    }

    public string OperationMessage { get; }
    public string JobEvidence { get; }

    // The native error code and job evidence are captured at the throw site but only Message is
    // serialised into a TRX, so without this a launch failure is unattributable from its artifact.
    private static string ComposeMessage(int nativeErrorCode, string operationMessage, string jobEvidence)
    {
        var evidence = string.IsNullOrWhiteSpace(jobEvidence) ? "none" : jobEvidence.Trim();
        if (evidence.Length > 400)
        {
            evidence = evidence[..400];
        }

        return $"{operationMessage} nativeErrorCode={nativeErrorCode} (0x{nativeErrorCode:X8}); jobEvidence={evidence}";
    }
}
