using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceProcessRunner.ProcessInvokerAccess;

internal static class AcceptanceCheckProcessInvoker
{
    internal static async Task<CommandResult> RunAsync(
        string[] arguments,
        string workingDirectory,
        TimeSpan commandTimeout,
        bool forceUtf8ConsoleOutput,
        CancellationToken cancellationToken,
        CancellationToken timeoutSignal,
        Func<Process, SpawnProcessIdentityReadResult>? registrationIdentityReader,
        AcceptanceProcessRequest request,
        Func<Task<CaptureLimitResult>, Action?, Task<CaptureLimitResult>>? interceptStdoutDrainForTests = null)
    {
        var commandIdentityObserver = request.CommandIdentityObserver;
        var heartbeatContext = request.HeartbeatContext;
        var progressSink = request.ProgressSink;
        var engineSettings = request.EngineSettings;
        var attemptResultsPrefix = request.AttemptResultsPrefix;
        var heartbeatInterval = request.HeartbeatInterval;
        var progressInterval = request.ProgressInterval;
        var capturePublicationInterval = request.CapturePublicationInterval;
        var stopOnCaptureLimit = request.StopOnCaptureLimit;
        var keepCaptureFiles = request.SuppressDiagnosticCaptures ? false : request.KeepCaptureFiles;
        var resumeObserver = request.ResumeObserver;
        engineSettings ??= new AcceptanceGateEngineSettings();
        // Own the capture file offsets in this process. The
        // drain keeps consuming after the cap so a noisy child cannot block or grow the files.
        var (stdoutPath, stderrPath) = AcceptanceCaptureDrain.CreateCaptureFilePaths();
        using var captureLimitStop = new CaptureLimitStop(stopOnCaptureLimit);
        var commandLine = string.Join(' ', arguments.Select(QuoteForDisplay));
        var timedOut = false;
        var onCaptureLimitReached = request.ObserveCaptureLimit(stdoutPath, stderrPath, captureLimitStop.OnLimitReached);
        using var laneStall = AcceptanceLaneStallMonitor.ForHeartbeat(heartbeatContext, TimeProvider.System, AcceptanceLaneResultsDirectory.ProbeFor(arguments));
        var timing = new AcceptanceLaneTimeoutStackCapture.CheckTiming(request);
        CancellationTokenSource? heartbeatCts = null;
        Task? heartbeatTask = null;
        GateHeartbeatRuntime? heartbeat = null;
        var keepOutputFiles = false;
        var stdoutPipeName = OperatingSystem.IsWindows() ? $"mcg-acc-{Guid.NewGuid():N}-out" : null;
        var stderrPipeName = OperatingSystem.IsWindows() ? $"mcg-acc-{Guid.NewGuid():N}-err" : null;
        var startInfo = AcceptanceShellProcessStartInfo.ForCheck(
            arguments,
            workingDirectory,
            stdoutPipeName is null ? null : $@"\\.\pipe\{stdoutPipeName}",
            stderrPipeName is null ? null : $@"\\.\pipe\{stderrPipeName}",
            forceUtf8ConsoleOutput,
            request,
            out var resolvedCommandPath);
        CancellationTokenSource? captureDrainCts = null;
        Task<CaptureLimitResult>[]? captureDrains = null;
        Stream[]? captureSources = null;
        RegisteredOwnedProcess? process = null;
        SpawnProcessIdentity? directCommandIdentity = null;
        AcceptanceCommandProcessIdentityTracker? commandIdentityTracker = null;
        var heartbeatFinalized = false;
        var registrationReleased = false;
        var processDisposed = false;
        var directLaunch = OperatingSystem.IsWindows() &&
            stdoutPipeName is not null && stderrPipeName is not null &&
            !string.Equals(startInfo.FileName, "cmd.exe", StringComparison.OrdinalIgnoreCase);
        var directStartInfo = directLaunch ? startInfo : null;
        var replayLaunch = GateReplayReceipt.CaptureLaunch(request, startInfo, directLaunch, arguments);
        int? startedProcessId = null;
        int? completedProcessId = null;
        DateTimeOffset? completedProcessStartedAt = null;
        WorkerProcessJobAccounting? accounting = null;
        GateJobImageAccounting.LaunchScope? imageAccounting = null;
        CommandResult result;
        OperationCanceledException? callerCancellation = null;
        try
        {
            captureDrainCts = new CancellationTokenSource();
            Task[]? captureConnections = null;
            void BeginOwnedCapture()
            {
                var stdoutPipe = GoalAcceptanceVerifierCaptureCustody.CreateCapturePipe(stdoutPipeName!);
                var stderrPipe = GoalAcceptanceVerifierCaptureCustody.CreateCapturePipe(stderrPipeName!);
                captureSources = [stdoutPipe, stderrPipe];
                var stdoutConnection = stdoutPipe.WaitForConnectionAsync(captureDrainCts.Token);
                var stderrConnection = stderrPipe.WaitForConnectionAsync(captureDrainCts.Token);
                captureConnections = [stdoutConnection, stderrConnection];
                // Begin accepting and draining before process start. The test-only legacy
                // start-then-attach control waits for the child to exit inside
                // StartAcceptanceProcess; delaying the drains until that method returned could
                // fill the named-pipe buffer and deadlock the child before the expected attach
                // failure was observed.
                captureDrains =
                [
                    GoalAcceptanceVerifierCaptureCustody.ConnectAndDrainCappedCaptureAsync(
                        stdoutPipe,
                        stdoutConnection,
                        stdoutPath,
                        engineSettings.OutputCaptureLimitBytes,
                        () => DateTimeOffset.UtcNow,
                        onLimitReached: onCaptureLimitReached,
                        captureDrainCts.Token, capturePublicationInterval),
                    GoalAcceptanceVerifierCaptureCustody.ConnectAndDrainCappedCaptureAsync(
                        stderrPipe,
                        stderrConnection,
                        stderrPath,
                        engineSettings.OutputCaptureLimitBytes,
                        () => DateTimeOffset.UtcNow,
                        onLimitReached: onCaptureLimitReached,
                        captureDrainCts.Token, capturePublicationInterval)
                ];
            }
            if (stdoutPipeName is not null && stderrPipeName is not null) BeginOwnedCapture();
            var requestOwnConsole = forceUtf8ConsoleOutput || AcceptanceSdkConsoleRule.RequiresOwnConsole(arguments);
            try
            {
                using var scope = imageAccounting = GateJobImageAccounting.BeginScope();
                process = StartAcceptanceProcess(
                    startInfo, workingDirectory, registrationIdentityReader, requestOwnConsole,
                    directStartInfo,
                    stdoutPipeName is null ? null : $@"\\.\pipe\{stdoutPipeName}",
                    stderrPipeName is null ? null : $@"\\.\pipe\{stderrPipeName}",
                    directLaunch ? id =>
                    {
                        // The owned root is still suspended, so its PID cannot be recycled
                        // and even a short-lived command has an identity without a registry.
                        using var child = Process.GetProcessById(id);
                        var read = WindowsNativeProcessInspection.ReadLifecycleIdentity(id, child.SafeHandle);
                        directCommandIdentity = read is { Status: ProcessInspectionStatus.Available,
                            StartedAt: { } startedAt, ExecutablePath: { Length: > 0 } image }
                            ? new SpawnProcessIdentity(id, startedAt, image)
                            : throw new InvalidOperationException($"Direct acceptance command identity unavailable: pid={id}; {read}");
                        resumeObserver?.Invoke(id);
                    } : resumeObserver);
            }
            catch (InvalidOperationException ex) when (directLaunch &&
                ex.InnerException is OwnedProcessLaunchException { NativeErrorCode: 2 or 3 or 267 })
            {
                // Only CreateProcess's missing-image failure permits fallback. Capture-open failures
                // are plain Win32Exceptions and must propagate. The client handles have closed, so
                // require EOF and no captured bytes before giving the shell fresh capture custody.
                var failedCaptures = await Task.WhenAll(captureDrains!)
                    .WaitAsync(CaptureDrainTimeout, cancellationToken).ConfigureAwait(false);
                if (failedCaptures.Any(capture => capture.WrittenBytes != 0)) throw;
                foreach (var source in captureSources!) source.Dispose();
                stdoutPipeName = $"mcg-acc-{Guid.NewGuid():N}-out";
                stderrPipeName = $"mcg-acc-{Guid.NewGuid():N}-err";
                var fallbackStartInfo = AcceptanceShellProcessStartInfo.Build(
                    arguments, workingDirectory,
                    $@"\\.\pipe\{stdoutPipeName}", $@"\\.\pipe\{stderrPipeName}", forceUtf8ConsoleOutput,
                    configureEnvironment: null, resolveBareCommand: false, out _, forceShell: true);
                fallbackStartInfo.Environment.Clear();
                foreach (var pair in startInfo.Environment) fallbackStartInfo.Environment[pair.Key] = pair.Value;
                BeginOwnedCapture();
                using var scope = imageAccounting = GateJobImageAccounting.BeginScope();
                process = StartAcceptanceProcess(
                    fallbackStartInfo, workingDirectory, registrationIdentityReader, requestOwnConsole,
                    resumeObserver: resumeObserver);
                directLaunch = false;
            }
            if (!directLaunch)
            {
                commandIdentityTracker = new AcceptanceCommandProcessIdentityTracker(process, commandIdentityObserver);
                commandIdentityTracker.Start();
            }
            else if ((directCommandIdentity ?? process.Identity) is { } identity)
            {
                commandIdentityObserver?.Invoke(identity);
            }
            startedProcessId = process.Id;
            AcceptanceGatePhaseAccountant.RecordCurrentTestSettings(request.HostTestSettings);
            using var qosSweep = AcceptanceChildQos.StartSweep(process.Id, ownLoop: heartbeatContext is null);
            var sampler = heartbeatContext is null ? null : new LaneSchedulingSampler(process.Id);
            completedProcessId = process.Id;
            completedProcessStartedAt = directCommandIdentity?.StartedAt ?? process.Identity?.StartedAt;
            ObserveProcessCleanup(request, process.Id, process, "started");
            if (captureConnections is not null)
            {
                await Task.WhenAll(captureConnections)
                    .WaitAsync(CaptureDrainTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                captureSources =
                [
                    process.StandardOutput.BaseStream,
                    process.StandardError.BaseStream
                ];
                captureDrains =
                [
                    AcceptanceCaptureDrain.DrainCappedCaptureAsync(
                        captureSources[0],
                        stdoutPath,
                        engineSettings.OutputCaptureLimitBytes,
                        () => DateTimeOffset.UtcNow,
                        onLimitReached: onCaptureLimitReached,
                        cancellationToken: captureDrainCts.Token, publicationInterval: capturePublicationInterval),
                    AcceptanceCaptureDrain.DrainCappedCaptureAsync(
                        captureSources[1],
                        stderrPath,
                        engineSettings.OutputCaptureLimitBytes,
                        () => DateTimeOffset.UtcNow,
                        onLimitReached: onCaptureLimitReached,
                        cancellationToken: captureDrainCts.Token, publicationInterval: capturePublicationInterval)
                ];
            }
            if (heartbeatContext is not null)
            {
                heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                heartbeat = new GateHeartbeatRuntime(
                    heartbeatContext,
                    process.Id,
                    stdoutPath,
                    stderrPath,
                    commandTimeout,
                    progressSink,
                    progressInterval ?? DefaultProgressInterval,
                    runningObserver: laneStall is null ? null : laneStall.Observe,
                    suppressDiagnosticCaptures: request.SuppressDiagnosticCaptures,
                    replayLaunch: directStartInfo is null || directLaunch ? replayLaunch : null);
                heartbeatTask = GateLaneHeartbeatLoop.RunAsync(
                    heartbeat.WriteRunning, () => { qosSweep?.RunPass(); sampler?.Tick(); }, heartbeatCts.Token, heartbeatInterval ?? DefaultHeartbeatInterval);
            }

            using var checkTimer = timeoutSignal.CanBeCanceled ? null : new CancellationTokenSource(commandTimeout);
            var checkTimeout = checkTimer?.Token ?? timeoutSignal;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, checkTimeout, captureLimitStop.Token, laneStall?.Token ?? CancellationToken.None);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                laneStall?.Complete();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                var stoppedLane = laneStall is { Stopped: true } ? laneStall : null;
                if (stoppedLane is not null) stoppedLane.EmitTree(await AcceptanceLaneStallTreeSnapshot.CaptureAsync(process.Id, cancellationToken).ConfigureAwait(false), commandIdentityTracker?.Identity);
                await timing.CaptureAndTerminateAsync(process, directCommandIdentity, arguments,
                    stoppedLane is null && checkTimeout.IsCancellationRequested, captureLimitStop, cancellationToken).ConfigureAwait(false);

                timedOut = !captureLimitStop.Stopped;
                if (captureLimitStop.Stopped)
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(CaptureDrainTimeout).ConfigureAwait(false);
            }
            finally
            {
                laneStall?.Complete();
            }

            if (interceptStdoutDrainForTests is not null)
            {
                captureDrains[0] = interceptStdoutDrainForTests(captureDrains[0], onCaptureLimitReached);
            }
            var completion = await GoalAcceptanceVerifierCaptureCustody.CompleteCaptureDrainsAsync(
                process,
                captureDrains,
                captureDrainCts,
                captureSources,
                request.SuppressDiagnosticCaptures ? null : commandLine,
                [stdoutPath, stderrPath]).ConfigureAwait(false);
            var captureResults = completion.Results;
            captureDrains = null;
            captureDrainCts.Dispose();
            captureDrainCts = null;
            GoalAcceptanceVerifierCaptureCustody.DisposeCaptureSources(captureSources);
            captureSources = null;

            foreach (var capture in captureResults.Where(result => result.LimitReached))
            {
                AcceptanceCaptureDrain.EmitCaptureLimitReached(
                    heartbeatContext,
                    attemptResultsPrefix,
                    request.SuppressDiagnosticCaptures ? null : capture.Path,
                    engineSettings.OutputCaptureLimitBytes);
            }

            var cappedPaths = captureResults
                .Where(result => result.LimitReached)
                .Select(result => result.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stdout = await GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(
                stdoutPath,
                cappedPaths.Contains(stdoutPath)).ConfigureAwait(false);
            var stderr = await GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(
                stderrPath,
                cappedPaths.Contains(stderrPath)).ConfigureAwait(false);
            var stdoutBytes = completion.GetWrittenBytes(0);
            var stderrBytes = completion.GetWrittenBytes(1);
            var elapsed = timing.GetElapsed();
            var captureLimited = captureLimitStop.Stopped;
            timedOut &= !captureLimited;
            var exitCode = timedOut || captureLimited ? -1 : process.ExitCode;
            if (commandIdentityTracker is not null)
            {
                await commandIdentityTracker.DisposeAsync().ConfigureAwait(false);
                completedProcessId = commandIdentityTracker.Identity?.ProcessId ?? completedProcessId;
                completedProcessStartedAt = commandIdentityTracker.Identity?.StartedAt ?? completedProcessStartedAt;
                commandIdentityTracker = null;
            }
            keepOutputFiles = keepCaptureFiles is null && completion.CaptureIncomplete ||
                AcceptanceCaptureDrain.ShouldKeepCaptureFiles(keepCaptureFiles, timedOut, exitCode);
            if (heartbeat is not null)
            {
                if (heartbeatCts is not null)
                {
                    try { await heartbeatCts.CancelAsync().ConfigureAwait(false); } catch { }
                }

                if (heartbeatTask is not null)
                {
                    try { await heartbeatTask.ConfigureAwait(false); } catch { }
                }

                heartbeatFinalized = true;
                heartbeat.WriteFinal(timedOut ? "timed-out" : captureLimited ? "failed" : "completed", childPid: process.Id, exitCode: exitCode);
                ObserveProcessCleanup(request, process.Id, process, "heartbeat-final");
                heartbeat = null;
                heartbeatCts?.Dispose();
                heartbeatCts = null;
                heartbeatTask = null;
            }
            // Keep custody through the outer cancellation handler and final capture cleanup.
            cancellationToken.ThrowIfCancellationRequested();
            result = new CommandResult(
                exitCode,
                (stdout + stderr).Trim(),
                timedOut,
                request.SuppressDiagnosticCaptures ? null : commandLine,
                request.SuppressDiagnosticCaptures ? null : stdoutPath,
                request.SuppressDiagnosticCaptures ? null : stderrPath,
                commandTimeout,
                elapsed,
                ResourceAccounting: null,
                ResourceAccountingExpected: OperatingSystem.IsWindows(),
                stdoutBytes,
                stderrBytes,
                stderr,
                completedProcessId,
                completedProcessStartedAt,
                captureLimited,
                captureLimited ? engineSettings.OutputCaptureLimitBytes : null,
                LaneStallSilence: timedOut && laneStall is { Stopped: true } ? laneStall.Silent : null,
                LaneStallLimit: timedOut && laneStall is { Stopped: true } ? laneStall.Limit : null, LaneScheduling: sampler?.Summary())
            {
                StandardOutput = stdout, ResolvedCommandPath = resolvedCommandPath,
                LaneToolResolution = heartbeatContext?.RequiresAcceptanceLease == true ? new() : null,
                CaptureIncomplete = completion.CaptureIncomplete,
                TimeoutStackCapture = timing.Stacks
            };
            if (request.CompleteOwnedInvocation is { } completeInvocation)
            {
                var ownedProcess = process;
                completeInvocation(timeout =>
                {
                    var exited = ownedProcess.WaitForOwnedTreeExit(timeout);
                    cancellationToken.ThrowIfCancellationRequested();
                    return ReleaseRegistration(ownedProcess) || exited;
                });
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            callerCancellation = exception;
            // Cancellation can interrupt capture connection (before WaitForExitAsync), too.
            // Retain registration and handles until the entire owned tree is stopped, before
            // the finally block drains captures and releases process custody.
            if (process is not null && !registrationReleased && !processDisposed)
            {
                await AcceptanceProcessCancellationCleanup.StopOwnedTreeAsync(
                    process, exception, CaptureDrainTimeout).ConfigureAwait(false);
            }
            else
            {
                exception.Data["AcceptanceCancellationCleanupRan"] = false;
                exception.Data["AcceptanceCancellationCleanupSkippedReason"] = processDisposed
                    ? "process disposed" : registrationReleased ? "registration released" : "process not started";
            }
            throw;
        }
        finally
        {
            if (commandIdentityTracker is not null)
            {
                await commandIdentityTracker.DisposeAsync().ConfigureAwait(false);
            }

            if (captureDrainCts is not null)
            {
                await GoalAcceptanceVerifierCaptureCustody.CancelCaptureDrainsAsync(
                    captureDrainCts,
                    captureDrains,
                    captureSources).ConfigureAwait(false);
                captureDrainCts.Dispose();
            }

            if (heartbeatCts is not null)
            {
                try { await heartbeatCts.CancelAsync().ConfigureAwait(false); } catch { }
                if (heartbeatTask is not null)
                {
                    try { await heartbeatTask.ConfigureAwait(false); } catch { }
                }

                heartbeatCts.Dispose();
            }

            try
            {
                if (heartbeat is not null && !heartbeatFinalized)
                {
                    heartbeatFinalized = true;
                    heartbeat.WriteFinal("failed", childPid: startedProcessId, exitCode: null);
                    if (process is not null)
                    {
                        ObserveProcessCleanup(request, process.Id, process, "heartbeat-final");
                    }
                }
            }
            finally
            {
                try
                {
                    // Cancellation can also arrive while finally drains captures/heartbeats.
                    // Do not release the job until that cancellation has stopped its members.
                    if (callerCancellation is null && cancellationToken.IsCancellationRequested &&
                        process is not null && !registrationReleased && !processDisposed)
                    {
                        callerCancellation = new OperationCanceledException(cancellationToken);
                        await AcceptanceProcessCancellationCleanup.StopOwnedTreeAsync(
                            process, callerCancellation, CaptureDrainTimeout).ConfigureAwait(false);
                    }
                    if (process is not null && startedProcessId is not null && !registrationReleased)
                        _ = ReleaseRegistration(process);
                }
                finally
                {
                    if (process is not null && !processDisposed)
                    {
                        var disposedProcessId = process.Id;
                        processDisposed = true;
                        process.Dispose();
                        ObserveProcessCleanup(request, disposedProcessId, process, "owned-child-disposed");
                        process = null;
                    }

                    startedProcessId = null;
                }
            }

            if (!keepOutputFiles)
            {
                AcceptanceBestEffortFileOperations.TryDeleteFile(stdoutPath);
                AcceptanceBestEffortFileOperations.TryDeleteFile(stderrPath);
            }
        }
        if (callerCancellation is not null) throw callerCancellation;
        return result with { ResourceAccounting = GateJobImageAccounting.FinishCommand(
            accounting, imageAccounting, completedProcessId, completedProcessStartedAt) };
        bool ReleaseRegistration(RegisteredOwnedProcess ownedProcess)
        {
            registrationReleased = true;
            _ = ownedProcess.Release(out accounting, out var exitConfirmed);
            ObserveProcessCleanup(request, ownedProcess.Id, ownedProcess, "registration-released");
            return exitConfirmed;
        }
    }

    private static void ObserveProcessCleanup(
        AcceptanceProcessRequest request, int processId, RegisteredOwnedProcess process, string stage) =>
        request.CleanupObserver?.Invoke(new AcceptanceProcessCleanupObservation(
            processId, stage, WorkerProcessJobs.HasActiveRegistryEntryForTests(processId),
            WorkerProcessJobs.HasActiveJobForTests(processId), process.HasOpenNativeHandle, process.IsDisposed));

    private static RegisteredOwnedProcess StartAcceptanceProcess(
        ProcessStartInfo startInfo,
        string workingDirectory,
        Func<Process, SpawnProcessIdentityReadResult>? registrationIdentityReader,
        bool requestOwnConsole = false,
        ProcessStartInfo? directStartInfo = null,
        string? stdoutPipePath = null,
        string? stderrPipePath = null,
        Action<int>? resumeObserver = null)
    {
        if (OperatingSystem.IsWindows() &&
            string.Equals(
                Environment.GetEnvironmentVariable(LegacyOwnedStartNegativeControlVariable),
                "wait-for-fast-exit",
                StringComparison.Ordinal))
        {
            // Cross-process rule-(l) control only: replay the former production sequence through the
            // __acceptance-gate-attempt child, and deterministically expose its start-then-attach window.
            // The external test sets this variable only on that one child process.
            if (directStartInfo is not null)
            {
                // The legacy Process.Start path needs the shell to connect the owned pipes.
                startInfo = AcceptanceShellProcessStartInfo.Build(
                    [directStartInfo.FileName, .. directStartInfo.ArgumentList], workingDirectory,
                    stdoutPipePath, stderrPipePath, false,
                    environment =>
                    {
                        environment.Clear();
                        foreach (var pair in directStartInfo.Environment) environment[pair.Key] = pair.Value;
                    }, false, out _, forceShell: true);
            }
            var legacyProcess = ProcessTreeGuiSuppression.Start(startInfo);
            try
            {
                if (!legacyProcess.WaitForExit(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("Legacy owned-start negative-control child did not exit.");
                }

                return WorkerProcessJobs.AdoptRegisteredOwnedOrThrow(
                    legacyProcess,
                    startInfo,
                    $"acceptance:{workingDirectory}");
            }
            catch
            {
                legacyProcess.Dispose();
                throw;
            }
        }

        if (directStartInfo is not null)
        {
            return WorkerProcessJobs.StartRegisteredOwnedWithFileCaptureOrThrow(
                directStartInfo, stdoutPipePath!, stderrPipePath!,
                $"acceptance:{workingDirectory}", registrationIdentityReader, resumeObserver);
        }

        return WorkerProcessJobs.StartRegisteredOwnedOrThrow(
            startInfo,
            $"acceptance:{workingDirectory}",
            registrationIdentityReader, containDescendants: true, resumeObserver: resumeObserver, requestOwnConsole: requestOwnConsole);
    }

}
