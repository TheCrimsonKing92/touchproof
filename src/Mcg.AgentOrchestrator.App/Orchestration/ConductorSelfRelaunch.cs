using System.Collections.Immutable;
using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial record ConductorSelfRelaunchOptions(
    string RepositoryRoot,
    string AppProjectPath,
    string AppDllPath,
    string UpdateHeadMarkerScriptPath,
    string ResolveRunDirectoryScriptPath,
    string StateStorePath,
    string AgentCatalogPath,
    string WorkerProfilePath,
    string ModelFunctionCatalogPath,
    string DotnetPath,
    string PowerShellPath,
    ConductLoopHandoffOptions HandoffOptions,
    TimeSpan BuildTimeout = default,
    TimeSpan SelfCheckTimeout = default)
{
    internal string? RequiredCheckoutBranch { get; init; }

    internal ConductorSuccessorStagingOptions Staging => new(
        RepositoryRoot,
        AppProjectPath,
        AppDllPath,
        UpdateHeadMarkerScriptPath,
        ResolveRunDirectoryScriptPath,
        StateStorePath,
        AgentCatalogPath,
        WorkerProfilePath,
        ModelFunctionCatalogPath,
        DotnetPath,
        PowerShellPath,
        BuildTimeout,
        SelfCheckTimeout)
    {
        PrebuiltAppOutputDirectory = PrebuiltAppOutputDirectory,
        LandingAppBuildStore = LandingAppBuildStore,
        RequiredCheckoutBranch = RequiredCheckoutBranch
    };
}

internal sealed partial record ConductorSuccessorStagingOptions(
    string RepositoryRoot,
    string AppProjectPath,
    string AppDllPath,
    string UpdateHeadMarkerScriptPath,
    string ResolveRunDirectoryScriptPath,
    string StateStorePath,
    string AgentCatalogPath,
    string WorkerProfilePath,
    string ModelFunctionCatalogPath,
    string DotnetPath,
    string PowerShellPath,
    TimeSpan BuildTimeout = default,
    TimeSpan SelfCheckTimeout = default);

internal sealed record ConductorSelfRelaunchRequest(
    string GoalId,
    int Tick,
    HomeBuildAdoptionRecord? HomeBuildTarget = null,
    IReadOnlyList<string>? ChangedFiles = null)
{
    internal static ConductorSelfRelaunchRequest ForLanding(ConductorLandingReceipt receipt, int tick, bool changedFilesAvailable) =>
        new(receipt.GoalId, tick, ChangedFiles: changedFilesAvailable ? receipt.ChangedFiles.ToImmutableArray() : null);
}

internal sealed record ConductorPreparedSuccessor(
    string RunDirectory,
    string AppDllPath,
    string RepositoryHead,
    string StagedSourceCommit,
    string SelfCheckDetail,
    IDisposable? RunDirectoryLease = null);

internal sealed record ConductorSelfRelaunchResult(
    bool HandedOff,
    string? FailedPhase,
    string? Reason,
    ConductorLoopHandoffResult? Handoff = null,
    ConductorPreparedSuccessor? Successor = null,
    bool IncumbentCanContinue = true)
{
    internal bool HeldForSupervisor { get; init; }

    public static ConductorSelfRelaunchResult PreparationFailed(string phase, string reason) =>
        new(false, phase, reason);
}

internal static partial class ConductorSelfRelaunch
{
    internal const int MaxHeadMovedStagingAttempts = 3;
    private static readonly TimeSpan DefaultBuildTimeout = TimeSpan.FromMinutes(10);

    internal static Func<ConductorSelfRelaunchRequest, ConductorSelfRelaunchResult> Create(
        ConductorSelfRelaunchOptions options,
        Func<ConductorSuccessorStagingOptions, ConductorPreparedSuccessor>? prepare = null,
        Func<ConductLoopHandoffOptions, ConductorLoopHandoffRequest, ConductorLoopHandoffResult>? handoff = null) =>
        request => TryRelaunch(
            options,
            request,
            prepare ?? (stagingOptions => PrepareSuccessor(stagingOptions)),
            handoff ?? ((handoffOptions, handoffRequest) =>
                ConductorLoopHandoff.Create(handoffOptions)(handoffRequest)));

    internal static ConductorSelfRelaunchResult TryRelaunch(
        ConductorSelfRelaunchOptions options,
        ConductorSelfRelaunchRequest request,
        Func<ConductorSuccessorStagingOptions, ConductorPreparedSuccessor> prepare,
        Func<ConductLoopHandoffOptions, ConductorLoopHandoffRequest, ConductorLoopHandoffResult> handoff)
    {
        ConductorPreparedSuccessor successor;
        try
        {
            successor = prepare(options.Staging);
        }
        catch (ConductorSelfRelaunchPreparationException ex)
        {
            return ConductorSelfRelaunchResult.PreparationFailed(ex.Phase, ex.Message);
        }
        catch (Exception ex)
        {
            return ConductorSelfRelaunchResult.PreparationFailed(
                "build",
                $"{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var commandPrefix = new[] { options.DotnetPath, successor.AppDllPath };
            var handoffOptions = options.HandoffOptions with { SuccessorCommandPrefix = commandPrefix };
            ConductorLoopHandoffResult handoffResult;
            try
            {
                handoffResult = handoff(
                    handoffOptions,
                    new ConductorLoopHandoffRequest(
                        request.Tick,
                        TimeSpan.Zero,
                        Done: 0,
                        LandedGoalDelta: 1));
            }
            catch (Exception ex)
            {
                try
                {
                    handoffOptions.ReacquireCurrentLease?.Invoke();
                }
                catch (Exception reacquireException)
                {
                    throw new InvalidOperationException(
                        "Self-relaunch handoff failed and the incumbent could not reacquire its authority lease.",
                        new AggregateException(ex, reacquireException));
                }

                return new ConductorSelfRelaunchResult(
                    false,
                    "handoff",
                    $"{ex.GetType().Name}: {ex.Message}",
                    Successor: successor);
            }
            return handoffResult.Started
                ? new ConductorSelfRelaunchResult(true, null, null, handoffResult, successor)
                : new ConductorSelfRelaunchResult(
                    false,
                    "handoff",
                    handoffResult.Reason ?? "successor handoff did not start",
                    handoffResult,
                    successor,
                    handoffResult.RollbackSucceeded);
        }
        finally
        {
            successor.RunDirectoryLease?.Dispose();
        }
    }

    internal static ConductorPreparedSuccessor PrepareSuccessor(
        ConductorSuccessorStagingOptions options,
        CancellationToken cancellationToken = default,
        Action<string, string, CancellationToken>? beforeSelfCheck = null,
        ConductorSelfCheckProbe.SuccessorProbeRunner? probeRunner = null,
        Action<string>? recordEvent = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buildTimeout = options.BuildTimeout <= TimeSpan.Zero
            ? DefaultBuildTimeout
            : options.BuildTimeout;
        var selfCheckTimeout = options.SelfCheckTimeout <= TimeSpan.Zero
            ? ConductorSelfCheckProbe.ResolveTimeout(Environment.GetEnvironmentVariable(
                ConductorSelfCheckProbe.SelfCheckTimeoutEnvironmentVariable))
            : options.SelfCheckTimeout;

        var gitHead = ResolveRepositoryHead(options.RepositoryRoot, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (options.RequiredCheckoutBranch is { } requiredBranch)
            {
                var symbolicHead = RootCheckoutLandingGuard.ReadSymbolicHead(GitCli.Run, options.RepositoryRoot);
                var changes = RootCheckoutLandingGuard.ReadTrackedChanges(GitCli.Run, options.RepositoryRoot);
                if (!string.Equals(symbolicHead, $"refs/heads/{requiredBranch}", StringComparison.Ordinal) ||
                    !changes.Succeeded || changes.Paths.Count > 0)
                {
                    var firstPath = changes.Paths.Count > 0
                        ? $"; first changed path: {RootCheckoutLandingGuard.Escape(changes.Paths[0])}" : string.Empty;
                    var inspectionFailure = changes.Succeeded ? string.Empty : $"; inspection failed: {changes.Failure}";
                    throw new ConductorSelfRelaunchPreparationException("build",
                        $"root checkout {RootCheckoutLandingGuard.Escape(options.RepositoryRoot)} must be on {requiredBranch} with no tracked changes before building the successor; found {symbolicHead ?? "detached HEAD or unavailable symbolic HEAD"}{firstPath}{inspectionFailure}");
                }
            }

            var attemptOptions = options;
            var fromStore = options.PrebuiltAppOutputDirectory is null && options.LandingAppBuildStore is not null;
            if (fromStore)
            {
                try
                {
                    attemptOptions = options with
                    {
                        PrebuiltAppOutputDirectory = options.LandingAppBuildStore!.GetOrBuild(
                            options.RepositoryRoot, gitHead, buildTimeout, cancellationToken)
                    };
                }
                catch (LandingAppBuildFailedException ex)
                {
                    EnsureSucceeded("build", "build merged conductor", new CapturedProcessResult(
                        ex.Result.ExitCode, ex.Result.Stdout, ex.Result.Stderr, ex.Result.TimedOut));
                    throw;
                }
            }

            var buildOutputDirectory = Path.Combine(
                Path.GetDirectoryName(options.AppDllPath)
                    ?? throw new ConductorSelfRelaunchPreparationException("build", "App output directory was not configured."),
                $"{gitHead}-{Guid.NewGuid():N}");
            var appDllPath = Path.Combine(buildOutputDirectory, Path.GetFileName(options.AppDllPath));
            var appHeadMarkerPath = appDllPath + ".git-head";
            FileStream? runDirectoryLease = null;
            try
            {
                var build = ProduceBuildOutput(attemptOptions, buildOutputDirectory, buildTimeout, cancellationToken, fromStore);
                EnsureSucceeded("build", "build merged conductor", build);

                var marker = RunPowerShell(
                    options,
                    options.UpdateHeadMarkerScriptPath,
                    [options.RepositoryRoot, appHeadMarkerPath],
                    TimeSpan.FromMinutes(1),
                    cancellationToken);
                EnsureSucceeded("stage", "record conductor git HEAD", marker);

                var resolve = RunPowerShell(
                    options,
                    options.ResolveRunDirectoryScriptPath,
                    [appDllPath],
                    TimeSpan.FromMinutes(2),
                    cancellationToken);
                EnsureSucceeded("stage", "publish content-addressed run directory", resolve);
                var runDirectory = resolve.Stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .LastOrDefault();
                if (string.IsNullOrWhiteSpace(runDirectory))
                {
                    throw new ConductorSelfRelaunchPreparationException(
                        "stage",
                        "Run-directory resolver returned no content-addressed directory.");
                }

                var successorDll = Path.Combine(runDirectory, Path.GetFileName(appDllPath));
                runDirectoryLease = File.Open(successorDll, FileMode.Open, FileAccess.Read, FileShare.Read);
                WholeDirectoryRemoval.Remove(buildOutputDirectory, Path.GetFileName(appDllPath));
                var stagedSourceCommit = ReadStagedMarker(runDirectory, Path.GetFileName(appDllPath));
                if (!stagedSourceCommit.Equals(gitHead, StringComparison.OrdinalIgnoreCase))
                {
                    var refreshedHead = ResolveRepositoryHead(options.RepositoryRoot, cancellationToken);
                    if (refreshedHead.Equals(gitHead, StringComparison.OrdinalIgnoreCase))
                    {
                        throw StagedSourceCommitMismatch(stagedSourceCommit, gitHead);
                    }

                    if (attempt == MaxHeadMovedStagingAttempts)
                    {
                        throw new ConductorSelfRelaunchPreparationException(
                            "stage",
                        $"Repository HEAD kept moving during successor staging after {attempt} attempts. Last heads: {gitHead} -> {refreshedHead}.");
                    }

                    gitHead = refreshedHead;
                    continue;
                }

                beforeSelfCheck?.Invoke(successorDll, gitHead, cancellationToken);
                var probe = ConductorSelfCheckProbe.Probe(
                    probeRunner ?? ((arguments, workingDirectory, timeout, token) =>
                    {
                        var result = RunProcess(options.DotnetPath, arguments, workingDirectory, timeout, token);
                        return new(result.ExitCode, result.Stdout, result.Stderr, result.TimedOut);
                    }),
                    [
                        successorDll,
                        ConductorSuccessorSelfCheck.SubcommandName,
                        options.RepositoryRoot,
                        options.StateStorePath,
                        gitHead,
                        options.AgentCatalogPath,
                        options.WorkerProfilePath,
                        options.ModelFunctionCatalogPath
                    ],
                    options.RepositoryRoot,
                    selfCheckTimeout,
                    recordEvent,
                    cancellationToken);
                if (probe.Result.ExitCode != 0 || probe.Result.TimedOut)
                    throw new ConductorSelfRelaunchPreparationException("self-check", ConductorSelfCheckProbe.FormatFailure(probe));
                var readiness = probe.Result.Stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .LastOrDefault(line => line.StartsWith("LOOP_START ", StringComparison.Ordinal));
                if (readiness is null ||
                    !readiness.Contains($"gitHead={gitHead}", StringComparison.OrdinalIgnoreCase) ||
                    !readiness.Contains($"runDir={Path.TrimEndingDirectorySeparator(runDirectory)}", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConductorSelfRelaunchPreparationException(
                        "self-check",
                        "Successor did not return the compatible LOOP_START readiness contract.");
                }

                var prepared = new ConductorPreparedSuccessor(
                    runDirectory,
                    successorDll,
                    gitHead,
                    stagedSourceCommit,
                    readiness,
                    runDirectoryLease);
                runDirectoryLease = null;
                return prepared;
            }
            finally
            {
                runDirectoryLease?.Dispose();
                WholeDirectoryRemoval.Remove(buildOutputDirectory, Path.GetFileName(appDllPath));
                var repositoryBuildRoot = Path.GetDirectoryName(buildOutputDirectory)!;
                WholeDirectoryRemoval.TryRemoveEmptyDirectory(repositoryBuildRoot);
                WholeDirectoryRemoval.TryRemoveEmptyDirectory(Path.GetDirectoryName(repositoryBuildRoot)!);
            }
        }
    }

    private static string ResolveRepositoryHead(string repositoryRoot, CancellationToken cancellationToken)
    {
        var gitHeadResult = RunProcess(
            "git",
            ["-C", repositoryRoot, "rev-parse", "HEAD"],
            repositoryRoot,
            TimeSpan.FromSeconds(30),
            cancellationToken);
        EnsureSucceeded("build", "resolve merged git HEAD", gitHeadResult);
        var gitHead = gitHeadResult.Stdout.Trim();
        if (string.IsNullOrWhiteSpace(gitHead))
        {
            throw new ConductorSelfRelaunchPreparationException(
                "build",
                "Merged git HEAD was empty.");
        }

        return gitHead;
    }

    internal static string ReadStagedSourceCommit(
        string runDirectory,
        string dllFileName,
        string expectedRepositoryHead)
    {
        var stagedSourceCommit = ReadStagedMarker(runDirectory, dllFileName);
        if (!stagedSourceCommit.Equals(expectedRepositoryHead, StringComparison.OrdinalIgnoreCase))
        {
            throw StagedSourceCommitMismatch(stagedSourceCommit, expectedRepositoryHead);
        }

        return stagedSourceCommit;
    }

    private static string ReadStagedMarker(string runDirectory, string dllFileName)
    {
        var markerPath = Path.Combine(runDirectory, dllFileName + ".git-head");
        string stagedSourceCommit;
        try
        {
            stagedSourceCommit = File.ReadAllText(markerPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConductorSelfRelaunchPreparationException(
                "stage",
                $"Staged source marker could not be read at {markerPath}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(stagedSourceCommit))
        {
            throw new ConductorSelfRelaunchPreparationException(
                "stage",
                $"Staged source marker was empty at {markerPath}.");
        }

        return stagedSourceCommit;
    }

    private static ConductorSelfRelaunchPreparationException StagedSourceCommitMismatch(
        string stagedSourceCommit,
        string expectedRepositoryHead) =>
        new("stage", $"Staged source commit {stagedSourceCommit} did not match repository HEAD {expectedRepositoryHead}.");

    private static CapturedProcessResult RunPowerShell(
        ConductorSuccessorStagingOptions options,
        string scriptPath,
        IReadOnlyList<string> scriptArguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            scriptPath
        };
        arguments.AddRange(scriptArguments);
        return RunProcess(
            options.PowerShellPath,
            arguments,
            options.RepositoryRoot,
            timeout,
            cancellationToken);
    }

    private static CapturedProcessResult RunProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Func<int, IDisposable?>? onStarted = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = (GitExecutable.Prepare(startInfo)
            ? HandleListProcessLauncher.StartSuppressed(startInfo)
            : HandleListProcessLauncher.Start(startInfo))
            ?? throw new InvalidOperationException($"Failed to start {fileName}.");
        IDisposable? launchQos = null;
        try { launchQos = onStarted?.Invoke(process.Id); } catch (Exception) { }
        try
        {
            process.StandardInput.Close();
            var stdoutDrain = PipeDrain.Start(process.StandardOutput, "self-relaunch-stdout-drain");
            var stderrDrain = PipeDrain.Start(process.StandardError, "self-relaunch-stderr-drain");
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token,
                cancellationToken);
            try
            {
                process.WaitForExitAsync(linkedCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch
                {
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return new CapturedProcessResult(
                    -1,
                    stdoutDrain.Text,
                    stderrDrain.Text,
                    TimedOut: true);
            }

            var drainDeadline = Environment.TickCount64 + PipeDrain.DefaultTimeoutMilliseconds;
            var outputDrained = stdoutDrain.Join(drainDeadline);
            var errorDrained = stderrDrain.Join(drainDeadline);
            var stderr = stderrDrain.Text;
            if (!outputDrained || !errorDrained)
            {
                stderr = PipeDrain.AppendDiagnostic(
                    stderr,
                    PipeDrain.DescribeTimeout(
                        "conductor self-relaunch",
                        PipeDrain.DefaultTimeoutMilliseconds,
                        stdoutDrain,
                        stderrDrain));
            }

            return new CapturedProcessResult(
                process.ExitCode,
                stdoutDrain.Text,
                stderr,
                TimedOut: !outputDrained || !errorDrained);
        }
        finally
        {
            try { launchQos?.Dispose(); } catch (Exception) { }
        }
    }

    internal static (int ExitCode, string Stdout, string Stderr, bool TimedOut) RunProcessForTests(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout)
    {
        var result = RunProcess(fileName, arguments, workingDirectory, timeout);
        return (result.ExitCode, result.Stdout, result.Stderr, result.TimedOut);
    }

    private static void EnsureSucceeded(
        string phase,
        string operation,
        CapturedProcessResult result)
    {
        if (result.ExitCode == 0 && !result.TimedOut)
        {
            return;
        }

        var detail = string.IsNullOrWhiteSpace(result.Stderr)
            ? result.Stdout
            : result.Stderr;
        detail = Sanitize(detail);
        if (detail.Length > 1000)
        {
            detail = detail[^1000..];
        }

        throw new ConductorSelfRelaunchPreparationException(
            phase,
            $"{operation} failed exit={result.ExitCode} timedOut={result.TimedOut}: {detail}");
    }

    private static string Sanitize(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private sealed record CapturedProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut = false);
}

internal sealed class ConductorSelfRelaunchPreparationException(string phase, string message)
    : InvalidOperationException(message)
{
    internal string Phase { get; } = phase;
}
