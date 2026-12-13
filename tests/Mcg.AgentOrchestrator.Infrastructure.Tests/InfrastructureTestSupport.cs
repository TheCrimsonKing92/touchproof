global using static InfrastructureTestSupport;

using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

internal static partial class InfrastructureTestSupport
{
private static readonly SemaphoreSlim ProtectedPidEnvironmentLock = new(1, 1);

public static string CaptureConsole(Action action) => AsyncLocalConsoleRouter.Capture(action);

public static string CaptureConsoleError(Action action) => AsyncLocalConsoleRouter.CaptureError(action);

public static ModelRequest TestRequest(ModelOptions? options = null)
{
    return new ModelRequest(
        "system prompt",
        [new ModelMessage("user", "do work")],
        options ?? new ModelOptions(Temperature: 0.2, MaxOutputTokens: 123));
}

public static IEnumerable<string> GetRequiredHeader(HttpRequestMessage request, string name)
{
    return request.Headers.TryGetValues(name, out var values)
        ? values
        : throw new InvalidOperationException($"Header '{name}' was not found.");
}

public static string CreateTempDirectory()
    => SharedTestSupport.CreateTempDirectory();

public static string ResolveDotnetHostPath()
{
    var hostFileName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    var candidates = new List<string?>
    {
        string.Equals(Path.GetFileName(Environment.ProcessPath), hostFileName, StringComparison.OrdinalIgnoreCase)
            ? Environment.ProcessPath
            : null,
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
    };

    foreach (var rootVariable in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT" })
    {
        var root = Environment.GetEnvironmentVariable(rootVariable);
        if (!string.IsNullOrWhiteSpace(root))
        {
            candidates.Add(Path.Combine(root, hostFileName));
        }
    }

    foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                 .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        candidates.Add(Path.Combine(directory, hostFileName));
    }

    var hostPath = candidates.FirstOrDefault(path =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    return hostPath is null
        ? throw new InvalidOperationException("Could not resolve the dotnet host for a managed test process.")
        : Path.GetFullPath(hostPath);
}

// Capture the Git for Windows preparation used by fixture commands without launching Git.
internal static (string Executable, IDictionary<string, string?> Environment) CapturePreparedGitEnvironment()
{
    var startInfo = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true };
    GitExecutable.Prepare(startInfo);
    return (startInfo.FileName, startInfo.Environment);
}

// Compatibility helpers for the existing GoalWorktree fixture commit retry. New verdict paths use
// the typed GitProbeResult directly so stderr, launch, exit, drain, and timeout evidence survive.
public static string? TryGetGitHead(string workingDirectory)
{
    var head = RunGitProbe(workingDirectory, ["rev-parse", "--verify", "HEAD"]);
    return head.Succeeded && !string.IsNullOrWhiteSpace(head.StandardOutput)
        ? head.StandardOutput.Trim()
        : null;
}

public static bool HasNewCommittedCleanGitHead(string workingDirectory, string? previousHead)
{
    var currentHead = TryGetGitHead(workingDirectory);
    if (currentHead is null || string.Equals(currentHead, previousHead, StringComparison.Ordinal))
    {
        return false;
    }

    var status = RunGitProbe(workingDirectory, ["status", "--short"]);
    return status.Succeeded && string.IsNullOrWhiteSpace(status.StandardOutput);
}

internal static WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult RunGitProbe(
    string workingDirectory,
    IReadOnlyList<string> arguments,
    IReadOnlyDictionary<string, string>? commandEnvironment = null,
    Func<Process, bool>? startProcess = null,
    IReadOnlyDictionary<string, string?>? inheritedEnvironment = null,
    Action<string, string>? beforeOwnedCaptureRead = null,
    Action<OwnedProcessGroup.SuspendedProcessStart>? beforeOwnedExitObservation = null,
    IReadOnlyDictionary<string, string?>? verificationEnvironment = null)
{
    var hasSeamOverrideOrHook = InProcessGitFunnel.RealGitOnly || GitProbeSeamScope.Value is not null || startProcess is not null ||
            commandEnvironment is not null || verificationEnvironment is not null ||
            inheritedEnvironment is not null || beforeOwnedCaptureRead is not null ||
            beforeOwnedExitObservation is not null;
    // Canonical metadata forms share the wrapper's refusal policy. Peel expressions
    // retain the older shortcut used by fixture HEAD probes, along with quiet shapes.
    var peelExpression = arguments.Count == 3 && arguments[0] == "rev-parse" &&
        arguments[1] == "--verify" && arguments[2].Contains("^{", StringComparison.Ordinal);
    if (GitMetadataLookup.IsLookupShape(arguments) && !peelExpression)
    {
        if (GitProbeRefFileFastPath.TryAnswerMetadata(workingDirectory, arguments, hasSeamOverrideOrHook, out var metadata))
            return metadata;
    }
    else if (GitProbeRefFileFastPath.TryAnswer(workingDirectory, arguments, hasSeamOverrideOrHook, out var answer))
        return answer;

    var hasProbeHook = startProcess is not null || inheritedEnvironment is not null ||
        verificationEnvironment is not null || beforeOwnedCaptureRead is not null ||
        beforeOwnedExitObservation is not null;

    if (TryServeFixtureGit(workingDirectory, arguments, commandEnvironment,
            hasProbeHook, out var fixtureAnswer, out var decline))
        return fixtureAnswer;

    InProcessGitFunnel.RecordLaunch(arguments, decline, GitProbeLaunchCounterScope.Value is not null);
    RecordGitProbeLaunch();
    var seam = GitProbeSeamScope.Value;
    inheritedEnvironment ??= seam?.InheritedEnvironment;
    startProcess ??= seam?.StartProcess;
    var executable = ResolveNativeGitExecutable(verificationEnvironment ?? inheritedEnvironment);
    var effectiveArguments = new[]
    {
        "-c", "core.fsmonitor=false",
        "-c", "core.longpaths=true",
        "-c", "gc.auto=0",
        "-c", "maintenance.auto=false"
    }.Concat(arguments).ToArray();
    var command = FormatCommand(executable, effectiveArguments);
    var commandEnvironmentNames = commandEnvironment is null
        ? "none"
        : string.Join(',', commandEnvironment.Keys.Order(StringComparer.Ordinal));
    var environmentContract = verificationEnvironment is not null
        ? "explicit=ConfigureHermeticVerificationEnvironment"
        : "allow=PATH,PATHEXT,SystemRoot,WINDIR,COMSPEC,TEMP,TMP; " +
          "pinned=GIT_CONFIG_NOSYSTEM,GIT_CONFIG_GLOBAL,GIT_TERMINAL_PROMPT,GCM_INTERACTIVE,GIT_OPTIONAL_LOCKS,LC_ALL,LANG; " +
          "repositorySelection=unset; command=" + commandEnvironmentNames;
    var startInfo = new ProcessStartInfo
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        WorkingDirectory = workingDirectory
    };

    if (verificationEnvironment is not null)
    {
        startInfo.Environment.Clear();
        foreach (var (name, value) in verificationEnvironment)
        {
            if (value is not null) startInfo.Environment[name] = value;
        }
    }
    else
    {
        var allowedEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in new[] { "PATH", "PATHEXT", "SystemRoot", "WINDIR", "COMSPEC", "TEMP", "TMP" })
        {
            var found = inheritedEnvironment is null
                ? startInfo.Environment.TryGetValue(variable, out var value)
                : inheritedEnvironment.TryGetValue(variable, out value);
            if (found && !string.IsNullOrWhiteSpace(value))
            {
                allowedEnvironment[variable] = value;
            }
        }

        startInfo.Environment.Clear();
        foreach (var (name, value) in allowedEnvironment)
        {
            startInfo.Environment[name] = value;
        }

        if (commandEnvironment is not null)
        {
            foreach (var (name, value) in commandEnvironment)
            {
                startInfo.Environment[name] = value;
            }
        }

        foreach (var variable in new[]
                 {
                     "GIT_DIR",
                     "GIT_WORK_TREE",
                     "GIT_INDEX_FILE",
                     "GIT_OBJECT_DIRECTORY",
                     "GIT_ALTERNATE_OBJECT_DIRECTORIES",
                     "GIT_COMMON_DIR"
                 })
        {
            startInfo.Environment.Remove(variable);
        }

        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "Never";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANG"] = "C";
    }

    foreach (var argument in effectiveArguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    if (OperatingSystem.IsWindows() && startProcess is null)
    {
        return RunGitProbeWithOwnedFileCapture(
            startInfo,
            workingDirectory,
            command,
            environmentContract + "; capture=owned-file-handles; inheritedHandles=stdout,stderr",
            beforeOwnedCaptureRead,
            beforeOwnedExitObservation,
            arguments.Count > 0 ? arguments[0] : string.Empty);
    }

    startInfo.RedirectStandardInput = true;
    startInfo.RedirectStandardOutput = true;
    startInfo.RedirectStandardError = true;
    startInfo.StandardOutputEncoding = Encoding.UTF8;
    startInfo.StandardErrorEncoding = Encoding.UTF8;

    Process? process = null;
    var processStarted = false;
    int? childProcessId = null;
    DateTimeOffset? childStartedAt = null;
    var observation = new GitProbeObservationRecorder(seam);
    var timedOut = false;
    var drainTimedOut = false;
    var drainFailed = false;
    var standardOutputCapture = CapturedStream.Empty;
    var standardErrorCapture = CapturedStream.Empty;
    int? observedExitCode = null;
    try
    {
        process = new Process { StartInfo = startInfo };
        processStarted = (startProcess ?? (static candidate => candidate.Start()))(process);
        command = FormatCommand(startInfo.FileName, startInfo.ArgumentList);
        if (!processStarted)
        {
            return WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.NotStarted(
                command,
                "Process.Start returned false.") with
                {
                    Executable = startInfo.FileName,
                    Arguments = startInfo.ArgumentList.ToArray(),
                    RepositoryDirectory = Path.GetFullPath(workingDirectory),
                    EnvironmentContract = environmentContract,
                    Observations = observation.Snapshot
                };
        }

        childProcessId = process.Id;
        try
        {
            childStartedAt = process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            childStartedAt = null;
        }
        HostCapacitySlotGitCensus.RecordProbeLaunch(
            arguments.Count > 0 ? arguments[0] : string.Empty, childProcessId, childStartedAt, arguments);

        process.StandardInput.Close();
        var outputTask = CaptureStreamAsync(seam?.CaptureStream?.Invoke(process.StandardOutput.BaseStream)
            ?? process.StandardOutput.BaseStream);
        var errorTask = CaptureStreamAsync(seam?.CaptureStream?.Invoke(process.StandardError.BaseStream)
            ?? process.StandardError.BaseStream);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            timedOut = observation.Wait(() =>
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                return true;
            }, isDeadlineCancellation: ex => ex is OperationCanceledException && timeout.IsCancellationRequested) == false;
            if (timedOut)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }

        var drainTask = Task.WhenAll(outputTask, errorTask);
        var drainCompleted = (seam?.WaitForDrain ?? (run => run()))(() =>
            Task.WhenAny(drainTask, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult() == drainTask);
        drainTimedOut = !drainCompleted;
        drainFailed =
            (drainCompleted && drainTask.IsFaulted) ||
            outputTask.IsFaulted ||
            errorTask.IsFaulted;
        var drainError = drainFailed
            ? string.Join(
                " | ",
                new[] { outputTask.Exception?.GetBaseException().Message, errorTask.Exception?.GetBaseException().Message }
                    .Where(message => !string.IsNullOrWhiteSpace(message)))
            : string.Empty;
        standardOutputCapture = outputTask.IsCompletedSuccessfully ? outputTask.Result : CapturedStream.Empty;
        standardErrorCapture = errorTask.IsCompletedSuccessfully ? errorTask.Result : CapturedStream.Empty;
        observedExitCode = observation.ReadExitCode(() => process.HasExited ? process.ExitCode : null);
        var standardOutput = Encoding.UTF8.GetString(standardOutputCapture.Prefix);
        var childStandardError = Encoding.UTF8.GetString(standardErrorCapture.Prefix);
        var standardError = errorTask.IsCompletedSuccessfully
            ? string.Join(" | ", new[] { childStandardError, drainError }.Where(value => !string.IsNullOrWhiteSpace(value)))
            : drainError;
        standardError = string.Join(" | ", new[] { standardError, observation.Snapshot.FailureMessages }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var boundedOutput = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardOutput);
        var boundedError = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardError);
        return new WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult(
            command,
            ProcessStarted: true,
            ExitCode: observedExitCode,
            StandardOutput: boundedOutput,
            StandardError: boundedError,
            DrainTimedOut: !drainCompleted,
            TimedOut: timedOut,
            DrainFailed: drainFailed,
            EnvironmentContract: environmentContract,
            Executable: startInfo.FileName,
            Arguments: startInfo.ArgumentList.ToArray(),
            RepositoryDirectory: Path.GetFullPath(workingDirectory),
            StandardOutputByteCount: standardOutputCapture.ByteCount,
            StandardErrorByteCount: standardErrorCapture.ByteCount,
            StandardOutputTruncated: standardOutputCapture.PrefixTruncated || boundedOutput.Length != standardOutput.Length,
            StandardErrorTruncated: standardErrorCapture.PrefixTruncated || boundedError.Length != standardError.Length,
            ChildProcessId: childProcessId,
            ChildStartedAt: childStartedAt,
            Classification: ClassifyGitProbe(
                processStarted: true,
                observedExitCode,
                timedOut,
                drainTimedOut: !drainCompleted,
                drainFailed,
                observation.Snapshot.Failed),
            Observations: observation.Snapshot);
    }
    catch (Exception ex)
    {
        if (processStarted && process is not null && !observation.Snapshot.Exit.Attempted)
        {
            observedExitCode = observation.ReadExitCode(() => process.HasExited ? process.ExitCode : null);
        }

        var standardOutput = Encoding.UTF8.GetString(standardOutputCapture.Prefix);
        var boundedOutput = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardOutput);
        var boundedError = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(ex.Message);
        return new WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult(
            command,
            processStarted,
            observedExitCode,
            boundedOutput,
            boundedError,
            DrainTimedOut: drainTimedOut,
            TimedOut: timedOut,
            DrainFailed: drainFailed,
            EnvironmentContract: environmentContract,
            Executable: startInfo.FileName,
            Arguments: startInfo.ArgumentList.ToArray(),
            RepositoryDirectory: Path.GetFullPath(workingDirectory),
            StandardOutputByteCount: standardOutputCapture.ByteCount,
            StandardOutputTruncated: standardOutputCapture.PrefixTruncated || boundedOutput.Length != standardOutput.Length,
            StandardErrorByteCount: Encoding.UTF8.GetByteCount(ex.Message),
            StandardErrorTruncated: boundedError.Length != ex.Message.Length,
            ChildProcessId: childProcessId,
            ChildStartedAt: childStartedAt,
            Classification: ClassifyGitProbe(processStarted, observedExitCode, timedOut,
                drainTimedOut, drainFailed, observationFailed: true),
            Observations: observation.Snapshot);
    }
    finally
    {
        process?.Dispose();
    }
}

internal static WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult RunGitProbeWithOwnedFileCapture(
    ProcessStartInfo startInfo,
    string workingDirectory,
    string command,
    string environmentContract,
    Action<string, string>? beforeCaptureRead,
    Action<OwnedProcessGroup.SuspendedProcessStart>? beforeExitObservation,
    string subcommand)
{
    var repositoryDirectory = Path.GetFullPath(workingDirectory);
    // Capture files must live outside the probed repository tree. Seeded-repository fixtures
    // copy .git while probes are active; putting transient captures in Git metadata makes that
    // copy race probe cleanup even though the files are not tracked.
    var captureDirectory = Path.GetTempPath();
    var captureIdentity = $".mcg-git-probe-{Guid.NewGuid():N}";
    var standardOutputPath = Path.Combine(captureDirectory, captureIdentity + ".stdout");
    var standardErrorPath = Path.Combine(captureDirectory, captureIdentity + ".stderr");
    OwnedProcessGroup.SuspendedProcessStart? launch = null;
    Process? process = null;
    FileStream? standardOutputStream = null;
    FileStream? standardErrorStream = null;
    var processStarted = false;
    int? childProcessId = null;
    DateTimeOffset? childStartedAt = null;
    var seam = GitProbeSeamScope.Value;
    var observation = new GitProbeObservationRecorder(seam);
    var timedOut = false;
    var drainFailed = false;
    var standardOutputCapture = CapturedStream.Empty;
    var standardErrorCapture = CapturedStream.Empty;
    int? observedExitCode = null;
    try
    {
        launch = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(
            startInfo,
            standardOutputPath,
            standardErrorPath);
        process = launch.Process;
        processStarted = true;
        childProcessId = process.Id;
        try
        {
            childStartedAt = process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            childStartedAt = null;
        }
        HostCapacitySlotGitCensus.RecordProbeLaunch(subcommand, childProcessId, childStartedAt, startInfo.ArgumentList);
        standardOutputStream = OpenRetainedCaptureStream(standardOutputPath);
        standardErrorStream = OpenRetainedCaptureStream(standardErrorPath);
        command = FormatCommand(startInfo.FileName, startInfo.ArgumentList);

        launch.Resume();
        timedOut = observation.Wait(() => launch.WaitForOwnedExit(TimeSpan.FromSeconds(60))) == false;
        if (timedOut)
        {
            launch.Group.Kill();
            _ = observation.Wait(() => launch.WaitForOwnedExit(TimeSpan.FromSeconds(5)), cleanup: true);
        }

        beforeCaptureRead?.Invoke(standardOutputPath, standardErrorPath);
        beforeExitObservation?.Invoke(launch);
        try
        {
            standardOutputCapture = CaptureStreamAsync(seam?.CaptureStream?.Invoke(standardOutputStream)
                ?? standardOutputStream).GetAwaiter().GetResult();
            standardErrorCapture = CaptureStreamAsync(seam?.CaptureStream?.Invoke(standardErrorStream)
                ?? standardErrorStream).GetAwaiter().GetResult();
        }
        catch
        {
            drainFailed = true;
            throw;
        }
        observedExitCode = observation.ReadExitCode(launch.TryReadOwnedExitCode);
        var standardOutput = Encoding.UTF8.GetString(standardOutputCapture.Prefix);
        var standardError = string.Join(" | ", new[]
            { Encoding.UTF8.GetString(standardErrorCapture.Prefix), observation.Snapshot.FailureMessages }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var boundedOutput = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardOutput);
        var boundedError = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardError);
        return new WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult(
            command,
            ProcessStarted: true,
            ExitCode: observedExitCode,
            StandardOutput: boundedOutput,
            StandardError: boundedError,
            DrainTimedOut: false,
            TimedOut: timedOut,
            DrainFailed: false,
            EnvironmentContract: environmentContract,
            Executable: startInfo.FileName,
            Arguments: startInfo.ArgumentList.ToArray(),
            RepositoryDirectory: repositoryDirectory,
            StandardOutputByteCount: standardOutputCapture.ByteCount,
            StandardErrorByteCount: standardErrorCapture.ByteCount,
            StandardOutputTruncated: standardOutputCapture.PrefixTruncated || boundedOutput.Length != standardOutput.Length,
            StandardErrorTruncated: standardErrorCapture.PrefixTruncated || boundedError.Length != standardError.Length,
            ChildProcessId: childProcessId,
            ChildStartedAt: childStartedAt,
            Classification: ClassifyGitProbe(
                processStarted: true,
                observedExitCode,
                timedOut,
                drainTimedOut: false,
                drainFailed: false,
                observation.Snapshot.Failed),
            Observations: observation.Snapshot);
    }
    catch (Exception ex)
    {
        if (processStarted && launch is not null && !observation.Snapshot.Exit.Attempted)
        {
            observedExitCode = observation.ReadExitCode(launch.TryReadOwnedExitCode);
        }

        var standardOutput = Encoding.UTF8.GetString(standardOutputCapture.Prefix);
        var boundedOutput = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(standardOutput);
        var boundedError = WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult.BoundDiagnostic(ex.Message);
        return new WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult(
            command,
            processStarted,
            observedExitCode,
            boundedOutput,
            boundedError,
            DrainTimedOut: false,
            TimedOut: timedOut,
            DrainFailed: drainFailed,
            EnvironmentContract: environmentContract,
            Executable: startInfo.FileName,
            Arguments: startInfo.ArgumentList.ToArray(),
            RepositoryDirectory: repositoryDirectory,
            StandardOutputByteCount: standardOutputCapture.ByteCount,
            StandardOutputTruncated: standardOutputCapture.PrefixTruncated || boundedOutput.Length != standardOutput.Length,
            StandardErrorByteCount: Encoding.UTF8.GetByteCount(ex.Message),
            StandardErrorTruncated: boundedError.Length != ex.Message.Length,
            ChildProcessId: childProcessId,
            ChildStartedAt: childStartedAt,
            Classification: ClassifyGitProbe(processStarted, observedExitCode, timedOut,
                drainTimedOut: false, drainFailed, observationFailed: true),
            Observations: observation.Snapshot);
    }
    finally
    {
        standardOutputStream?.Dispose();
        standardErrorStream?.Dispose();
        launch?.Dispose();
        TryDeleteCaptureFile(standardOutputPath);
        TryDeleteCaptureFile(standardErrorPath);
    }
}

private static FileStream OpenRetainedCaptureStream(string path) =>
    new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        bufferSize: 4096,
        FileOptions.SequentialScan);

private static void TryDeleteCaptureFile(string path)
{
    try
    {
        File.Delete(path);
    }
    catch
    {
        // Best-effort cleanup: do not hide the probe result if a failed child still holds a temporary capture.
    }
}

private static string ResolveNativeGitExecutable(
    IReadOnlyDictionary<string, string?>? inheritedEnvironment)
{
    string? path = null;
    if (inheritedEnvironment is not null)
    {
        path = inheritedEnvironment
            .FirstOrDefault(pair => string.Equals(pair.Key, "PATH", StringComparison.OrdinalIgnoreCase))
            .Value;
    }

    path ??= Environment.GetEnvironmentVariable("PATH");
    var executableName = OperatingSystem.IsWindows() ? "git.exe" : "git";
    foreach (var directory in (path ?? string.Empty)
                 .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var candidate = Path.Combine(directory.Trim('"'), executableName);
        if (File.Exists(candidate))
        {
            return Path.GetFullPath(candidate);
        }
    }

    return executableName;
}

private static string FormatCommand(string executable, IEnumerable<string> arguments) =>
    $"{executable} {string.Join(' ', arguments)}";

private static async Task<CapturedStream> CaptureStreamAsync(Stream stream)
{
    const int maximumRetainedBytes = 16 * 1024;
    var readBuffer = new byte[8192];
    using var retained = new MemoryStream(maximumRetainedBytes);
    long byteCount = 0;
    var prefixTruncated = false;
    int read;
    while ((read = await stream.ReadAsync(readBuffer).ConfigureAwait(false)) > 0)
    {
        byteCount += read;
        var retainCount = Math.Min(read, maximumRetainedBytes - (int)retained.Length);
        if (retainCount > 0)
        {
            retained.Write(readBuffer, 0, retainCount);
        }

        prefixTruncated |= retainCount != read;
    }

    return new CapturedStream(byteCount, retained.ToArray(), prefixTruncated);
}

private sealed record CapturedStream(long ByteCount, byte[] Prefix, bool PrefixTruncated)
{
    internal static CapturedStream Empty { get; } = new(0, [], false);
}

private static WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification ClassifyGitProbe(
    bool processStarted,
    int? exitCode,
    bool timedOut,
    bool drainTimedOut,
    bool drainFailed,
    bool observationFailed = false)
{
    if (!processStarted)
        return WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.LaunchFailure;
    if (timedOut)
        return WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.ProcessTimeout;
    if (drainTimedOut)
        return WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.DrainTimeout;
    if (drainFailed)
        return WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.DrainFailure;
    // Truthful classification only. The intermittent mechanism remains undetermined in backlog
    // 22c3bce5389945cfba06bf2e6fb9c207; valid output cannot replace a confirmed zero exit.
    if (observationFailed || exitCode is null)
        return WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.ProcessObservationFailure;
    return exitCode == 0
        ? WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.Success
        : WorkerDispatchTestsSeededRepositoryFactory.GitProbeClassification.NonZeroExit;
}

public static IDisposable ClearProtectedPidEnvironment()
{
    ProtectedPidEnvironmentLock.Wait();
    var previous = Environment.GetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedPidVariable);
    var previousTicks = Environment.GetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedStartTicksVariable);
    Environment.SetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedPidVariable, null);
    Environment.SetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedStartTicksVariable, null);
    return new EnvironmentRestore(CliProtectedProcessEnvironment.ProtectedPidVariable, previous,
        ProtectedPidEnvironmentLock, CliProtectedProcessEnvironment.ProtectedStartTicksVariable, previousTicks);
}

public static OrchestratorWorkspace CreateRefinedWorkspace(string root)
    => (OrchestratorWorkspace)SharedTestSupport.CreateRefinedWorkspaceOpaque(root);

public static Goal MarkGoalRefined(
    AgentOrchestratorKernel kernel,
    Goal goal,
    string? decision = null)
{
    kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
        goal.Objective,
        [decision ?? "Test fixture goal is already refined."],
        VerificationClass.TestVerifiable,
        [],
        []));
    return goal;
}

public static void SeedLocalSkillCatalog(string workingDirectory)
    => SharedTestSupport.SeedLocalSkillCatalog(workingDirectory);

public static SqliteOrchestratorStateRepository CreateMigratedStateRepository(
    string databasePath,
    Action<string>? statementObserver = null,
    SqliteWriteTelemetryOptions? telemetryOptions = null,
    Action? beforeOutboxCommit = null)
{
    _ = StateDbMigrations.EnsureUpToDate(databasePath);
    return new SqliteOrchestratorStateRepository(
        databasePath,
        statementObserver,
        telemetryOptions,
        beforeOutboxCommit);
}

public static void CreateVersion7StateOutboxFixture(
    string databasePath,
    bool includeOutboxIndex = true)
{
    _ = StateDbMigrations.EnsureUpToDate(databasePath);
    using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath};Mode=ReadWrite;Pooling=False");
    connection.Open();

    static void Execute(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    Execute(connection, "BEGIN IMMEDIATE");
    try
    {
        Execute(connection, """
            CREATE TABLE state_outbox_v7 (
                id           TEXT PRIMARY KEY,
                kind         TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                created_at   TEXT NOT NULL
            )
            """);
        Execute(connection, """
            INSERT INTO state_outbox_v7 (id, kind, payload_json, created_at)
            SELECT id, kind, payload_json, created_at
            FROM state_outbox
            """);
        Execute(connection, "DROP TABLE state_outbox");
        Execute(connection, "ALTER TABLE state_outbox_v7 RENAME TO state_outbox");
        if (includeOutboxIndex)
            Execute(connection, "CREATE INDEX ix_state_outbox_kind ON state_outbox(kind)");
        Execute(connection, "DELETE FROM schema_migrations WHERE migration_number > 7");
        Execute(connection, "COMMIT");
    }
    catch
    {
        try { Execute(connection, "ROLLBACK"); } catch { }
        throw;
    }
}

public static void SeedSpecRefinerBinding(OrchestratorWorkspace workspace)
    => SharedTestSupport.SeedSpecRefinerBinding(workspace);

public static string BacklogStorePathFor(string root) =>
    Path.Combine(root, ".orchestrator", "backlog.db");

// Seeds the SQLite backlog store under <root> from a "## Heading\nbody" markdown string, so tests can
// keep their existing fixtures while the planners read from the store instead of a BACKLOG.md file.
public static void SeedBacklog(string root, string markdown)
{
    var store = new BacklogStore(BacklogStorePathFor(root));
    string? title = null;
    var body = new System.Text.StringBuilder();
    void Flush()
    {
        if (title is not null)
        {
            store.AddAsync(title, body.ToString().Trim()).GetAwaiter().GetResult();
        }
    }

    foreach (var raw in markdown.Split('\n'))
    {
        var line = raw.TrimEnd('\r');
        if (line.StartsWith("## ", StringComparison.Ordinal))
        {
            Flush();
            title = line[3..].Trim();
            body.Clear();
        }
        else if (title is not null && !line.StartsWith("# ", StringComparison.Ordinal))
        {
            body.AppendLine(line);
        }
    }

    Flush();
}

public static int GetAvailablePort()
    => SharedTestSupport.GetAvailablePort();

public static string FindRepositoryRoot()
    => SharedTestSupport.FindRepositoryRoot();

internal static JsonElement FindLocalResidualPartition(JsonElement partitions) =>
    Assert.Single(partitions.EnumerateArray(), partition =>
        partition.TryGetProperty("additionalFilters", out var filters) && filters.EnumerateArray().Any(filter =>
            filter.GetString()!.Split('&').Any(term => term.StartsWith("Isolation!=", StringComparison.Ordinal))));

}

internal sealed class EnvironmentRestore(string variableName, string? previousValue, SemaphoreSlim gate,
    string? secondVariableName = null, string? secondPreviousValue = null) : IDisposable
{
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Environment.SetEnvironmentVariable(variableName, previousValue);
        if (secondVariableName is not null)
            Environment.SetEnvironmentVariable(secondVariableName, secondPreviousValue);
        gate.Release();
        _disposed = true;
    }
}

internal sealed class CapturingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

    public CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
    {
        _responseFactory = responseFactory;
    }

    public HttpRequestMessage? LastRequest { get; private set; }

    public string? LastBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        LastBody = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return _responseFactory(request);
    }
}

// EnvMutationLaneAuditGuardTestsForLaneA identifies environment writes by owning type and member.
internal static partial class InfrastructureTestSupport
{
internal static GitCli.GitResult RunFixtureGit(
    string workingDirectory, string[] arguments,
    Func<GitCli.GitResult>? fallback = null, IReadOnlyDictionary<string, string>? identity = null)
    => RunGitProbe(fallback ?? (() => GitCli.Run(workingDirectory, arguments)), workingDirectory, arguments, identity);

private static GitCli.GitResult RunGitProbe(
    Func<GitCli.GitResult> fallback, string workingDirectory, IReadOnlyList<string> arguments,
    IReadOnlyDictionary<string, string>? identity)
{
    var hasCounter = GitProbeLaunchCounterScope.Value is not null;
    if (InProcessGitFunnel.PreservesCensusLaunches)
    {
        // The fixture runner owns intentional census launches. Keep them in the
        // recorder while the fallback observer reports calls declined by the funnel.
        var reason = InProcessGitFunnel.EligibilityDecline(GitProbeSeamScope.Value is not null,
            hasCounter: true, identity)
            ?? throw new InvalidOperationException("A census-preserving Git launch requires a reason.");
        InProcessGitFunnel.RecordDirectLaunch(arguments, reason, hasCounter);
        return fallback();
    }

    if (TryServeFixtureGit(workingDirectory, arguments, identity,
            hasProbeHook: false, out var result, out var decline))
        return new(result.ExitCode ?? -1, result.StandardOutput, result.StandardError,
            result.DrainTimedOut, result.ProcessStarted);

    InProcessGitFunnel.RecordLaunch(arguments, decline, hasCounter);
    return fallback();
}

private static bool TryServeFixtureGit(
    string workingDirectory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? commandEnvironment,
    bool hasProbeHook, out WorkerDispatchTestsSeededRepositoryFactory.GitProbeResult result,
    out InProcessGitFunnel.DeclineReason decline)
{
    result = null!;
    var reason = InProcessGitFunnel.EligibilityDecline(GitProbeSeamScope.Value is not null || hasProbeHook,
        GitProbeLaunchCounterScope.Value is not null, commandEnvironment);
    if (reason is null && InProcessGitFunnel.TryServe(workingDirectory, arguments, commandEnvironment,
            () => ResolveNativeGitExecutable(null), out result, out reason))
    {
        decline = default;
        return true;
    }
    decline = reason ?? throw new InvalidOperationException("A fixture Git decline requires a reason.");
    return false;
}
}
