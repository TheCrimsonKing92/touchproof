using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneTimeoutStackCapture
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly AsyncLocal<Inputs?> TestInputs = new();
    private static readonly Regex CommandToken = new("\"([^\"]+)\"|([^\\s\"]+)");

    internal sealed record Inputs(
        Func<string?>? ResolveStack = null,
        Func<string?>? ResolveDump = null,
        TimeProvider? Clock = null,
        Action<HandleListLaunchedProcess>? ToolStarted = null,
        Func<int, string[]>? StackArguments = null);

    internal sealed class CheckTiming(AcceptanceProcessRequest request)
    {
        private readonly long _startedAt = request.ElapsedClock.GetTimestamp();

        internal AcceptanceLaneTimeoutStacks? Stacks { get; private set; }

        internal TimeSpan GetElapsed() => WithoutCapture(request.ElapsedClock.GetElapsedTime(_startedAt), Stacks);

        internal async Task CaptureAndTerminateAsync(
            RegisteredOwnedProcess process,
            SpawnProcessIdentity? directIdentity,
            string[] arguments,
            bool checkTimedOut,
            CaptureLimitStop captureLimitStop,
            CancellationToken cancellationToken)
        {
            if (checkTimedOut && request.CaptureTestHostStacks && !captureLimitStop.Stopped)
            {
                if (request.SuppressDiagnosticCaptures)
                    Stacks = new("suppressed", []);
                else
                    await CaptureAsync(directIdentity ?? process.Identity, arguments, captureLimitStop, cancellationToken)
                        .ConfigureAwait(false);
            }
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
        }

        private async Task CaptureAsync(SpawnProcessIdentity? root, string[] arguments, CaptureLimitStop captureLimitStop,
            CancellationToken cancellationToken)
        {
            var startedAt = request.ElapsedClock.GetTimestamp();
            var attemptDirectory = request.HeartbeatContext?.AttemptIdentity?.ResultsPrefix ?? request.AttemptResultsPrefix;
            AcceptanceLaneTimeoutStacks report;
            if (root is null)
                report = new("pid-unknown", []);
            else if (string.IsNullOrWhiteSpace(attemptDirectory))
                report = new("output-directory-unavailable", []);
            else
            {
                if (!captureLimitStop.TrySelectTimeout()) return;

                try
                {
                    report = await AcceptanceLaneTimeoutStackCapture.CaptureAsync(root, arguments, attemptDirectory,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    report = new("collection-failed:" + ex.GetType().Name, []);
                }
            }
            Stacks = report with { Elapsed = request.ElapsedClock.GetElapsedTime(startedAt) };
        }
    }

    internal static TimeSpan WithoutCapture(TimeSpan elapsed, AcceptanceLaneTimeoutStacks? stacks) =>
        stacks is null ? elapsed : TimeSpan.FromTicks(Math.Max(0, (elapsed - stacks.Elapsed).Ticks));

    internal static IDisposable PushInputsForTests(Inputs inputs)
    {
        var previous = TestInputs.Value;
        TestInputs.Value = inputs;
        return new RestoreInputs(previous);
    }

    private static async Task<AcceptanceLaneTimeoutStacks> CaptureAsync(
        SpawnProcessIdentity root, string[] arguments, string attemptDirectory, CancellationToken cancellationToken)
    {
        var inputs = TestInputs.Value ?? new();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var deadline = Task.Delay(Deadline, inputs.Clock ?? TimeProvider.System, token);
        var snapshot = new AcceptanceLaneTimeoutStacks(null, []);
        var capture = Task.Run(async () =>
        {
            try
            {
                return await CaptureCoreAsync(root, arguments, attemptDirectory, inputs,
                    result => Volatile.Write(ref snapshot, result), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Volatile.Read(ref snapshot) with { UnavailableReason = "collection-failed:" + ex.GetType().Name };
            }
        });
        try
        {
            var first = await Task.WhenAny(deadline, capture).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (first == capture) return await capture.ConfigureAwait(false);
            return Volatile.Read(ref snapshot) with { UnavailableReason = "deadline-expired" };
        }
        finally
        {
            // Cancelling a live tool requests job termination before returning to lane cleanup.
            try { stop.Cancel(); }
            catch (AggregateException) { /* The diagnostic result has already been selected. */ }
            _ = capture.ContinueWith(task =>
            {
                _ = task.Exception;
                stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task<AcceptanceLaneTimeoutStacks> CaptureCoreAsync(
        SpawnProcessIdentity root, string[] arguments, string attemptDirectory, Inputs inputs,
        Action<AcceptanceLaneTimeoutStacks> publish, CancellationToken stop)
    {
        using var rootProcess = OpenVerified(root, out var reason);
        if (rootProcess is null) return new(reason, []);

        var stack = (inputs.ResolveStack ?? DotnetDiagnosticTool.ResolveStack)();
        string? dump = null;
        if (stack is null)
        {
            dump = (inputs.ResolveDump ?? DotnetDiagnosticTool.ResolveDump)();
            if (dump is null) return new("tool-missing", []);
        }

        stop.ThrowIfCancellationRequested();
        var records = AcceptanceLaneStallTreeSnapshot.Walk(root.ProcessId);
        var rootRecord = records[0];
        if (rootRecord.StartedAt != root.StartedAt || !SamePath(rootRecord.ExecutablePath, root.ImagePath))
            return new(rootProcess.HasExited ? "process-exited" : "identity-mismatch", []);

        var owned = new Dictionary<int, DateTimeOffset> { [root.ProcessId] = root.StartedAt };
        var hostAssembly = ManagedEntryArgument(arguments);
        var expectedAppHost = hostAssembly is null ? Path.GetFileName(arguments[0]) : null;
        var hosts = new List<ProcessInspectionRecord>();
        foreach (var record in records)
        {
            stop.ThrowIfCancellationRequested();
            if (record.ProcessId != root.ProcessId)
            {
                if (record.StartedAt is not { } started || !owned.TryGetValue(record.ParentProcessId, out var parentStarted) || started <= parentStarted)
                    continue;
                owned.Add(record.ProcessId, started);
            }
            if (IsTestHost(record, hostAssembly, expectedAppHost)) hosts.Add(record);
        }
        if (hosts.Count == 0) return new(rootProcess.HasExited ? "process-exited" : "pid-unknown", []);

        var output = Path.Combine(attemptDirectory, "timeout-stacks");
        try { Directory.CreateDirectory(output); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("output-directory-unavailable", []);
        }

        var reports = new List<AcceptanceLaneProcessStacks>();
        var truncated = hosts.Count > AcceptanceLaneStallTreeSnapshot.ProcessCap;
        var result = new AcceptanceLaneTimeoutStacks(null, [], truncated);
        foreach (var host in hosts.OrderBy(h => h.ProcessId == root.ProcessId ? 0 : 1).ThenBy(h => h.ProcessId)
                     .Take(AcceptanceLaneStallTreeSnapshot.ProcessCap))
        {
            stop.ThrowIfCancellationRequested();
            var report = new AcceptanceLaneProcessStacks(host.ProcessId, host.StartedAt!.Value, "identity-mismatch");
            try
            {
                report = await CaptureHostAsync(host, report, result.Processes.Sum(p => p.DisplayedThreadCount)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report = report with { Status = "collection-failed:" + ex.GetType().Name };
            }
            reports.Add(report);
            PublishReports(reports);
        }
        return result;

        async Task<AcceptanceLaneProcessStacks> CaptureHostAsync(
            ProcessInspectionRecord host, AcceptanceLaneProcessStacks report, int threadsDisplayed)
        {
            if (host.ExecutablePath is null) return report;
            var identity = new SpawnProcessIdentity(host.ProcessId, report.StartedAt, host.ExecutablePath);
            var stem = Path.Combine(output, $"{host.ProcessId}-{Guid.NewGuid():N}");
            var status = "tool-missing";
            if (stack is not null)
            {
                using var verified = OpenVerified(identity, out var unavailable);
                if (verified is null) return report with { Status = unavailable! };
                var response = await DotnetDiagnosticTool.RunAsync(stack,
                    inputs.StackArguments?.Invoke(host.ProcessId) ?? DotnetDiagnosticTool.StackReportArguments(host.ProcessId), stop,
                    retainReport: true, started: inputs.ToolStarted).ConfigureAwait(false);
                var incomplete = response.OutputTruncated || response.ExitCode != 0;
                var stackText = AcceptanceLaneStackReport.StackText(response.Output, incomplete, stop);
                if (stackText.Length != 0)
                {
                    var path = stem + ".stacks.txt";
                    await File.WriteAllTextAsync(path, stackText, stop).ConfigureAwait(false);
                    var saved = report with { StackPath = path, Status = "analysis-incomplete", Truncated = true };
                    PublishReports([.. reports, saved]);
                    try
                    {
                        return AcceptanceLaneStackReport.Parse(saved, stackText, incomplete,
                            AcceptanceLaneStackReport.LaneThreadLimit - threadsDisplayed, stop);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return saved with { Status = "analysis-failed:" + ex.GetType().Name };
                    }
                }
                status = verified.HasExited ? "process-exited" : $"collection-failed:exit={response.ExitCode}";
            }

            dump ??= (inputs.ResolveDump ?? DotnetDiagnosticTool.ResolveDump)();
            if (dump is null) return report with { Status = status };
            using var dumpTarget = OpenVerified(identity, out var dumpUnavailable);
            if (dumpTarget is null) return report with { Status = dumpUnavailable! };
            // Heap artifacts remain in the attempt directory. Only their availability enters the result.
            var heap = stem + ".dmp";
            var collected = await DotnetDiagnosticTool.RunAsync(dump, DotnetDiagnosticTool.HeapCollectArguments(host.ProcessId, heap),
                stop, started: inputs.ToolStarted).ConfigureAwait(false);
            return collected.ExitCode == 0 && File.Exists(heap)
                ? report with { Status = status, LocalHeapCaptured = true }
                : report with { Status = $"collection-failed:exit={collected.ExitCode}" };
        }

        void PublishReports(IReadOnlyList<AcceptanceLaneProcessStacks> current)
        {
            result = AcceptanceLaneStackReport.BoundRecord(new(null, current.ToArray(),
                truncated || current.Any(p => p.Truncated)));
            publish(result);
        }
    }

    private static Process? OpenVerified(SpawnProcessIdentity identity, out string? reason)
    {
        Process? process = null;
        reason = "identity-mismatch";
        try
        {
            process = Process.GetProcessById(identity.ProcessId);
            // Keeping this handle open pins the process identity while the tool uses the PID.
            var read = WindowsNativeProcessInspection.ReadLifecycleIdentity(identity.ProcessId, process.SafeHandle);
            if (process.HasExited || read.Status == ProcessInspectionStatus.Exited) reason = "process-exited";
            else if (read.Status == ProcessInspectionStatus.Available && read.StartedAt == identity.StartedAt &&
                     SamePath(read.ExecutablePath, identity.ImagePath))
            {
                reason = null;
                return process;
            }
        }
        catch (ArgumentException) { reason = "process-exited"; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 87) { reason = "process-exited"; }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
        finally { if (reason is not null) process?.Dispose(); }
        return null;
    }

    private static bool IsTestHost(ProcessInspectionRecord record, string? hostAssembly, string? appHost)
    {
        var image = Path.GetFileName(record.ExecutablePath);
        if (string.Equals(image, "testhost.exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(image, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return appHost is not null && !string.Equals(appHost, "dotnet", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(image, appHost, StringComparison.OrdinalIgnoreCase);
        if (record.CommandLine is null) return false;

        var arguments = CommandToken.Matches(record.CommandLine).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value).ToArray();
        var entry = ManagedEntryArgument(arguments);
        return entry is not null && (string.Equals(Path.GetFileName(entry), "testhost.dll", StringComparison.OrdinalIgnoreCase) ||
            SamePath(entry, hostAssembly));
    }

    private static string? ManagedEntryArgument(string[] arguments)
    {
        if (arguments.Length < 2 || !string.Equals(Path.GetFileNameWithoutExtension(arguments[0]), "dotnet", StringComparison.OrdinalIgnoreCase)) return null;
        var index = arguments[1] == "exec" ? 2 : 1;
        while (index + 1 < arguments.Length && arguments[index] is "--depsfile" or "--runtimeconfig" or "--additionalprobingpath") index += 2;
        return index < arguments.Length && arguments[index].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? arguments[index] : null;
    }

    private static bool SamePath(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed class RestoreInputs(Inputs? previous) : IDisposable
    {
        public void Dispose() => TestInputs.Value = previous;
    }
}
