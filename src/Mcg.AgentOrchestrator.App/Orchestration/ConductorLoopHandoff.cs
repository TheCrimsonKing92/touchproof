using WindowsCreationFlags = Mcg.AgentOrchestrator.App.Orchestration.WindowsHandleListProcessLauncher.WindowsCreationFlags;
using ConductorLiveness = Mcg.AgentOrchestrator.App.OwnerConsole.ConductorLiveness;
using System.Diagnostics;
using System.Globalization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal interface IConductLockPidProbe
{
    bool IsRunning(int processId);

    bool IsSameProcess(int processId, DateTimeOffset processStartedAt);

    ConductLockProbeOutcome Probe(int processId, DateTimeOffset? processStartedAt = null) =>
        (processStartedAt is null ? IsRunning(processId) : IsSameProcess(processId, processStartedAt.Value))
            ? ConductLockProbeOutcome.Alive : ConductLockProbeOutcome.Gone;
}

internal sealed class ConductLockPidProbe : IConductLockPidProbe
{
    private readonly Func<int, bool, (bool HasExited, DateTimeOffset StartedAt)> _readProcess;

    internal ConductLockPidProbe(
        Func<int, bool, (bool HasExited, DateTimeOffset StartedAt)>? readProcess = null)
    {
        _readProcess = readProcess ?? ReadProcess;
    }

    private static (bool HasExited, DateTimeOffset StartedAt) ReadProcess(int processId, bool readStartTime)
    {
        using var process = Process.GetProcessById(processId);
        var hasExited = process.HasExited;
        var startedAt = readStartTime && !hasExited
            ? new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero)
            : default;
        return (hasExited, startedAt);
    }

    public bool IsRunning(int processId)
    {
        try
        {
            return !_readProcess(processId, false).HasExited;
        }
        catch (Exception ex) when (
            ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public bool IsSameProcess(int processId, DateTimeOffset processStartedAt)
    {
        try
        {
            var process = _readProcess(processId, true);
            return !process.HasExited && process.StartedAt == processStartedAt.ToUniversalTime();
        }
        catch (Exception ex) when (
            ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public ConductLockProbeOutcome Probe(int processId, DateTimeOffset? processStartedAt = null)
    {
        try
        {
            var process = _readProcess(processId, processStartedAt is not null);
            return process.HasExited ||
                (processStartedAt is not null && process.StartedAt != processStartedAt.Value.ToUniversalTime())
                ? ConductLockProbeOutcome.Gone : ConductLockProbeOutcome.Alive;
        }
        catch (ArgumentException)
        {
            return ConductLockProbeOutcome.Gone;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ConductLockProbeOutcome.Unavailable;
        }
    }
}

internal sealed class ConductorLoopLease : IDisposable
{
    internal const string InactiveWarning =
        "WARNING: intent queued but NO conduct loop is running - it will not apply until a loop starts.";
    internal const string UnknownWarning =
        "Warning: conduct loop state could not be read. Run 'status' to check.";

    private readonly FileStream _stream;
    private readonly string _path;
    private bool _disposed;

    private ConductorLoopLease(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public static ConductorLoopLease Acquire(
        string orchestratorDirectory,
        IConductLockPidProbe? pidProbe = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        Directory.CreateDirectory(orchestratorDirectory);
        var path = Path.Combine(orchestratorDirectory, "conduct-loop.lock");
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        if (File.Exists(path))
        {
            var (ownerPid, writtenAt, ownerProcessStartedAt) = ReadOwner(path);
            var age = FormatAge(now - writtenAt);
            var probe = pidProbe ?? new ConductLockPidProbe();
            var ownerIsRunning = probe.IsRunning(ownerPid);
            var ownerIsSameProcess = ownerIsRunning &&
                (ownerProcessStartedAt is null || probe.IsSameProcess(ownerPid, ownerProcessStartedAt.Value));
            if (ownerIsSameProcess)
            {
                throw new InvalidOperationException(
                    $"Refused: conduct-loop.lock held by pid {ownerPid}, running, written {age} ago; stop the conductor with `conductor stop` before retrying.");
            }

            var staleReason = ownerIsRunning ? "dead-or-recycled" : "not running";
            var staleTakeoverMessage =
                $"conduct-loop.lock held by pid {ownerPid} ({staleReason}), written {age} ago — stale lock removed, proceeding";
            Console.WriteLine(staleTakeoverMessage);
            Console.Out.Flush();
            TryLogStaleTakeover(orchestratorDirectory, staleTakeoverMessage);
            File.Delete(path);
        }

        using var currentProcess = Process.GetCurrentProcess();
        var processStartedAt = new DateTimeOffset(
            currentProcess.StartTime.ToUniversalTime(),
            TimeSpan.Zero);

        try
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.WriteLine(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            writer.WriteLine(now.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteLine(processStartedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.Flush();
            stream.Flush();
            stream.Position = 0;
            return new ConductorLoopLease(stream, path);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"conduct loop is already running or the conduct-loop lock is held: {path}",
                ex);
        }
    }

    internal static bool IsActive(
        string orchestratorDirectory,
        IConductLockPidProbe? pidProbe = null)
    {
        var path = Path.Combine(orchestratorDirectory, "conduct-loop.lock");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var (ownerPid, _, ownerProcessStartedAt) = ReadOwner(path);
            var probe = pidProbe ?? new ConductLockPidProbe();
            return ownerProcessStartedAt is null
                ? probe.IsRunning(ownerPid)
                : probe.IsSameProcess(ownerPid, ownerProcessStartedAt.Value);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ConductorLiveness ProbeLiveness(
        string orchestratorDirectory,
        IConductLockPidProbe? pidProbe = null)
    {
        var path = Path.Combine(orchestratorDirectory, "conduct-loop.lock");
        try
        {
            // File.Exists also returns false when observation fails.
            File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ConductorLiveness.NotRunning;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ConductorLiveness.Unknown;
        }

        try
        {
            (int ProcessId, DateTimeOffset WrittenAt, DateTimeOffset? ProcessStartedAt) owner;
            try { owner = ReadOwner(path); }
            catch (InvalidOperationException) { return ConductorLiveness.Unknown; }
            var probe = pidProbe ?? new ConductLockPidProbe();
            return probe.Probe(owner.ProcessId, owner.ProcessStartedAt) switch
            {
                ConductLockProbeOutcome.Alive => ConductorLiveness.Running,
                ConductLockProbeOutcome.Gone => ConductorLiveness.NotRunning,
                _ => ConductorLiveness.Unknown
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ConductorLiveness.Unknown;
        }
    }

    private static (int ProcessId, DateTimeOffset WrittenAt, DateTimeOffset? ProcessStartedAt) ReadOwner(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var processIdText = reader.ReadLine();
        var writtenAtText = reader.ReadLine();
        var processStartedAtText = reader.ReadLine();
        if (!int.TryParse(processIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
            !DateTimeOffset.TryParseExact(
                writtenAtText,
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var writtenAt))
        {
            throw new InvalidOperationException(
                $"Refused: conduct-loop.lock has invalid contents: {path} — delete to proceed");
        }

        DateTimeOffset? processStartedAt = DateTimeOffset.TryParseExact(
            processStartedAtText,
            "O",
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsedProcessStartedAt)
            ? parsedProcessStartedAt.ToUniversalTime()
            : null;

        return (processId, writtenAt, processStartedAt);
    }

    private static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;
        if (age < TimeSpan.FromMinutes(1))
            return $"{(int)age.TotalSeconds}s";
        if (age < TimeSpan.FromHours(1))
            return $"{(int)age.TotalMinutes}m";
        if (age < TimeSpan.FromDays(1))
            return $"{(int)age.TotalHours}h {age.Minutes}m";
        return $"{(int)age.TotalDays}d {age.Hours}h";
    }

    private static void TryLogStaleTakeover(string orchestratorDirectory, string detail)
    {
        try
        {
            var path = Path.Combine(
                orchestratorDirectory,
                "logs",
                ConductEventLogWriter.CurrentFileName);
            new ConductEventLogWriter(path).Append("conduct-lock-stale-takeover", null, detail);
        }
        catch
        {
            // Lock recovery must not depend on the advisory event stream.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _stream.Dispose();
        File.Delete(_path);
        _disposed = true;
    }
}

internal sealed class ConductorLoopLeaseController : IDisposable
{
    private readonly string _orchestratorDirectory;
    private ConductorLoopLease? _lease;

    private ConductorLoopLeaseController(string orchestratorDirectory)
    {
        _orchestratorDirectory = orchestratorDirectory;
        _lease = ConductorLoopLease.Acquire(orchestratorDirectory);
    }

    public static ConductorLoopLeaseController Acquire(string orchestratorDirectory) =>
        new(orchestratorDirectory);

    public void Release()
    {
        _lease?.Dispose();
        _lease = null;
    }

    public void Reacquire()
    {
        _lease ??= ConductorLoopLease.Acquire(_orchestratorDirectory);
    }

    public bool IsHeld => _lease is not null;

    public void Dispose() => Release();
}

internal sealed record ConductLoopHandoffOptions(
    IReadOnlyList<string> Args,
    string ExecutionDirectory,
    string OrchestratorDirectory,
    string LogDirectory,
    string RunEventStorePath,
    string StopFilePath,
    int RenewalCount,
    int MaxRenewals,
    Action ReleaseCurrentLease,
    TimeSpan VerificationTimeout = default,
    TimeSpan VerificationHardTimeout = default,
    Func<ConductLoopHandoffOptions, long, bool>? LoopStartProbe = null,
    Func<ConductLoopLaunchResult, ConductLoopLaunchRequest, bool>? SuccessorReadyProbe = null,
    Action? ReacquireCurrentLease = null,
    Action<ConductorSupervisorProcessIdentity>? StopFailedSuccessor = null,
    IReadOnlyList<string>? SuccessorCommandPrefix = null,
    Func<DateTimeOffset>? VerificationClock = null,
    Action<TimeSpan>? VerificationPollWait = null,
    Func<IReadOnlyList<AcceptanceHolderLeaseRecord>>? LiveGateHolders = null,
    Func<IReadOnlyList<SpawnRegistryEntry>>? ActiveWorkers = null);

internal sealed record ConductLoopLaunchRequest(
    string Name,
    IReadOnlyList<string> Args,
    string StdoutPath,
    string StderrPath,
    string WorkingDirectory,
    int RenewalCount,
    IReadOnlyList<string>? CommandPrefix = null,
    string? ReadyFilePath = null,
    string? ActivationFilePath = null,
    string? HandoffToken = null,
    int? IncumbentProcessId = null,
    int AuthorityWaitTimeoutSeconds = 0,
    IReadOnlyDictionary<string, string>? AdditionalEnvironment = null);

internal sealed record ConductLoopLaunchResult(
    int ProcessId,
    string StdoutPath,
    string StderrPath,
    string LaunchDetail = "",
    DateTimeOffset? StartedAt = null)
{
    public ConductorSupervisorProcessIdentity SuccessorIdentity =>
        new(ProcessId, StartedAt ?? DateTimeOffset.MinValue);
}

internal sealed record ConductLoopHandoffVerification(
    bool ProcessAlive,
    bool StdoutLogExists,
    bool LoopStartJournaled,
    string Detail,
    string TerminalReason = "")
{
    public bool Succeeded => LoopStartJournaled;
}

internal static partial class ConductorLoopHandoff
{
    internal const uint WindowsSuccessorCreationFlags =
        (uint)WindowsCreationFlags.CreateBreakawayFromJob |
        (uint)WindowsCreationFlags.CreateNewProcessGroup |
        (uint)WindowsCreationFlags.CreateUnicodeEnvironment |
        (uint)WindowsCreationFlags.ExtendedStartupInfoPresent;

    public const string RenewalCountFlag = "--handoff-renewals";
    public const int DefaultMaxRenewalsWithoutLanding = 6;
    public static readonly TimeSpan DefaultVerificationTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultVerificationHardTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerificationPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly BoundedWindowsConsoleStateProbe ConsoleStateProbe = new(ReadWindowsConsoleStateUnbounded);
    private const string BatchNameEnvironmentVariable = "MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME";
    private const string RenewalCountEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_RENEWALS";
    private const string ReadyPathEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_READY_PATH";
    private const string ActivationPathEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_ACTIVATE_PATH";
    private const string HandoffTokenEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_TOKEN";
    private const string IncumbentPidEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_INCUMBENT_PID";
    private const string AuthorityWaitTimeoutEnvironmentVariable = "MCG_ORCHESTRATOR_HANDOFF_WAIT_SECONDS";
    private static readonly Regex TimestampedOperatorLogName = new(
        @"^operator-(?<name>.+)-\d{14}\.(out|err)\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static Func<ConductorLoopHandoffRequest, ConductorLoopHandoffResult> Create(
        ConductLoopHandoffOptions options,
        Func<ConductLoopLaunchRequest, ConductLoopLaunchResult>? launch = null,
        Func<ConductLoopLaunchResult, long, ConductLoopHandoffVerification>? verify = null) =>
        request => TryStartSuccessor(options, request, launch ?? LaunchDetached, verify ?? ((result, eventCursor) => VerifySuccessor(result, options, eventCursor)));

    internal static ConductorLoopHandoffResult TryStartSuccessor(
        ConductLoopHandoffOptions options,
        ConductorLoopHandoffRequest request,
        Func<ConductLoopLaunchRequest, ConductLoopLaunchResult> launch,
        Func<ConductLoopLaunchResult, long, ConductLoopHandoffVerification>? verify = null)
    {
        if (File.Exists(options.StopFilePath))
        {
            TryRecordHandoffEvent(options.RunEventStorePath, "Skipped", "stop-file");
            return ConductorLoopHandoffResult.Skipped("stop-file");
        }

        var nextRenewalCount = request.LandedGoalDelta > 0 ? 0 : options.RenewalCount + 1;
        if (nextRenewalCount > options.MaxRenewals)
        {
            var reason = $"renewal-cap count={nextRenewalCount} max={options.MaxRenewals}";
            TryRecordHandoffEvent(options.RunEventStorePath, "Escalated", reason);
            return ConductorLoopHandoffResult.Skipped(reason);
        }

        Directory.CreateDirectory(options.LogDirectory);
        var successorName = ResolveSuccessorName();
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var safeName = ToSafeName(successorName);
        var stdoutPath = Path.GetFullPath(Path.Combine(options.LogDirectory, $"operator-{safeName}-{stamp}.out.log"));
        var stderrPath = Path.GetFullPath(Path.Combine(options.LogDirectory, $"operator-{safeName}-{stamp}.err.log"));
        var args = WithRenewalCount(options.Args, nextRenewalCount);
        var handoffDirectory = Path.Combine(
            options.OrchestratorDirectory,
            "handoff",
            $"{stamp}-{Guid.NewGuid():N}");
        var readyFilePath = Path.Combine(handoffDirectory, "ready");
        var activationFilePath = Path.Combine(handoffDirectory, "activate");
        var handoffToken = Guid.NewGuid().ToString("N");
        var authorityWaitTimeout = options.VerificationHardTimeout <= TimeSpan.Zero
            ? DefaultVerificationHardTimeout
            : options.VerificationHardTimeout;
        var launchRequest = new ConductLoopLaunchRequest(
            successorName,
            args,
            stdoutPath,
            stderrPath,
            options.ExecutionDirectory,
            nextRenewalCount,
            options.SuccessorCommandPrefix,
            readyFilePath,
            activationFilePath,
            handoffToken,
            Environment.ProcessId,
            (int)Math.Ceiling(authorityWaitTimeout.TotalSeconds));

        var guardDetail = "guard=incumbent-held-until-successor-ready";
        verify ??= (result, eventCursor) => VerifySuccessor(result, options, eventCursor);
        const int attempt = 1;
        var eventCursor = GetConductEventCursor(options);
        ConductLoopLaunchResult? launched = null;
        var authorityReleased = false;
        try
        {
            Directory.CreateDirectory(handoffDirectory);
            launched = launch(launchRequest);
            var readyProbe = options.SuccessorReadyProbe ?? HasSuccessorReadySignal;
            var readiness = WaitForSuccessorReady(launched, launchRequest, options, readyProbe);
            if (!readiness.Succeeded)
            {
                var preHandoffDetail =
                    $"attempt={attempt} pid={launched.ProcessId} stdout={launched.StdoutPath} stderr={launched.StderrPath} " +
                    $"{guardDetail} readiness={readiness.Detail}";
                return FailAndRollback(
                    options,
                    launchRequest,
                    launched,
                    authorityReleased,
                    VerificationFailureReason(readiness),
                    preHandoffDetail);
            }

            options.ReleaseCurrentLease();
            authorityReleased = true;
            File.WriteAllText(activationFilePath, handoffToken);
            var verification = verify(launched, eventCursor);
            var launchDetail = string.IsNullOrWhiteSpace(launched.LaunchDetail)
                ? "spawnPath=injected breakawayRequested=false breakawaySucceeded=not-applicable"
                : launched.LaunchDetail;
            var handoffDetail =
                $"{guardDetail} readiness={readiness.Detail} authorityReleasedAfterReady=true {launchDetail} verification={verification.Detail}";
            var detail =
                $"attempt={attempt} pid={launched.ProcessId} stdout={launched.StdoutPath} stderr={launched.StderrPath} {handoffDetail}";

            if (verification.Succeeded)
            {
                TryRecordHandoffEvent(options.RunEventStorePath, "Started", detail);
                return ConductorLoopHandoffResult.StartedProcess(
                    launched.ProcessId,
                    launched.StdoutPath,
                    launched.StderrPath,
                    handoffDetail);
            }

            return FailAndRollback(
                options,
                launchRequest,
                launched,
                authorityReleased,
                VerificationFailureReason(verification),
                detail);
        }
        catch (Exception ex)
        {
            var launchDetail = launched is null
                ? DefaultFailedLaunchDetail()
                : string.IsNullOrWhiteSpace(launched.LaunchDetail)
                    ? "spawnPath=injected breakawayRequested=false breakawaySucceeded=not-applicable"
                    : launched.LaunchDetail;
            var pidDetail = launched is null ? "" : $" pid={launched.ProcessId}";
            var detail =
                $"attempt={attempt}{pidDetail} stdout={launchRequest.StdoutPath} stderr={launchRequest.StderrPath} " +
                $"{guardDetail} {launchDetail} error={ex.GetType().Name}:{ex.Message}";
            var failureReason =
                $"successor-{(launched is null ? "launch" : "handoff")}-failed {ex.GetType().Name}:{ex.Message}";
            return FailAndRollback(
                options,
                launchRequest,
                launched,
                authorityReleased,
                failureReason,
                detail);
        }
        finally
        {
            TryDeleteHandoffDirectory(handoffDirectory);
        }
    }

    private static ConductorLoopHandoffResult FailAndRollback(
        ConductLoopHandoffOptions options,
        ConductLoopLaunchRequest request,
        ConductLoopLaunchResult? launched,
        bool authorityReleased,
        string failureReason,
        string detail)
    {
        TryRecordHandoffEvent(options.RunEventStorePath, "Failed", detail);
        EmitHandoffFailure(detail);

        Exception? stopFailure = null;
        if (launched is not null)
        {
            try
            {
                if (options.StopFailedSuccessor is { } stop)
                    stop(launched.SuccessorIdentity);
                else
                    StopFailedSuccessor(launched.SuccessorIdentity, options.LiveGateHolders, options.ActiveWorkers);
            }
            catch (Exception ex)
            {
                stopFailure = ex;
                if (options.StopFailedSuccessor is not null)
                {
                    try
                    {
                        StopFailedSuccessor(launched.SuccessorIdentity, options.LiveGateHolders, options.ActiveWorkers);
                        stopFailure = null;
                    }
                    catch (Exception fallbackEx)
                    {
                        stopFailure = new AggregateException(ex, fallbackEx);
                    }
                }
            }
        }

        Exception? reacquireFailure = null;
        if (authorityReleased)
        {
            try
            {
                options.ReacquireCurrentLease?.Invoke();
            }
            catch (Exception ex)
            {
                reacquireFailure = ex;
            }
        }

        var rollbackSucceeded = stopFailure is null && reacquireFailure is null;
        var rollbackErrors = string.Join(
            ";",
            new[]
            {
                stopFailure is null ? null : $"stop={stopFailure.GetType().Name}:{stopFailure.Message}",
                reacquireFailure is null ? null : $"reacquire={reacquireFailure.GetType().Name}:{reacquireFailure.Message}"
            }.Where(value => value is not null));
        var rollbackDetail =
            $"{detail} rollbackSucceeded={ToLowerInvariant(rollbackSucceeded)} " +
            $"successorStopped={ToLowerInvariant(launched is null || stopFailure is null)} " +
            $"authorityReacquired={ToLowerInvariant(!authorityReleased || reacquireFailure is null)} " +
            $"continuing={ToLowerInvariant(rollbackSucceeded)}" +
            (rollbackErrors.Length == 0 ? "" : $" rollbackErrors={rollbackErrors}");
        TryRecordHandoffEvent(options.RunEventStorePath, "Escalated",
            $"reason={failureReason} stdout={request.StdoutPath} stderr={request.StderrPath} verification={rollbackDetail}");
        return ConductorLoopHandoffResult.FailedStart(
            failureReason,
            request.StdoutPath,
            request.StderrPath,
            rollbackDetail,
            launched?.ProcessId,
            rollbackSucceeded);
    }

    private static ConductLoopHandoffVerification WaitForSuccessorReady(
        ConductLoopLaunchResult result,
        ConductLoopLaunchRequest request,
        ConductLoopHandoffOptions options,
        Func<ConductLoopLaunchResult, ConductLoopLaunchRequest, bool> readyProbe)
    {
        var timeout = options.VerificationTimeout <= TimeSpan.Zero
            ? DefaultVerificationTimeout
            : options.VerificationTimeout;
        var hardTimeout = options.VerificationHardTimeout <= TimeSpan.Zero
            ? DefaultVerificationHardTimeout
            : options.VerificationHardTimeout;
        if (hardTimeout < timeout)
            hardTimeout = timeout;

        var (clock, pollWait) = ResolveVerificationTiming(options);
        var started = clock();
        var pendingDeadline = started.Add(timeout);
        var hardDeadline = started.Add(hardTimeout);
        var pendingEmitted = false;
        var processAlive = false;
        var ready = false;
        var terminalReason = "timeout";
        var elapsed = TimeSpan.Zero;

        while (true)
        {
            var now = clock();
            elapsed = now - started;
            processAlive = IsProcessAlive(result.ProcessId);
            ready = readyProbe(result, request);
            if (ready)
            {
                terminalReason = "successor-ready";
                break;
            }
            if (!processAlive)
            {
                terminalReason = "child-dead";
                break;
            }
            if (now >= hardDeadline)
            {
                terminalReason = "alive-timeout";
                break;
            }

            if (!pendingEmitted && now >= pendingDeadline)
            {
                pendingEmitted = true;
                EmitHandoffPending(
                    options,
                    $"phase=successor-readiness processAlive=true successorReady=false " +
                    $"elapsedSeconds={(int)Math.Max(0, elapsed.TotalSeconds)}");
            }

            pollWait(VerificationPollInterval);
        }

        return new ConductLoopHandoffVerification(
            processAlive,
            File.Exists(result.StdoutPath),
            ready,
            $"phase=successor-readiness processAlive={ToLowerInvariant(processAlive)} " +
            $"successorReady={ToLowerInvariant(ready)} terminalReason={terminalReason} " +
            $"elapsedSeconds={(int)Math.Max(0, elapsed.TotalSeconds)}",
            terminalReason);
    }

    internal static bool HasSuccessorReadySignal(
        ConductLoopLaunchResult result,
        ConductLoopLaunchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ReadyFilePath) ||
            string.IsNullOrWhiteSpace(request.HandoffToken) ||
            !File.Exists(request.ReadyFilePath))
        {
            return false;
        }

        try
        {
            var expected =
                $"LOOP_HANDOFF_READY token={request.HandoffToken} pid={result.ProcessId}";
            return string.Equals(
                File.ReadAllText(request.ReadyFilePath).Trim(),
                expected,
                StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static bool WaitForAuthorityTransferIfRequested()
    {
        var readyPath = Environment.GetEnvironmentVariable(ReadyPathEnvironmentVariable);
        var activationPath = Environment.GetEnvironmentVariable(ActivationPathEnvironmentVariable);
        var token = Environment.GetEnvironmentVariable(HandoffTokenEnvironmentVariable);
        var incumbentPidText = Environment.GetEnvironmentVariable(IncumbentPidEnvironmentVariable);
        var waitSecondsText = Environment.GetEnvironmentVariable(AuthorityWaitTimeoutEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(readyPath) &&
            string.IsNullOrWhiteSpace(activationPath) &&
            string.IsNullOrWhiteSpace(token) &&
            string.IsNullOrWhiteSpace(incumbentPidText) &&
            string.IsNullOrWhiteSpace(waitSecondsText))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(readyPath) ||
            string.IsNullOrWhiteSpace(activationPath) ||
            string.IsNullOrWhiteSpace(token) ||
            !int.TryParse(incumbentPidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var incumbentPid) ||
            incumbentPid <= 0 ||
            !int.TryParse(waitSecondsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var waitSeconds) ||
            waitSeconds <= 0)
        {
            throw new InvalidOperationException(
                "Incomplete conductor handoff environment; ready path, activation path, token, incumbent pid, and wait timeout are all required.");
        }

        var readyContent = $"LOOP_HANDOFF_READY token={token} pid={Environment.ProcessId}";
        AtomicFile.WriteAllText(readyPath, readyContent);
        Console.WriteLine(readyContent);
        Console.Out.Flush();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
        while (true)
        {
            if (File.Exists(activationPath))
            {
                var activationToken = File.ReadAllText(activationPath).Trim();
                if (!string.Equals(activationToken, token, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Conductor handoff activation token did not match the readiness token.");
                }

                TryDeleteFile(readyPath);
                TryDeleteFile(activationPath);
                return true;
            }

            if (!IsProcessAlive(incumbentPid))
            {
                throw new InvalidOperationException(
                    $"Incumbent conductor process {incumbentPid} exited before authority transfer.");
            }
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"Timed out after {waitSeconds} seconds waiting for conductor authority transfer.");
            }

            Thread.Sleep(VerificationPollInterval);
        }
    }

    internal static bool IsAuthorityTransferRequested =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReadyPathEnvironmentVariable)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ActivationPathEnvironmentVariable)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(HandoffTokenEnvironmentVariable)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(IncumbentPidEnvironmentVariable)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AuthorityWaitTimeoutEnvironmentVariable));

    private static void TryDeleteHandoffDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static string VerificationFailureReason(ConductLoopHandoffVerification verification) =>
        verification.TerminalReason switch
        {
            "child-dead" => "successor-child-dead",
            "alive-timeout" => "successor-alive-timeout",
            "timeout" => "successor-timeout",
            _ => "successor-verification-failed"
        };

    private static string DefaultFailedLaunchDetail() =>
        OperatingSystem.IsWindows()
            ? "spawnPath=windows-createprocess breakawayRequested=true breakawaySucceeded=false"
            : "spawnPath=posix-shell-detached breakawayRequested=false breakawaySucceeded=not-applicable";

    internal static int ParseRenewalCount(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i].Equals(RenewalCountFlag, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            {
                return Math.Max(0, count);
            }
        }

        if (int.TryParse(
                Environment.GetEnvironmentVariable(RenewalCountEnvironmentVariable),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var environmentCount))
        {
            return Math.Max(0, environmentCount);
        }

        return 0;
    }

    internal static IReadOnlyList<string> WithRenewalCount(IReadOnlyList<string> args, int renewalCount)
    {
        var result = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].Equals(RenewalCountFlag, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            result.Add(args[i]);
        }

        return result;
    }

    internal static string ResolveSuccessorName(string? currentName = null, string? stdoutPath = null)
    {
        currentName ??= Environment.GetEnvironmentVariable(BatchNameEnvironmentVariable);
        currentName = string.IsNullOrWhiteSpace(currentName)
            ? TryExtractNameFromLogPath(stdoutPath ?? Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_STDOUT_LOG_PATH"))
            : currentName;
        currentName = string.IsNullOrWhiteSpace(currentName) ? "conduct-loop" : currentName;

        var match = Regex.Match(currentName, @"^(?<prefix>.*?)(?<number>\d+)$", RegexOptions.CultureInvariant);
        if (!match.Success)
            return currentName + "-handoff-1";

        var digits = match.Groups["number"].Value;
        var next = long.Parse(digits, CultureInfo.InvariantCulture) + 1;
        return match.Groups["prefix"].Value + next.ToString(new string('0', digits.Length), CultureInfo.InvariantCulture);
    }

    private static string? TryExtractNameFromLogPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var match = TimestampedOperatorLogName.Match(Path.GetFileName(path));
        return match.Success ? match.Groups["name"].Value : null;
    }

    internal static ConductLoopLaunchResult LaunchDetached(ConductLoopLaunchRequest request)
    {
        var command = request.CommandPrefix?.ToList() ?? [];
        if (command.Count == 0)
        {
            var commandLineArgs = Environment.GetCommandLineArgs();
            var executable = Environment.ProcessPath ?? "dotnet";
            command.Add(executable);
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                commandLineArgs.Length > 0)
            {
                command.Add(commandLineArgs[0]);
            }
        }

        command.AddRange(request.Args);
        if (OperatingSystem.IsWindows())
            return LaunchDetachedWindows(request, command);

        var commandLine = string.Join(" ", command.Select(QuoteCommandArgument)) +
            " 1>" + QuoteCommandArgument(request.StdoutPath) +
            " 2>" + QuoteCommandArgument(request.StderrPath);
        var shell = "/bin/sh";
        var shellArgs = new[] { "-c", commandLine + " & echo $!" };

        var startInfo = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardOutput = true
        };

        foreach (var arg in shellArgs)
            startInfo.ArgumentList.Add(arg);

        startInfo.Environment["MCG_ORCHESTRATOR_STDOUT_LOG_PATH"] = request.StdoutPath;
        startInfo.Environment["MCG_ORCHESTRATOR_STDERR_LOG_PATH"] = request.StderrPath;
        startInfo.Environment[BatchNameEnvironmentVariable] = request.Name;
        startInfo.Environment[RenewalCountEnvironmentVariable] = request.RenewalCount.ToString(CultureInfo.InvariantCulture);
        AddHandoffEnvironment(startInfo.Environment, request);
        if (request.AdditionalEnvironment is not null)
            foreach (var (key, value) in request.AdditionalEnvironment)
                startInfo.Environment[key] = value;
        startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = request.WorkingDirectory;

        using var process = HandleListProcessLauncher.Start(startInfo) ?? throw new InvalidOperationException("Failed to start conduct loop successor.");
        var pidText = process.StandardOutput.ReadLine();
        // Capture identity while the launcher is still completing its spawn.
        ConductLoopLaunchResult? launched = null;
        if (int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            launched = CreateDetachedLauncherResult(request, pidText, ReadSuccessorStartTime);
        if (!process.WaitForExit(5000) || process.ExitCode != 0)
            throw new InvalidOperationException("Detached conduct loop launcher did not exit cleanly.");
        return launched ?? throw new InvalidOperationException(
            "Detached conduct loop launcher did not report a successor pid.");
    }

    internal static ConductLoopLaunchResult LaunchDetachedWindows(
        ConductLoopLaunchRequest request,
        IReadOnlyList<string> command,
        Func<ProcessTreeGuiSuppression.ConsoleSpawnScope>? acquireConsoleSuppression = null,
        Action? beforeCreateProcess = null,
        Func<uint, Func<uint, DetachedProcessCreationOutcome>, DetachedProcessCreationOutcome>? createProcess = null,
        BoundedWindowsConsoleStateProbe? consoleStateProbe = null)
    {
        var probe = consoleStateProbe ?? ConsoleStateProbe;
        var nativeCommand = ResolveWindowsNativeCommand(command, request.WorkingDirectory);
        var commandLine = BuildWindowsProcessCommandLine(nativeCommand);
        var environment = BuildWindowsEnvironmentBlock(request);
        var stdoutHandle = IntPtr.Zero;
        var stderrHandle = IntPtr.Zero;
        var processCreated = false;

        try
        {
            stdoutHandle = WindowsHandleListProcessLauncher.CreateInheritedOutputFile(request.StdoutPath);
            stderrHandle = WindowsHandleListProcessLauncher.CreateInheritedOutputFile(request.StderrPath);
            var incumbentConsole = ProbeWindowsConsoleState(probe);
            ProcessTreeGuiSuppression.ConsoleSpawnScope? suppressionScope = null;
            Exception? suppressionFailure = null;
            try
            {
                suppressionScope = (acquireConsoleSuppression ?? ProcessTreeGuiSuppression.PrepareConsoleForHandleListSpawn)();
            }
            catch (Exception ex)
            {
                suppressionFailure = ex;
                var nativeError = ex is Win32Exception win32Exception
                    ? win32Exception.NativeErrorCode.ToString(CultureInfo.InvariantCulture)
                    : "not-applicable";
                TryAppendWindowsSpawnEvent(
                    request,
                    FormatWindowsSpawnEventDetail(request,
                        $"spawnPath=windows-createprocess error={ex.GetType().Name} nativeError={nativeError} message={ex.Message}"),
                    eventKind: "loop-handoff-console-suppression-failed");
            }

            try
            {
                var spawnConsole = ProbeWindowsConsoleState(probe);
                var suppression = suppressionFailure is not null
                    ? "acquisition-failed"
                    : suppressionScope?.ChildConsolePolicyApplied == true
                        ? "child-owned-hidden-console"
                        : "existing-console-preserved";
                TryAppendWindowsSpawnEvent(
                    request,
                    FormatWindowsSpawnEventDetail(request,
                        $"spawnPath=windows-createprocess incumbentConsole={incumbentConsole.Window} " +
                        $"incumbentConsoleAttached={ToLowerInvariant(incumbentConsole.Attached)} " +
                        $"incumbentConsoleVisible={ToLowerInvariant(incumbentConsole.Visible)} " +
                        $"spawnConsoleAttached={ToLowerInvariant(spawnConsole.Attached)} " +
                        $"spawnConsoleVisible={ToLowerInvariant(spawnConsole.Visible)} suppression={suppression}"));

                beforeCreateProcess?.Invoke();
                var creationFlags = WindowsSuccessorCreationFlags | (suppressionScope?.ChildCreationFlags ?? 0);
                DetachedProcessCreationOutcome CreateNativeProcess(uint flags)
                {
                    var result = HandleListProcessLauncher.Launch(nativeCommand[0], commandLine, environment,
                        request.WorkingDirectory, flags, stdoutHandle, stderrHandle);
                    return new(result.Created, result.ProcessHandle, result.ThreadHandle, result.ProcessId, result.NativeError);
                }

                DetachedProcessCreationOutcome Attempt(uint flags, string? fallback, out object authority)
                {
                    authority = CaptureWindowsLaunchAuthority(flags, nativeCommand[0]);
                    var outcome = createProcess is null
                        ? CreateNativeProcess(flags)
                        : createProcess(flags, CreateNativeProcess);
                    processCreated = outcome.Created;
                    if (!outcome.Created)
                        TryAppendWindowsLaunchAuthority(request, authority, outcome.NativeError, null, fallback: fallback);
                    return outcome;
                }

                string? fallback = null;
                var processInformation = Attempt(creationFlags, fallback, out var authority);
                if (!processInformation.Created && DetachedLaunchBreakawayFallback.TryGetRetryFlags(
                        creationFlags, processInformation.NativeError, out var retryFlags))
                {
                    fallback = "inherit-job";
                    processInformation = Attempt(retryFlags, fallback, out authority);
                }
                if (!processInformation.Created)
                {
                    throw new Win32Exception(
                        processInformation.NativeError,
                        $"Failed to start detached launch '{request.Name}' (nativeError={processInformation.NativeError}).");
                }

                try
                {
                    var successorStartedAt = ReadSuccessorStartTimeFromHandle(processInformation.ProcessHandle);
                    TryAppendWindowsLaunchAuthority(request, authority, 0,
                        processInformation.ProcessId, successorStartedAt, fallback);
                    // In a nested hierarchy, CREATE_BREAKAWAY_FROM_JOB escapes the immediate job
                    // and each permissive ancestor until the first non-breakaway ancestor. A true
                    // any-job probe can therefore mean the successor escaped the incumbent's
                    // kill-on-close job but remains in a longer-lived host job.
                    var residualJobMembership = ProbeProcessJobMembership(processInformation.ProcessHandle);

                    var result = CreateBreakawayLaunchResult(request, processInformation.ProcessId,
                        residualJobMembership, successorStartedAt);
                    return fallback is null ? result : result with
                    {
                        LaunchDetail = result.LaunchDetail.Replace("breakawaySucceeded=true", "breakawaySucceeded=false",
                            StringComparison.Ordinal) + $" fallback={fallback}"
                    };
                }
                finally
                {
                    WindowsHandleListProcessLauncher.CloseHandle(processInformation.ThreadHandle);
                    WindowsHandleListProcessLauncher.CloseHandle(processInformation.ProcessHandle);
                }
            }
            finally
            {
                suppressionScope?.Dispose();
            }
        }
        finally
        {
            if (stdoutHandle != IntPtr.Zero)
                WindowsHandleListProcessLauncher.CloseHandle(stdoutHandle);
            if (stderrHandle != IntPtr.Zero)
                WindowsHandleListProcessLauncher.CloseHandle(stderrHandle);
            if (!processCreated)
            {
                // Only paths opened by this invocation are owned; close both handles before deletion.
                if (stdoutHandle != IntPtr.Zero)
                    DeleteFailedLaunchOutput(request.StdoutPath);
                if (stderrHandle != IntPtr.Zero)
                    DeleteFailedLaunchOutput(request.StderrPath);
            }
        }

        static void DeleteFailedLaunchOutput(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static string BuildWindowsProcessCommandLine(IReadOnlyList<string> command) =>
        string.Join(" ", command.Select(QuoteCommandArgument));

    internal static IReadOnlyList<string> ResolveWindowsNativeCommand(
        IReadOnlyList<string> command,
        string workingDirectory,
        string? path = null)
    {
        if (command.Count == 0 || string.IsNullOrWhiteSpace(command[0]))
            throw new InvalidOperationException("Conduct loop successor command was empty.");

        var configuredHost = command[0];
        var extension = Path.GetExtension(configuredHost);
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return command;
        }

        var executableName = string.IsNullOrEmpty(extension)
            ? Path.GetFileName(configuredHost)
            : Path.GetFileNameWithoutExtension(configuredHost);
        var searchDirectories = new List<string>();
        var configuredDirectory = Path.GetDirectoryName(configuredHost);
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            searchDirectories.Add(Path.GetFullPath(configuredDirectory, workingDirectory));
        }
        else
        {
            searchDirectories.Add(workingDirectory);
        }

        foreach (var entry in (path ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = entry.Trim('"');
            if (!string.IsNullOrWhiteSpace(directory))
                searchDirectories.Add(directory);
        }

        foreach (var directory in searchDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(directory, executableName + ".exe"));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!File.Exists(candidate))
                continue;

            var resolved = command.ToArray();
            resolved[0] = candidate;
            return resolved;
        }

        throw new InvalidOperationException(
            $"Windows native successor launch requires an executable host; no {executableName}.exe was found for configured host '{configuredHost}'.");
    }

    internal static string BuildWindowsBreakawayCommandLine(
        string cmdPath,
        IReadOnlyList<string> command,
        string stdoutPath,
        string stderrPath)
    {
        var innerCommand = string.Join(" ", command.Select(QuoteCommandArgument)) +
            " 1>" + QuoteCommandArgument(stdoutPath) +
            " 2>" + QuoteCommandArgument(stderrPath);
        return QuoteCommandArgument(cmdPath) + " /d /s /c \"" + innerCommand + "\"";
    }

    private static string BuildWindowsEnvironmentBlock(ConductLoopLaunchRequest request)
    {
        var values = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(
                entry => (string)entry.Key,
                entry => (string?)entry.Value ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
        values["MCG_ORCHESTRATOR_STDOUT_LOG_PATH"] = request.StdoutPath;
        values["MCG_ORCHESTRATOR_STDERR_LOG_PATH"] = request.StderrPath;
        values[BatchNameEnvironmentVariable] = request.Name;
        values[RenewalCountEnvironmentVariable] = request.RenewalCount.ToString(CultureInfo.InvariantCulture);
        values[OrchestratorWorkspace.RepoRootEnvironmentVariable] = request.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(request.ReadyFilePath))
            values[ReadyPathEnvironmentVariable] = request.ReadyFilePath;
        if (!string.IsNullOrWhiteSpace(request.ActivationFilePath))
            values[ActivationPathEnvironmentVariable] = request.ActivationFilePath;
        if (!string.IsNullOrWhiteSpace(request.HandoffToken))
            values[HandoffTokenEnvironmentVariable] = request.HandoffToken;
        if (request.IncumbentProcessId is { } incumbentProcessId)
            values[IncumbentPidEnvironmentVariable] = incumbentProcessId.ToString(CultureInfo.InvariantCulture);
        if (request.AuthorityWaitTimeoutSeconds > 0)
            values[AuthorityWaitTimeoutEnvironmentVariable] =
                request.AuthorityWaitTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        if (request.AdditionalEnvironment is not null)
            foreach (var (key, value) in request.AdditionalEnvironment)
                values[key] = value;

        return WindowsHandleListProcessLauncher.BuildEnvironmentBlock(values);
    }

    private static void AddHandoffEnvironment(
        IDictionary<string, string?> environment,
        ConductLoopLaunchRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ReadyFilePath))
            environment[ReadyPathEnvironmentVariable] = request.ReadyFilePath;
        if (!string.IsNullOrWhiteSpace(request.ActivationFilePath))
            environment[ActivationPathEnvironmentVariable] = request.ActivationFilePath;
        if (!string.IsNullOrWhiteSpace(request.HandoffToken))
            environment[HandoffTokenEnvironmentVariable] = request.HandoffToken;
        if (request.IncumbentProcessId is { } incumbentProcessId)
            environment[IncumbentPidEnvironmentVariable] = incumbentProcessId.ToString(CultureInfo.InvariantCulture);
        if (request.AuthorityWaitTimeoutSeconds > 0)
            environment[AuthorityWaitTimeoutEnvironmentVariable] =
                request.AuthorityWaitTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private static string ProbeProcessJobMembership(IntPtr processHandle)
    {
        if (IsProcessInJob(processHandle, IntPtr.Zero, out var result))
            return result.ToString().ToLowerInvariant();

        return $"unknown(nativeError={Marshal.GetLastWin32Error()})";
    }

    private static ConductLoopHandoffVerification VerifySuccessor(
        ConductLoopLaunchResult result,
        ConductLoopHandoffOptions options,
        long eventCursor)
    {
        var timeout = options.VerificationTimeout <= TimeSpan.Zero
            ? DefaultVerificationTimeout
            : options.VerificationTimeout;
        var hardTimeout = options.VerificationHardTimeout <= TimeSpan.Zero
            ? DefaultVerificationHardTimeout
            : options.VerificationHardTimeout;
        if (hardTimeout < timeout)
            hardTimeout = timeout;

        var (clock, pollWait) = ResolveVerificationTiming(options);
        var started = clock();
        var pendingDeadline = started.Add(timeout);
        var hardDeadline = started.Add(hardTimeout);
        var processAlive = false;
        var stdoutLogExists = false;
        var loopStartJournaled = false;
        var terminalReason = "timeout";
        var pendingEmitted = false;
        var elapsed = TimeSpan.Zero;

        while (true)
        {
            var now = clock();
            elapsed = now - started;
            processAlive = IsProcessAlive(result.ProcessId);
            stdoutLogExists = File.Exists(result.StdoutPath);
            loopStartJournaled = (options.LoopStartProbe ?? HasLoopStartAfterCursor)(options, eventCursor);
            if (loopStartJournaled)
            {
                terminalReason = "loop-start";
                break;
            }
            if (!processAlive)
            {
                terminalReason = "child-dead";
                break;
            }
            if (now >= hardDeadline)
            {
                terminalReason = "alive-timeout";
                break;
            }

            if (!pendingEmitted && now >= pendingDeadline)
            {
                pendingEmitted = true;
                EmitHandoffPending(options, FormatVerificationDetail(
                    processAlive,
                    stdoutLogExists,
                    loopStartJournaled,
                    "pending",
                    elapsed,
                    timeout,
                    hardTimeout));
            }

            pollWait(VerificationPollInterval);
        }

        var detail = FormatVerificationDetail(
            processAlive,
            stdoutLogExists,
            loopStartJournaled,
            terminalReason,
            elapsed,
            timeout,
            hardTimeout);
        return new ConductLoopHandoffVerification(processAlive, stdoutLogExists, loopStartJournaled, detail, terminalReason);
    }

    private static string FormatVerificationDetail(
        bool processAlive,
        bool stdoutLogExists,
        bool loopStartJournaled,
        string terminalReason,
        TimeSpan elapsed,
        TimeSpan timeout,
        TimeSpan hardTimeout) =>
        $"processAlive={ToLowerInvariant(processAlive)} " +
        $"stdoutLogExists={ToLowerInvariant(stdoutLogExists)} " +
        $"loopStartJournaled={ToLowerInvariant(loopStartJournaled)} " +
        $"terminalReason={terminalReason} " +
        $"elapsedSeconds={(int)Math.Max(0, elapsed.TotalSeconds)} " +
        $"legacyTimeoutSeconds={(int)Math.Ceiling(timeout.TotalSeconds)} " +
        $"hardTimeoutSeconds={(int)Math.Ceiling(hardTimeout.TotalSeconds)}";

    private static bool IsProcessAlive(int processId) =>
        ProcessLivenessProbe.Probe(processId) switch
        {
            ProcessLiveness.Live => true,
            ProcessLiveness.Exited => false,
            ProcessLiveness.Unknown => true, // Keep waiting for handoff evidence.
            _ => throw new InvalidOperationException("Unexpected process liveness result.")
        };

    private static long GetConductEventCursor(ConductLoopHandoffOptions options)
    {
        var path = ConductEventsPath(options);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    private static bool HasLoopStartAfterCursor(ConductLoopHandoffOptions options, long cursor)
    {
        var path = ConductEventsPath(options);
        if (!File.Exists(path))
            return false;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (cursor >= 0 && cursor <= stream.Length)
            stream.Position = cursor;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Contains("LOOP_START", StringComparison.Ordinal);
    }

    private static string ConductEventsPath(ConductLoopHandoffOptions options) =>
        Path.Combine(options.LogDirectory, ConductEventLogWriter.CurrentFileName);

    private static WindowsConsoleState ProbeWindowsConsoleState(BoundedWindowsConsoleStateProbe probe)
    {
        var observation = probe.Read();
        return new WindowsConsoleState(observation.WindowPresent ? "present" : "absent", observation.Attached, observation.Visible);
    }

    private static WindowsConsoleObservation ReadWindowsConsoleStateUnbounded()
    {
        var consoleWindow = GetConsoleWindow();
        var consoleProcessIds = new uint[1];
        return new WindowsConsoleObservation(
            consoleWindow != IntPtr.Zero,
            GetConsoleProcessList(consoleProcessIds, 1) > 0,
            consoleWindow != IntPtr.Zero && IsWindowVisible(consoleWindow));
    }

    private static void TryAppendWindowsSpawnEvent(
        ConductLoopLaunchRequest request,
        string detail,
        string eventKind = "loop-handoff-spawn")
    {
        try
        {
            var logDirectory = Path.GetDirectoryName(request.StdoutPath) ?? request.WorkingDirectory;
            var path = Path.Combine(logDirectory, ConductEventLogWriter.CurrentFileName);
            new ConductEventLogWriter(path).Append(eventKind, null, detail);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"LOOP_HANDOFF_SPAWN_DIAGNOSTIC_FAILED error={ex.GetType().Name}:{ex.Message}");
            Console.Error.Flush();
        }
    }

    private static string ToLowerInvariant(bool value) =>
        value ? "true" : "false";

    private sealed record WindowsConsoleState(string Window, bool Attached, bool Visible);

    private static string QuoteCommandArgument(string value)
    {
        if (OperatingSystem.IsWindows())
        {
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
                quoted.Append('\\', backslashes * 2);

            quoted.Append('"');
            return quoted.ToString();
        }

        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    private static void TryRecordHandoffEvent(string runEventStorePath, string status, string detail)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                eventName = "LOOP_HANDOFF",
                status,
                detail
            });
            new SqliteRunEventStore(runEventStorePath).AppendAsync(new RunEventAppend(
                RunEventTypes.ConductorTick,
                GoalId: null,
                Operation: "LOOP_HANDOFF",
                Status: status,
                Detail: detail,
                PayloadJson: payload,
                OccurredAt: DateTimeOffset.UtcNow))
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            EmitJournalFailure(runEventStorePath, status, ex);
        }
    }

    private static void EmitJournalFailure(string runEventStorePath, string status, Exception ex)
    {
        var line =
            $"LOOP_HANDOFF_JOURNAL_FAILED status={status} store={runEventStorePath} error={ex.GetType().Name}:{ex.Message}";
        Console.WriteLine(line);
        Console.Error.WriteLine(line);
        Console.Out.Flush();
        Console.Error.Flush();
    }

    private static void EmitHandoffFailure(string detail)
    {
        var line = $"LOOP_HANDOFF_FAILED {detail}";
        Console.WriteLine(line);
        Console.Error.WriteLine(line);
        Console.Out.Flush();
        Console.Error.Flush();
    }

    private static void EmitHandoffPending(ConductLoopHandoffOptions options, string detail)
    {
        var line = $"LOOP_HANDOFF_PENDING {detail}";
        Console.WriteLine(line);
        Console.Out.Flush();
        TryRecordHandoffEvent(options.RunEventStorePath, "Pending", detail);
        TryAppendConductEvent(options, line);
    }

    private static void TryAppendConductEvent(ConductLoopHandoffOptions options, string line)
    {
        try
        {
            new ConductEventLogWriter(ConductEventsPath(options)).Append("loop-handoff", null, line);
        }
        catch
        {
            // Handoff pending progress is advisory; stdout and run events remain available.
        }
    }

    private static string ToSafeName(string value)
    {
        var chars = value.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var safe = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(safe) ? "conduct-loop" : safe;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(
        IntPtr processHandle,
        IntPtr jobHandle,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);


}
