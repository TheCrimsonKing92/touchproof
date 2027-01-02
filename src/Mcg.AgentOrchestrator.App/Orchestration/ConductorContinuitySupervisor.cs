using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal interface IConductorSupervisorProcessHost
{
    Task<ConductorSupervisorProcessResult> RunAsync(
        ConductorSupervisorProcessRequest request,
        CancellationToken cancellationToken);
}

internal sealed record ConductorSupervisorProcessRequest(
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string ExitArtifactPath,
    string StdoutPath,
    string StderrPath,
    IReadOnlyList<string>? CommandPrefix = null,
    Action<string>? OnStandardOutputLine = null,
    Action<int>? OnProcessStarted = null,
    IReadOnlyDictionary<string, string>? AdditionalEnvironment = null)
{
    internal CancellationToken TickStallStop { get; init; }
}

internal sealed record ConductorSupervisorProcessResult(
    int ExitCode,
    int ProcessId,
    string StdoutPath = "",
    string StderrPath = "",
    bool TerminationConfirmed = true,
    DateTimeOffset? ProcessStartedAt = null,
    bool ForcedStop = false,
    bool ExitCodeObserved = true);

internal sealed record ConductorContinuityExitArtifact(
    string StopReason,
    int Ticks,
    int Done,
    bool RestartRequested,
    [property: JsonPropertyName("landedGoals")] int LandedGoals = 0,
    HomeBuildAdoptionRecord? HomeBuildTarget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResolverObservationHandoff = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PendingSelfRelaunchState? PendingSelfRelaunch = null)
{
    public static void Write(string path, ConductorContinuityExitArtifact artifact)
    {
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(artifact));
    }

    public static ConductorContinuityExitArtifact? TryRead(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<ConductorContinuityExitArtifact>(File.ReadAllText(path))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed partial class ConductorContinuitySupervisor(
    IConductorSupervisorProcessHost processHost,
    IRunEventStore eventStore,
    TimeProvider? timeProvider = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    int maxUnexpectedRestarts = 3,
    TimeSpan? restartWindow = null,
    int maxRenewalsWithoutProgress = ConductorLoopHandoff.DefaultMaxRenewalsWithoutLanding,
    Func<CancellationToken, ConductorPreparedSuccessor>? stageSuccessor = null,
    Action<string, string?, string>? appendConductEvent = null,
    TimeSpan? readinessTimeout = null,
    int maxConsecutiveStagingFailures = 2,
    string? dotnetPath = null,
    int? activationHealthyTicks = null,
    Func<TimeSpan, CancellationToken, Task>? activationDelay = null,
    TimeSpan? activationStallTimeout = null,
    Action<string>? raiseActivationAttention = null,
    TimeSpan? tickStallBudget = null,
    Func<TimeSpan, CancellationToken, Task>? tickStallDelay = null,
    IConductorDiagnosticDumpCapture? dumpCapture = null,
    ConductorSupervisorHandoffOptions? supervisorHandoff = null,
    TimeSpan? outputSilenceBudget = null,
    Action<ProtectedProcessIdentity>? bindProtectedIdentity = null,
    Func<IReadOnlyList<StoreSetupPlanEntry>>? inspectStores = null,
    ConductorHandoffSchemaUpgrade? schemaUpgrade = null,
    Func<Action<string, string, CancellationToken>, CancellationToken, ConductorPreparedSuccessor>? stageSuccessorWithHook = null,
    string? stopFilePath = null,
    Func<string, string, IReadOnlyList<string>>? changedPathsBetween = null,
    TimeSpan? successorExitRetryDelay = null,
    Action<string, string, string>? raiseEscalationAttention = null,
    Func<string, string, IReadOnlyCollection<string>?, ConductorRunClosureVerdict>? verifyRunClosure = null,
    HomeBuildAdoptionPublisher? homeBuildPublisher = null,
    HomeBuildFollowerSuccessorSource? homeBuildFollower = null)
{
    public const string ChildFlag = "--continuity-child";
    public const string ExitArtifactFlag = "--continuity-exit-artifact";
    internal const string ResolverObservationHandoffPrefix = "--pretester-resolver-handoff=";
    internal const string LoopReadyLinePrefix = "LOOP_READY ";
    internal const string StdoutLogPathEnvironmentVariable = "MCG_ORCHESTRATOR_STDOUT_LOG_PATH";
    internal const string StderrLogPathEnvironmentVariable = "MCG_ORCHESTRATOR_STDERR_LOG_PATH";
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly TimeSpan _restartWindow = restartWindow ?? TimeSpan.FromMinutes(10);
    private readonly TimeSpan _readinessTimeout = readinessTimeout ?? TimeSpan.FromMinutes(2);
    private readonly int _activationHealthyTicks = Math.Max(1, activationHealthyTicks ?? ResolveActivationHealthyTicks(
        Environment.GetEnvironmentVariable(ActivationHealthyTicksEnvironmentVariable)));
    private readonly Func<TimeSpan, CancellationToken, Task> _activationDelay = activationDelay ??
        ((duration, token) => Task.Delay(duration, timeProvider ?? TimeProvider.System, token));
    private readonly TimeSpan _activationStallTimeout = activationStallTimeout ?? readinessTimeout ??
        ResolveActivationStallTimeout(Environment.GetEnvironmentVariable(ActivationStallTimeoutEnvironmentVariable));
    private readonly Action<string>? _raiseActivationAttention = raiseActivationAttention;
    private readonly TimeSpan _tickStallBudget = tickStallBudget ?? ResolveTickStallBudget(
        Environment.GetEnvironmentVariable(TickStallBudgetEnvironmentVariable));
    private readonly Func<TimeSpan, CancellationToken, Task> _tickStallDelay = tickStallDelay ??
        ((duration, token) => Task.Delay(duration, timeProvider ?? TimeProvider.System, token));
    private readonly IConductorDiagnosticDumpCapture _dumpCapture = dumpCapture ??
        new DotnetDumpConductorDiagnosticDumpCapture();
    private readonly string _dotnetPath = dotnetPath ??
        Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DOTNET_PATH") ??
        "dotnet";

    private void RaiseEscalationAttention(string kind, string reason, int attempt)
    {
        try
        {
            raiseEscalationAttention?.Invoke($"Continuity supervisor escalated: {kind}",
                $"{reason}. No running conductor is supervised.",
                $"conductor-supervisor-escalated:{kind}:{attempt}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[conduct supervisor] Could not raise escalation attention: {ex.Message}");
        }
    }

    public static bool ShouldSupervise(
        IReadOnlyList<string> args,
        bool authorityTransferRequested) =>
        ConductCommandArguments.IsLoop(args) &&
        args.Any(arg => arg.Equals("--loop", StringComparison.OrdinalIgnoreCase)) &&
        !args.Any(arg => arg.Equals(ChildFlag, StringComparison.OrdinalIgnoreCase)) &&
        !authorityTransferRequested;

    public async Task<int> RunAsync(
        IReadOnlyList<string> args,
        string workingDirectory,
        string artifactDirectory,
        string projectName,
        string tenantName,
        string? logDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var unexpectedStarts = new ConductorSupervisorRestartLedger(_restartWindow);
        var renewalsWithoutProgress = 0;
        var consecutiveStagingFailures = 0;
        var stagingDisabled = false;
        ConductorPreparedSuccessor? pendingSuccessor = null;
        var currentBuild = new ConductorActivationBuild("incumbent", "default", null, null);
        ConductorActivationBuild? failedActivationBuild = null;
        string? blockedActivationCommit = null;
        var retriedHeads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restoring = false;
        IReadOnlyList<StoreSetupPlanEntry>? fallbackStoreObservation = null;
        var attempt = 0;
        ConductorHandoffSchemaUpgrade.Outcome? appliedUpgrade = null;
        var closureInventories = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);
        bool EscalateUpgrade(string reason, ConductorHandoffSchemaUpgrade.Outcome upgrade, int pid, string stdout, string stderr)
        {
            var detail = $"SUPERVISOR_ESCALATED reason={reason} stores={upgrade.Stores} backup={upgrade.BackupDirectory} {upgrade.Progress}";
            TryAppendConductEvent(detail);
            Record("restart", "escalated", attempt, detail, pid, stdout, stderr);
            return false;
        }
        bool CanRestore(int processId, string stdout, string stderr)
        {
            if (appliedUpgrade is not null)
                return EscalateUpgrade("fallback-incompatible-after-upgrade", appliedUpgrade, processId, stdout, stderr);
            try
            {
                var now = inspectStores?.Invoke();
                if (now is null || fallbackStoreObservation is null || !fallbackStoreObservation.SequenceEqual(now))
                    throw new InvalidOperationException("Retained runtime schema compatibility is unknown or changed during activation; use a compatible runtime or independently verified recovery.");
                return true;
            }
            catch (Exception ex)
            {
                EmitHandoff("failed", attempt,
                    $"LOOP_HANDOFF_FAILED attempt={attempt} phase=activation fallbackSuppressed=true schemaCompatibility={Sanitize(ex.Message)}",
                    processId, stdout, stderr);
                return false;
            }
        }
        var activationTickGapTimeout = ResolveActivationTickGapTimeout(args);
        var stateRoot = WorkspaceInvocationBinding.Parse(args).ExpectedStateDirectory ??
            ResolveActivationProbeStateDirectory(Path.Combine(artifactDirectory, "conduct.json"), allowHomeFallback: false);
        if (stateRoot is not null) RecoverAttribution(stateRoot);
        ActivationStallAttribution.Tick? priorTimings = null;
        InitializeOutputSilenceBudget(args);

        try
        {
        var inherited = await BeginSupervisionAsync(cancellationToken).ConfigureAwait(false);
        if (supervisorHandoff is not null)
        {
            var own = supervisorHandoff.OwnBuild;
            var ownDll = Path.Combine(own.RunDirectory, "Mcg.AgentOrchestrator.App.dll");
            var ownLease = TryAcquireRunDirectoryLease(ownDll);
            currentBuild = new ConductorActivationBuild(own.CommitSha, own.RunDirectory,
                [_dotnetPath, ownDll], ownLease);
        }
        ConductorSupervisorActiveChild? inheritedActiveChild = null;
        if (inherited is not null)
        {
            renewalsWithoutProgress = inherited.RenewalsWithoutProgress;
            blockedActivationCommit = inherited.BlockedActivationCommit;
            _consecutiveSupervisorHandoffFailures = inherited.ConsecutiveFailures;
            if (inherited.PendingSuccessor is { } staged)
            {
                var stagedLease = TryAcquireRunDirectoryLease(staged.AppDllPath);
                pendingSuccessor = new ConductorPreparedSuccessor(staged.RunDirectory,
                    staged.AppDllPath, staged.RepositoryHead, staged.StagedSourceCommit,
                    staged.SelfCheckDetail, stagedLease);
            }
            inheritedActiveChild = inherited.ActiveChild;
            if (inheritedActiveChild is not null)
                attempt = inheritedActiveChild.Attempt - 1;
        }
        var resolverObservationHandoff = inherited?.ResolverObservationHandoff;
        PendingSelfRelaunchState? carriedRelaunch = null;
        while (true)
        {
            attempt++;
            var activeChild = inheritedActiveChild;
            inheritedActiveChild = null;
            var artifactPath = activeChild?.ExitArtifactPath ??
                Path.Combine(artifactDirectory, $"conduct-{Guid.NewGuid():N}.json");
            var outputDirectory = Path.GetFullPath(logDirectory ?? Path.Combine(artifactDirectory, "logs"));
            Directory.CreateDirectory(outputDirectory);
            var stamp = _timeProvider.GetUtcNow().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            var outputPrefix = $"conduct-supervisor-{stamp}-{attempt:D3}-{Guid.NewGuid():N}";
            var stdoutPath = activeChild?.StdoutPath ?? Path.Combine(outputDirectory, $"{outputPrefix}.out.log");
            var stderrPath = activeChild?.StderrPath ?? Path.Combine(outputDirectory, $"{outputPrefix}.err.log");
            if (restoring && !CanRestore(0, stdoutPath, stderrPath)) return 1;
            if (activeChild is null)
            {
                PrepareOutputFile(stdoutPath);
                PrepareOutputFile(stderrPath);
            }
            var successor = activeChild is null ? pendingSuccessor : null;
            if (successor is not null && homeBuildFollower is not null && !homeBuildFollower.IsEligible(successor,
                new ConductorSupervisorBuildIdentity(currentBuild.CommitSha, currentBuild.StagedBuildId), blockedActivationCommit))
            {
                successor.RunDirectoryLease?.Dispose();
                pendingSuccessor = successor = null;
                TryAppendConductEvent("LOOP_HANDOFF_SKIPPED reason=home-adoption-no-longer-eligible");
                if (appliedUpgrade is not null && !CanRestore(0, stdoutPath, stderrPath)) return 1;
            }
            if (successor is not null)
            {
                // Observe with the retained build before running any successor. An
                // unavailable inventory suppresses activation, not the retained loop.
                string? preflightFailure = null;
                try
                {
                    fallbackStoreObservation = inspectStores?.Invoke();
                    if (fallbackStoreObservation is null) preflightFailure = "schemaCompatibility=unknown";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    preflightFailure = $"schemaCompatibility=unknown reason={Sanitize($"{ex.GetType().Name}:{ex.Message}")}";
                }
                if (preflightFailure is not null)
                {
                    if (appliedUpgrade is not null && !CanRestore(0, stdoutPath, stderrPath)) return 1;
                    EmitHandoff("failed", attempt,
                        $"LOOP_HANDOFF_FAILED attempt={attempt} phase=preflight {preflightFailure} activationSuppressed=true",
                        0, stdoutPath, stderrPath);
                    blockedActivationCommit = successor.RepositoryHead;
                    successor.RunDirectoryLease?.Dispose();
                    pendingSuccessor = null;
                    successor = null;
                    fallbackStoreObservation = null;
                }
            }
            // This is the common launch boundary for first, renewal, restore and
            // successor children. An inherited child is observed, never launched here.
            while (activeChild is null && (successor is not null || currentBuild.CommandPrefix is not null))
            {
                var folder = successor?.RunDirectory ?? currentBuild.StagedBuildId;
                var appLeaf = Path.GetFileName(successor?.AppDllPath ?? currentBuild.CommandPrefix![1]);
                var launch = successor is not null ? "successor" : restoring ? "restore-child" :
                    attempt == 1 ? "first-child" : "renewal-child";
                // Drop a damaged successor before considering home adoption for the retained launch.
                var followerRunning = successor is null && homeBuildFollower is not null
                    ? new ConductorSupervisorBuildIdentity(currentBuild.CommitSha, currentBuild.StagedBuildId)
                    : null;
                if (!EnsureLaunchClosure(folder, appLeaf, launch, attempt, closureInventories,
                    blockedActivationCommit, restoring ? currentBuild.CommitSha : null, followerRunning,
                    cancellationToken, out var fresh, out var closureFailure))
                {
                    if (successor is not null)
                    {
                        EmitHandoff("failed", attempt,
                            $"LOOP_HANDOFF_FAILED attempt={attempt} phase=run-closure {closureFailure} activationSuppressed=true",
                            0, stdoutPath, stderrPath);
                        blockedActivationCommit = successor.RepositoryHead;
                        successor.RunDirectoryLease?.Dispose();
                        pendingSuccessor = successor = null;
                        fallbackStoreObservation = null;
                        if (appliedUpgrade is not null && !CanRestore(0, stdoutPath, stderrPath)) return 1;
                        continue;
                    }

                    var detail = $"SUPERVISOR_ESCALATED reason=run-closure-damaged {closureFailure}";
                    TryAppendConductEvent(detail);
                    Record("restart", "escalated", attempt, detail, 0, stdoutPath, stderrPath);
                    Console.Error.WriteLine($"[conduct supervisor] {detail}");
                    RaiseEscalationAttention("run-closure-damaged", closureFailure!, attempt);
                    return 1;
                }
                if (fresh is not null)
                {
                    if (successor is not null)
                    {
                        successor.RunDirectoryLease?.Dispose();
                        pendingSuccessor = successor = fresh;
                    }
                    else
                    {
                        currentBuild.Lease?.Dispose();
                        currentBuild = ConductorActivationBuild.FromSuccessor(fresh, _dotnetPath);
                        NoteAdoptedBuild(currentBuild);
                    }
                }
                break;
            }
            var relaunchLaunchPath = activeChild is null && carriedRelaunch is not null
                ? PendingSelfRelaunchState.LaunchPath(artifactPath) : null;
            var childArgs = ComposeChildArguments(args, projectName, tenantName, artifactPath,
                blockedActivationCommit,
                requireCurrentStores: activeChild is null && pendingSuccessor is not null,
                resolverObservationHandoff: resolverObservationHandoff);
            var launchCheckpoint = resolverObservationHandoff;
            resolverObservationHandoff = null;
            ConductorSupervisorProcessResult result;
            ActivationDeliberateStopOutcome? pendingStopOutcome = null;
            string? launchFailure = null;
            string? stallFailure = null;
            var silenceWindow = successor is not null || restoring ? ResolveActivationSilenceWindow(args) : null;
            var activationMonitor = new ActivationMonitor(_timeProvider.GetUtcNow, successor is null ? null :
                ResolveAdmissionProbe(workingDirectory, currentBuild.CommitSha, successor.RepositoryHead),
                firstTickLimits: silenceWindow is null ? null : (silenceWindow, _tickStallBudget));
            var liveProcessId = 0;
            var readiness = successor is null
                ? null
                : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commandPrefix = successor is null
                ? currentBuild.CommandPrefix
                : new[]
                {
                    _dotnetPath,
                    successor.AppDllPath
                };
            using var tickStallStop = new CancellationTokenSource();
            var request = new ConductorSupervisorProcessRequest(
                childArgs,
                workingDirectory,
                artifactPath,
                stdoutPath,
                stderrPath,
                commandPrefix,
                line =>
                {
                    activationMonitor.OnLine(line);
                    if (line.StartsWith(LoopReadyLinePrefix, StringComparison.Ordinal) ||
                        line.StartsWith("LOOP_START ", StringComparison.Ordinal))
                    {
                        readiness?.TrySetResult();
                    }
                },
                pid => Interlocked.Exchange(ref liveProcessId, pid),
                _supervisorProtectedIdentity is { } identity
                    ? new Dictionary<string, string>
                    {
                        [ProtectedProcessIdentity.PidVariable] = identity.ProcessId.ToString(CultureInfo.InvariantCulture),
                        [ProtectedProcessIdentity.StartTicksVariable] = identity.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)
                    } : null) { TickStallStop = tickStallStop.Token };
            ConductorResolverObservationLaunch? resolverLaunch = null;
            if (activeChild is null && supervisorHandoff is { } launchAuthority)
            {
                try
                {
                    resolverLaunch = ConductorResolverObservationLaunch.Authorize(artifactPath, launchAuthority.Seam,
                        commandPrefix?[1] ?? typeof(ConductorContinuitySupervisor).Assembly.Location, launchCheckpoint);
                }
                catch (Exception error) when (PreTesterReverseDependencyObservation.IsObservationFailure(error))
                {
                    var kind = launchCheckpoint is null ? "LAUNCH" : "CONTINUATION";
                    TryAppendConductEvent($"SUPERVISOR_RESOLVER_{kind}_UNAVAILABLE attempt={attempt} reason={Sanitize(error.Message)}");
                }
            }
            using var launchGrant = resolverLaunch;
            try
            {
                if (relaunchLaunchPath is not null)
                    carriedRelaunch!.WriteLaunch(relaunchLaunchPath);
                if (activeChild is not null)
                {
                    var watched = await ObserveInheritedChildAsync(activeChild, currentBuild,
                        outputDirectory, cancellationToken).ConfigureAwait(false);
                    result = watched.Result;
                    stallFailure = watched.Failure;
                    if (watched.Stalled && !watched.TerminationConfirmed)
                    {
                        EscalateUnconfirmedTickStall(attempt, watched, stdoutPath, stderrPath);
                        return 1;
                    }
                }
                else if (successor is null)
                {
                    if (restoring)
                    {
                        using var restoreCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        Task<ConductorSupervisorProcessResult> restoreTask;
                        try
                        {
                            restoreTask = processHost.RunAsync(request, restoreCts.Token);
                        }
                        catch (Exception ex)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            FinishAttribution(null, "restore-launch-failed");
                            RecordActivation("failed-both", attempt, failedActivationBuild!, currentBuild,
                                ConductorActivationRevertReason.SuccessorExited,
                                $"restored-build-launch-failed {ex.GetType().Name}:{ex.Message}", silenceWindow);
                            RaiseFailedBothAttention(workingDirectory, failedActivationBuild!, currentBuild,
                                $"restored-build-launch-failed {ex.GetType().Name}:{ex.Message}");
                            Record("restart", "escalated", attempt, "activation-failed-both", 0, stdoutPath, stderrPath);
                            Console.Error.WriteLine("[conduct supervisor] Escalated: both activation builds failed.");
                            return 1;
                        }
                        var restore = await ObserveActivationAsync(
                            restoreTask, activationMonitor, artifactPath,
                            () => Volatile.Read(ref liveProcessId), outputDirectory, restoreCts,
                            activationTickGapTimeout, checkAdmissionHealth: false, cancellationToken)
                            .ConfigureAwait(false);
                        FinishAttribution(activationMonitor.Timings(first: true),
                            restore.Adopted ? null : restore.Reason?.ToString() ?? "restore-stopped");
                        if (_attributionTarget is not null) blockedActivationCommit = null;
                        if (!restore.Adopted && !restore.DeliberateStop)
                        {
                            if (!restore.TerminationConfirmed)
                            {
                                RecordActivation("failed-both", attempt, failedActivationBuild!, currentBuild,
                                    restore.Reason, restore.Detail + " terminationConfirmed=false", silenceWindow,
                                    dump: restore.Dump);
                                RaiseFailedBothAttention(workingDirectory, failedActivationBuild!, currentBuild,
                                    restore.Detail + " terminationConfirmed=false");
                                return 1;
                            }

                            RecordActivation("failed-both", attempt, failedActivationBuild!, currentBuild,
                                restore.Reason, restore.Detail, silenceWindow, dump: restore.Dump);
                            RaiseFailedBothAttention(workingDirectory, failedActivationBuild!, currentBuild,
                                restore.Detail);
                            Record("restart", "escalated", attempt, "activation-failed-both", 0, stdoutPath, stderrPath);
                            Console.Error.WriteLine("[conduct supervisor] Escalated: both activation builds failed.");
                            return 1;
                        }

                        restoring = false;
                        if (restore.Adopted)
                        {
                            RecordActivation("restored", attempt, failedActivationBuild!, currentBuild,
                                null, restore.Detail, silenceWindow);
                        }
                        failedActivationBuild = null;
                        if (restore.ProcessResult is not null)
                        {
                            result = restore.ProcessResult;
                        }
                        else
                        {
                            using var stopOnStall = tickStallStop.Token.Register(restoreCts.Cancel);
                            var watched = await WatchTickProgressAsync(restoreTask, activationMonitor,
                                () => Volatile.Read(ref liveProcessId), tickStallStop, attempt, currentBuild,
                                outputDirectory, cancellationToken).ConfigureAwait(false);
                            result = watched.Result;
                            stallFailure = watched.Failure;
                            if (watched.Stalled && !watched.TerminationConfirmed)
                            {
                                EscalateUnconfirmedTickStall(attempt, watched, stdoutPath, stderrPath);
                                return 1;
                            }
                        }
                    }
                    else
                    {
                        using var plainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var plainTask = processHost.RunAsync(request, plainCts.Token);
                        using var stopOnStall = tickStallStop.Token.Register(plainCts.Cancel);
                        var watched = await WatchTickProgressAsync(plainTask, activationMonitor,
                            () => Volatile.Read(ref liveProcessId), tickStallStop, attempt, currentBuild,
                            outputDirectory, cancellationToken).ConfigureAwait(false);
                        result = watched.Result;
                        stallFailure = watched.Failure;
                        if (watched.Stalled && !watched.TerminationConfirmed)
                        {
                            EscalateUnconfirmedTickStall(attempt, watched, stdoutPath, stderrPath);
                            return 1;
                        }
                    }
                }
                else
                {
                    using var processCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Task<ConductorSupervisorProcessResult> runTask;
                    try
                    {
                        runTask = processHost.RunAsync(request, processCts.Token);
                    }
                    catch (Exception ex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        pendingSuccessor = null;
                        successor.RunDirectoryLease?.Dispose();
                        var failed = ConductorActivationBuild.FromSuccessor(successor, _dotnetPath);
                        if (appliedUpgrade is not null && !CanRestore(0, stdoutPath, stderrPath)) return 1;
                        blockedActivationCommit = failed.CommitSha;
                        failedActivationBuild = failed;
                        restoring = true;
                        RecordActivation("reverted", attempt, failed, currentBuild,
                            ConductorActivationRevertReason.SuccessorExited,
                            DescribeFirstTick(ex.Message, silenceWindow), silenceWindow);
                        EmitHandoff(
                            "failed",
                            attempt,
                            $"LOOP_HANDOFF_FAILED attempt={attempt} phase=readiness " +
                            $"reason={Sanitize($"successor-launch-failed {ex.GetType().Name}:{ex.Message}")}",
                            0,
                            stdoutPath,
                            stderrPath);
                        TryDeleteArtifact(artifactPath);
                        continue;
                    }

                    var completed = await WaitForSuccessorReadinessAsync(runTask, readiness!.Task, activationMonitor, timeoutCts.Token)
                        .ConfigureAwait(false);
                    if (readiness.Task.IsCompletedSuccessfully)
                    {
                        timeoutCts.Cancel();
                        consecutiveStagingFailures = 0;
                        pendingSuccessor = null;
                        EmitHandoff(
                            "completed",
                            attempt,
                            $"LOOP_HANDOFF attempt={attempt} stagedSourceCommit={successor.StagedSourceCommit} " +
                            $"repositoryHead={successor.RepositoryHead} runDir={successor.RunDirectory}",
                            0,
                            stdoutPath,
                            stderrPath);
                        var activation = await ObserveActivationAsync(
                            runTask, activationMonitor, artifactPath,
                            () => Volatile.Read(ref liveProcessId), outputDirectory, processCts,
                            activationTickGapTimeout, checkAdmissionHealth: true, cancellationToken)
                            .ConfigureAwait(false);
                        var candidateBuild = ConductorActivationBuild.FromSuccessor(successor, _dotnetPath);
                        if (!activation.Adopted && !activation.DeliberateStop)
                        {
                            if (!activation.TerminationConfirmed)
                            {
                                candidateBuild.Lease?.Dispose();
                                if (appliedUpgrade is not null)
                                    EscalateUpgrade("fallback-incompatible-after-upgrade", appliedUpgrade,
                                        activation.ProcessResult?.ProcessId ?? 0, stdoutPath, stderrPath);
                                EmitHandoff("failed", attempt,
                                    $"LOOP_HANDOFF_FAILED attempt={attempt} phase=activation fallbackSuppressed=true reason={activation.Reason}",
                                    activation.ProcessResult?.ProcessId ?? 0, stdoutPath, stderrPath);
                                return 1;
                            }

                            blockedActivationCommit = candidateBuild.CommitSha;
                            if (!CanRestore(activation.ProcessResult?.ProcessId ?? 0, stdoutPath, stderrPath))
                            {
                                candidateBuild.Lease?.Dispose();
                                return 1;
                            }
                            failedActivationBuild = candidateBuild;
                            restoring = true;
                            candidateBuild.Lease?.Dispose();
                            RecordActivation("reverted", attempt, candidateBuild, currentBuild,
                                activation.Reason, activation.Detail, silenceWindow, dump: activation.Dump,
                                stalled: activationMonitor.Timings() ??
                                    (candidateBuild.StagedBuildId == currentBuild.StagedBuildId &&
                                     candidateBuild.CommitSha == currentBuild.CommitSha ? priorTimings : null));
                            TryDeleteArtifact(artifactPath);
                            if (activation.ProcessResult is { } terminated) ConductorGenerationTerminationRecorder.Record(eventStore, _timeProvider, terminated, "activation-reverted", activation.Reason.ToString(), candidateBuild.CommitSha);
                            continue;
                        }

                        currentBuild.Lease?.Dispose();
                        var previousBuild = currentBuild;
                        currentBuild = candidateBuild;
                        ActivationDeliberateStopOutcome? adoptedStop = null;
                        if (activation.DeliberateStop)
                        {
                            appliedUpgrade = null;
                            var final = activationMonitor.Snapshot();
                            var stopOutcome = ActivationDeliberateStopOutcome.Decide(candidateBuild, final.Ticks,
                                _activationHealthyTicks, final.AdmissionHealth.State, final.AdmissionHealthyAtLastTick, final.Probe);
                            if (stopOutcome.MeetsBar) adoptedStop = stopOutcome;
                            else pendingStopOutcome = stopOutcome;
                        }
                        if (activation.Adopted || adoptedStop is not null)
                        {
                            appliedUpgrade = null;
                            if ((activation.ProbeSkippedReason ?? adoptedStop?.ProbeSkippedReason) is { } skipReason)
                                RecordProbeSkipped(skipReason, candidateBuild, previousBuild);
                            RecordActivation("adopted", attempt, candidateBuild, previousBuild,
                                null, adoptedStop?.AdoptedDetail ?? activation.Detail, silenceWindow);
                            NoteAdoptedBuild(candidateBuild);
                            ConductorSupervisorActiveChild? handoffChild = null;
                            if (!runTask.IsCompleted && supervisorHandoff is not null)
                            {
                                var childPid = Volatile.Read(ref liveProcessId);
                                if (childPid > 0)
                                {
                                    try
                                    {
                                        handoffChild = new ConductorSupervisorActiveChild(
                                            supervisorHandoff.Seam.Identify(childPid), artifactPath,
                                            stdoutPath, stderrPath, attempt);
                                    }
                                    catch (Exception ex)
                                    {
                                        RecordSupervisorHandoffPreparationFailure(candidateBuild, ex);
                                    }
                                }
                            }
                            if (handoffChild is not null)
                            {
                                if (await TryHandOffSupervisionAsync(args, workingDirectory, outputDirectory,
                                    null, renewalsWithoutProgress, blockedActivationCommit,
                                    cancellationToken, handoffChild).ConfigureAwait(false))
                                {
                                    // Keep the stdout/stderr pipe owner alive until this child exits.
                                    // The successor holds the supervisory lease during that interval.
                                    await runTask.ConfigureAwait(false);
                                    return 0;
                                }
                            }
                        }
                        if (activation.ProcessResult is not null)
                        {
                            result = activation.ProcessResult;
                        }
                        else
                        {
                            using var stopOnStall = tickStallStop.Token.Register(processCts.Cancel);
                            var watched = await WatchTickProgressAsync(runTask, activationMonitor,
                                () => Volatile.Read(ref liveProcessId), tickStallStop, attempt, currentBuild,
                                outputDirectory, cancellationToken).ConfigureAwait(false);
                            result = watched.Result;
                            stallFailure = watched.Failure;
                            if (watched.Stalled && !watched.TerminationConfirmed)
                            {
                                EscalateUnconfirmedTickStall(attempt, watched, stdoutPath, stderrPath);
                                return 1;
                            }
                        }
                    }
                    else if (runTask.IsCompletedSuccessfully && HasDeliberateStopArtifact(artifactPath))
                    {
                        appliedUpgrade = null;
                        timeoutCts.Cancel();
                        pendingSuccessor = null;
                        currentBuild.Lease?.Dispose();
                        currentBuild = ConductorActivationBuild.FromSuccessor(successor, _dotnetPath);
                        result = await runTask.ConfigureAwait(false);
                    }
                    else
                    {
                        processCts.Cancel();
                        timeoutCts.Cancel();
                        var failureReason = completed == runTask
                            ? await DescribeReadinessExit(runTask).ConfigureAwait(false)
                            : $"timeoutSeconds={(int)_readinessTimeout.TotalSeconds}";
                        ConductorSupervisorProcessResult? stoppedResult = null;
                        if (completed != runTask)
                        {
                            stoppedResult = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        if (completed != runTask && stoppedResult?.TerminationConfirmed != true)
                        {
                            if (appliedUpgrade is not null)
                                EscalateUpgrade("fallback-incompatible-after-upgrade", appliedUpgrade,
                                    stoppedResult?.ProcessId ?? 0, stdoutPath, stderrPath);
                            EmitHandoff(
                                "failed",
                                attempt,
                                $"LOOP_HANDOFF_FAILED attempt={attempt} phase=readiness " +
                                $"reason={Sanitize(failureReason)} terminationConfirmed=false fallbackSuppressed=true",
                                stoppedResult?.ProcessId ?? 0,
                                stdoutPath,
                                stderrPath);
                            return 1;
                        }

                        var exitCode = runTask.IsCompletedSuccessfully ? runTask.Result.ExitCode : (int?)null;
                        if (ConductorSuccessorExitRetryPolicy.Decide(completed == runTask, exitCode,
                                HasDeliberateStopArtifact(artifactPath), successor.RepositoryHead, retriedHeads,
                                successorExitRetryDelay) is ConductorSuccessorExitRetryPolicy.Retry retry)
                        {
                            retriedHeads.Add(successor.RepositoryHead);
                            TryAppendConductEvent($"LOOP_HANDOFF_RETRY_SCHEDULED attempt={attempt} head={successor.RepositoryHead} " +
                                $"delaySeconds={(int)retry.Delay.TotalSeconds} reason=successor-exited-before-readiness exit={exitCode}");
                            TryDeleteArtifact(artifactPath);
                            await _delay(retry.Delay, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        pendingSuccessor = null;
                        successor.RunDirectoryLease?.Dispose();
                        var failed = ConductorActivationBuild.FromSuccessor(successor, _dotnetPath);
                        if (!CanRestore(stoppedResult?.ProcessId ?? 0, stdoutPath, stderrPath)) return 1;
                        blockedActivationCommit = failed.CommitSha;
                        failedActivationBuild = failed;
                        restoring = true;
                        RecordActivation("reverted", attempt, failed, currentBuild,
                            completed == runTask ? ConductorActivationRevertReason.SuccessorExited :
                                ConductorActivationRevertReason.ReadinessNeverReported,
                            DescribeFirstTick(failureReason, silenceWindow), silenceWindow);
                        EmitHandoff(
                            "failed",
                            attempt,
                            $"LOOP_HANDOFF_FAILED attempt={attempt} phase=readiness reason={Sanitize(failureReason)}",
                            0,
                            stdoutPath,
                            stderrPath);
                        TryDeleteArtifact(artifactPath);
                        continue;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (appliedUpgrade is not null)
                {
                    EscalateUpgrade("fallback-incompatible-after-upgrade", appliedUpgrade, 0, stdoutPath, stderrPath);
                    return 1;
                }
                launchFailure = $"launch={ex.GetType().Name}:{ex.Message}";
                result = new ConductorSupervisorProcessResult(-1, 0, stdoutPath, stderrPath);
            }
            finally
            {
                if (relaunchLaunchPath is not null && PendingSelfRelaunchState.ReadLaunch(childArgs, artifactPath) is not null)
                    TryDeleteArtifact(relaunchLaunchPath);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (activationMonitor.Timings() is { } completedTick)
                priorTimings = completedTick;
            var artifact = ConductorContinuityExitArtifact.TryRead(artifactPath);
            TryDeleteArtifact(artifactPath);

            var observedZeroExit = result is { ExitCodeObserved: true, ExitCode: 0, ForcedStop: false };
            var observedCleanExit = observedZeroExit && result.TerminationConfirmed;
            if (_attributionTarget is not null)
            {
                ReleaseAttributionDrain();
                if (observedCleanExit && artifact is { StopReason: ConductorDrainSignal.DrainedReason } &&
                    ConductorSupervisorStopDecision.Basis(stopFilePath, null) is null)
                    artifact = artifact with { RestartRequested = true };
            }
            var inheritedArtifactOnly = activeChild is not null &&
                result is { ExitCodeObserved: false, TerminationConfirmed: true, ForcedStop: false } &&
                artifact is not null;
            if (inheritedArtifactOnly)
                TryAppendConductEvent($"SUPERVISOR_INHERITED_EXIT_UNOBSERVED attempt={attempt} pid={result.ProcessId}");

            if (stallFailure is null && (observedCleanExit || inheritedArtifactOnly) && artifact is { RestartRequested: false })
            {
                pendingStopOutcome?.RecordSuperseded(this, attempt, null, null, silenceWindow);
                Record("stopped", observedCleanExit ? "completed" : "exit-unobserved", attempt,
                    artifact.StopReason, result.ProcessId, stdoutPath, stderrPath);
                return observedCleanExit ? 0 : 1;
            }

            if (artifact is { RestartRequested: true } &&
                (observedZeroExit || inheritedArtifactOnly || stallFailure is not null))
            {
                if (stallFailure is not null)
                    TryAppendConductEvent($"SUPERVISOR_STALL_RESTART_HONORED attempt={attempt} pid={result.ProcessId} stall={stallFailure}");
                var attributionTarget = _attributionTarget;
                _attributionTarget = null;
                if (attributionTarget is not null) blockedActivationCommit = null;
                var followingHome = artifact.HomeBuildTarget is not null && homeBuildFollower is not null;
                // Home refreshes are externally driven, not no-progress renewals.
                renewalsWithoutProgress = followingHome || attributionTarget is not null ||
                    artifact.Done > 0 || artifact.LandedGoals > 0 ? 0 : renewalsWithoutProgress + 1;
                if (renewalsWithoutProgress > maxRenewalsWithoutProgress)
                {
                    var reason = $"renewal-cap count={renewalsWithoutProgress} max={maxRenewalsWithoutProgress}";
                    TryAppendConductEvent($"SUPERVISOR_ESCALATED reason=renewal-cap count={renewalsWithoutProgress} max={maxRenewalsWithoutProgress}");
                    Record("restart", "escalated", attempt, reason, result.ProcessId, stdoutPath, stderrPath);
                    Console.Error.WriteLine($"[conduct supervisor] Escalated: {reason}.");
                    RaiseEscalationAttention("renewal-cap", reason, attempt);
                    return 1;
                }

                Record("restart", "planned", attempt, artifact.StopReason, result.ProcessId, stdoutPath, stderrPath);
                if (stallFailure is null && observedCleanExit &&
                    artifact.StopReason is "max-duration" or "self-relaunch-handoff")
                    resolverObservationHandoff = artifact.ResolverObservationHandoff;
                var handedOffRelaunch = artifact is { StopReason: "self-relaunch-handoff", HomeBuildTarget: null }
                    ? artifact.PendingSelfRelaunch ?? (carriedRelaunch ?? new(new("self-relaunch-carry", artifact.Ticks))).BeginAttempt()
                    : null;
                if (artifact.StopReason == "max-duration")
                    carriedRelaunch = artifact.PendingSelfRelaunch;
                Func<Action<string, string, CancellationToken>, CancellationToken, ConductorPreparedSuccessor?>? prepareWithHook = followingHome
                    ? (hook, token) => homeBuildFollower!.Prepare(artifact.HomeBuildTarget!,
                        new ConductorSupervisorBuildIdentity(currentBuild.CommitSha, currentBuild.StagedBuildId),
                        blockedActivationCommit, hook, token)
                    : stageSuccessorWithHook;
                var stagingFailed = false;
                // The breaker still gates ordinary staging. An already scheduled retry can spend its remaining budget.
                if ((stageSuccessor is not null || prepareWithHook is not null) &&
                    (!stagingDisabled || followingHome || handedOffRelaunch is { RetriesUsed: > 0 }))
                {
                    TryAppendConductEvent(
                        $"LOOP_HANDOFF_STAGING attempt={attempt} repositoryHead=resolve-pending");
                    ConductorHandoffSchemaUpgrade.Outcome? upgradeOutcome = null;
                    string? upgradeCommit = null;
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        pendingSuccessor?.RunDirectoryLease?.Dispose();
                        pendingSuccessor = null;
                        if (prepareWithHook is not null)
                        {
                            pendingSuccessor = prepareWithHook((dll, commit, token) =>
                            {
                                if (schemaUpgrade is null || string.Equals(commit, blockedActivationCommit, StringComparison.OrdinalIgnoreCase)) return;
                                var binding = new List<string> { $"--project={projectName}", $"--tenant={tenantName}" };
                                for (var i = 0; i < args.Count; i++)
                                {
                                    if (args[i] is "--repository-root" or "--expected-state-directory")
                                    {
                                        binding.Add(args[i]);
                                        binding.Add(args[++i]);
                                    }
                                    else if (args[i] == "--disposable-fixture" ||
                                        args[i].StartsWith("--repository-root=", StringComparison.Ordinal) ||
                                        args[i].StartsWith("--expected-state-directory=", StringComparison.Ordinal)) binding.Add(args[i]);
                                }
                                upgradeCommit = commit;
                                upgradeOutcome = schemaUpgrade.Execute(dll, commit, binding,
                                    result.TerminationConfirmed, stdoutPath, token);
                                if (upgradeOutcome.Before is null)
                                    TryAppendConductEvent($"LOOP_HANDOFF_SCHEMA_PLAN_UNAVAILABLE attempt={attempt} successor={commit} " +
                                        $"planExitCode={upgradeOutcome.PlanExitCode?.ToString(CultureInfo.InvariantCulture)} planStderr={upgradeOutcome.PlanStderr}");
                                EmitHandoff(upgradeOutcome.Result, attempt,
                                    $"LOOP_HANDOFF_SCHEMA_UPGRADE stores={upgradeOutcome.Stores} {upgradeOutcome.CompatibilityFields} backup={upgradeOutcome.BackupDirectory} " +
                                    $"attempt={attempt} path={upgradeOutcome.Route} result={upgradeOutcome.Result}", result.ProcessId, stdoutPath, stderrPath);
                                if (upgradeOutcome is { Applied: true, Online: false })
                                    appliedUpgrade = upgradeOutcome;
                                if (upgradeOutcome is { Applied: true, Online: true })
                                    TryAppendConductEvent($"LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE attempt={attempt} stores={upgradeOutcome.Stores} fallback=retained");
                                QuiescenceRequiredCommitRecord.ForContinuityDirectory(artifactDirectory)
                                    .ObserveHandoff(upgradeOutcome, commit, attempt, _timeProvider.GetUtcNow(), TryAppendConductEvent);
                                if (upgradeOutcome.Failed)
                                    throw new ConductorSelfRelaunchPreparationException("schema-upgrade",
                                        $"reason={upgradeOutcome.Reason} {upgradeOutcome.Progress} backup={upgradeOutcome.BackupDirectory} {upgradeOutcome.Detail}");
                            }, cancellationToken);
                        }
                        else pendingSuccessor = stageSuccessor!(cancellationToken);
                        if (pendingSuccessor is not null)
                            carriedRelaunch = null;
                        if (pendingSuccessor is not null &&
                            string.Equals(pendingSuccessor.RepositoryHead, blockedActivationCommit,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            var suppressed = ConductorActivationBuild.FromSuccessor(pendingSuccessor, _dotnetPath);
                            suppressed.Lease?.Dispose();
                            RecordActivation("suppressed", attempt, suppressed, currentBuild, null,
                                "same-HEAD activation already reverted");
                            pendingSuccessor = null;
                        }
                        else if (pendingSuccessor is not null)
                        {
                            blockedActivationCommit = null;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        stagingFailed = true;
                        if (followingHome) blockedActivationCommit = artifact.HomeBuildTarget!.AdoptedCommit;
                        consecutiveStagingFailures++;
                        stagingDisabled = consecutiveStagingFailures >= Math.Max(1, maxConsecutiveStagingFailures);
                        var phase = ex is ConductorSelfRelaunchPreparationException preparation
                            ? preparation.Phase
                            : "stage";
                        EmitHandoff(
                            "failed",
                            attempt,
                            $"LOOP_HANDOFF_FAILED attempt={attempt} phase={phase} " +
                            (upgradeOutcome is { Failed: true }
                                ? $"reason={upgradeOutcome.Reason} stores={upgradeOutcome.Stores} {upgradeOutcome.CompatibilityFields} {upgradeOutcome.Progress} backup={upgradeOutcome.BackupDirectory} targetCommit={upgradeCommit} detail={Sanitize(upgradeOutcome.Detail)}" +
                                  $" recovery={Sanitize(HandoffRecoverySequence.Text)}"
                                : $"reason={Sanitize($"{ex.GetType().Name}:{ex.Message}")}") +
                            (stagingDisabled ? " stagingDisabled=true" : string.Empty),
                            result.ProcessId,
                            stdoutPath,
                            stderrPath);
                        if (appliedUpgrade is not null)
                        {
                            EscalateUpgrade("fallback-incompatible-after-upgrade", appliedUpgrade, result.ProcessId, stdoutPath, stderrPath);
                            return 1;
                        }
                        if (upgradeOutcome is { Failed: true })
                        {
                            var compatible = false;
                            try
                            {
                                var retainedPlan = inspectStores?.Invoke();
                                compatible = upgradeOutcome.TerminationConfirmed && retainedPlan is { Count: > 0 } &&
                                    retainedPlan.All(e => !e.IsNewer && !e.RequiresMigration);
                            }
                            catch (Exception) { /* Unknown compatibility must suppress fallback. */ }
                            if (!compatible)
                            {
                                EscalateUpgrade("schema-upgrade-incomplete", upgradeOutcome, result.ProcessId, stdoutPath, stderrPath);
                                return 1;
                            }
                        }
                    }
                }
                else if (stageSuccessor is not null || stageSuccessorWithHook is not null)
                {
                    stagingFailed = true;
                    EmitHandoff(
                        "failed",
                        attempt,
                        $"LOOP_HANDOFF_FAILED attempt={attempt} phase=stage " +
                        $"reason=staging-disabled consecutiveFailures={consecutiveStagingFailures}",
                        result.ProcessId,
                        stdoutPath,
                        stderrPath);
                }
                if (attributionTarget is not null)
                {
                    TryAppendConductEvent(pendingSuccessor is null
                        ? $"ACTIVATION_ATTRIBUTION_RELAUNCH_FAILED target={attributionTarget} reason=staging-unavailable"
                        : $"ACTIVATION_ATTRIBUTION_RELAUNCH_STAGED requested={attributionTarget} target={pendingSuccessor.RepositoryHead}");
                }
                if (stagingFailed && handedOffRelaunch is not null)
                    carriedRelaunch = handedOffRelaunch.ScheduleRetry($"attempt={attempt} carried=true", TryAppendConductEvent,
                        commit => PendingSelfRelaunchState.WriteGivenUp(artifactPath, commit));
                pendingStopOutcome?.RecordSuperseded(this, attempt, pendingSuccessor, currentBuild, silenceWindow);
                if (carriedRelaunch is null && appliedUpgrade is null && await TryHandOffSupervisionAsync(args, workingDirectory, outputDirectory,
                    pendingSuccessor, renewalsWithoutProgress, blockedActivationCommit,
                    cancellationToken, resolverObservationHandoff: resolverObservationHandoff).ConfigureAwait(false))
                    return 0;
                continue;
            }

            if (ConductorSupervisorStopDecision.Basis(stopFilePath, artifact) is { } stopBasis)
            {
                var honored = $"SUPERVISOR_STOP_HONORED basis={stopBasis} exit={result.ExitCode} pid={result.ProcessId} attempt={attempt}";
                TryAppendConductEvent(honored);
                Record("stopped", "completed", attempt, honored, result.ProcessId, stdoutPath, stderrPath);
                return 0;
            }

            var now = _timeProvider.GetUtcNow();
            var failure = stallFailure ?? launchFailure ?? (artifact is null
                ? $"exit={result.ExitCode} exit-artifact=missing-or-invalid"
                : $"exit={result.ExitCode} stop={artifact.StopReason}");
            unexpectedStarts.Record(now, attempt, result.ProcessId, result.ExitCode, failure, stderrPath);
            if (unexpectedStarts.Count > maxUnexpectedRestarts)
            {
                var reason = $"SUPERVISOR_ESCALATED reason=restart-cap count={unexpectedStarts.Count} max={maxUnexpectedRestarts} windowSeconds={(int)_restartWindow.TotalSeconds} starts=[{unexpectedStarts.Describe()}]";
                TryAppendConductEvent(reason);
                Record("restart", "escalated", attempt, reason, result.ProcessId, stdoutPath, stderrPath);
                Console.Error.WriteLine(reason);
                RaiseEscalationAttention("restart-cap", reason, attempt);
                return 1;
            }

            var backoff = TimeSpan.FromSeconds(Math.Min(30, 1 << (unexpectedStarts.Count - 1)));
            Record(
                "restart",
                "unexpected",
                attempt,
                $"{failure} backoffSeconds={(int)backoff.TotalSeconds}",
                result.ProcessId,
                stdoutPath,
                stderrPath);
            await _delay(backoff, cancellationToken).ConfigureAwait(false);
        }
        }
        finally
        {
            try { FinishAttribution(null, "supervision-ended"); }
            finally
            {
                ReleaseAttributionDrain();
                pendingSuccessor?.RunDirectoryLease?.Dispose();
                currentBuild.Lease?.Dispose();
            }
        }
    }

    private ConductorActivationSilenceWindow ResolveActivationSilenceWindow(IReadOnlyList<string> args)
    {
        try
        {
            var stateDirectory = WorkspaceInvocationBinding.Parse(args).ExpectedStateDirectory;
            if (stateDirectory is not null)
            {
                var path = Path.Combine(stateDirectory, "run-events.db");
                if (File.Exists(path))
                    return ConductorActivationSilenceWindow.Derive(ReadRecentConductorTickTimes(path), _activationStallTimeout);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tick history is optional. A failed binding, read or decode leaves the configured floor in effect.
        }
        return ConductorActivationSilenceWindow.AtFloor(_activationStallTimeout);
    }

    private static IReadOnlyList<DateTimeOffset> ReadRecentConductorTickTimes(string path)
    {
        using var connection = SqliteStoreConnectionPolicy.Open(path, readOnly: true,
            SqliteStoreDurability.PreserveDefaults, foreignKeys: false,
            "ConductorContinuitySupervisor.ReadRecentConductorTickTimes", busyTimeoutMilliseconds: 0, defaultTimeoutSeconds: 1);
        // Compare occurrence times as UTC instants at full timestamp precision before limiting the history.
        connection.CreateFunction<string, long>("to_utc_ticks",
            value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).UtcTicks, isDeterministic: true);
        using var command = connection.CreateCommand();
        // LOOP_HANDOFF journal entries share the event type but do not mark tick boundaries.
        command.CommandText = """
            SELECT to_utc_ticks(occurred_at) AS occurrence_utc_ticks FROM run_events
            WHERE event_type = $type AND operation = $operation
            ORDER BY occurrence_utc_ticks DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$type", RunEventTypes.ConductorTick);
        command.Parameters.AddWithValue("$operation", "conduct:tick");
        command.Parameters.AddWithValue("$limit", ConductorActivationSilenceWindow.TickHistoryLimit);
        using var reader = command.ExecuteReader();
        var ticks = new List<DateTimeOffset>();
        while (reader.Read())
            ticks.Add(new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero));
        return ticks;
    }

    internal static string[] ComposeChildArguments(IReadOnlyList<string> args, string projectName,
        string tenantName, string exitArtifactPath, string? blockedHomeBuildCommit, bool requireCurrentStores,
        string? resolverObservationHandoff = null) =>
        args
            .Where(arg => !arg.Equals(ChildFlag, StringComparison.OrdinalIgnoreCase))
            .Where(arg => !arg.StartsWith("--home-build-blocked-commit=", StringComparison.Ordinal))
            .Where(arg => !arg.StartsWith(ResolverObservationHandoffPrefix, StringComparison.OrdinalIgnoreCase))
            .Concat([
                $"--project={projectName}",
                $"--tenant={tenantName}",
                ChildFlag,
                ExitArtifactFlag,
                exitArtifactPath
            ])
            .Concat(blockedHomeBuildCommit is not null
                ? new[] { $"--home-build-blocked-commit={blockedHomeBuildCommit}" } : Array.Empty<string>())
            .Concat(requireCurrentStores ? new[] { "--require-current-stores" } : Array.Empty<string>())
            .Concat(resolverObservationHandoff is null ? [] : [ResolverObservationHandoffPrefix + resolverObservationHandoff])
            .ToArray();

    private static IDisposable? TryAcquireRunDirectoryLease(string appDll)
    {
        try { return File.Open(appDll, FileMode.Open, FileAccess.Read, FileShare.Read); }
        // Defer unavailable files to the closure check so damage gets the same
        // logged recovery-or-escalation decision, including its counts.
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private bool EnsureLaunchClosure(
        string folder, string appLeaf, string launch, int attempt,
        Dictionary<string, IReadOnlyCollection<string>> inventories,
        string? blockedActivationCommit, string? retainedCommit,
        ConductorSupervisorBuildIdentity? followerRunning, CancellationToken cancellationToken,
        out ConductorPreparedSuccessor? fresh, out string? failure)
    {
        ConductorRunClosureVerdict Check(string directory, string leaf)
        {
            inventories.TryGetValue(directory, out var inventory);
            var verdict = (verifyRunClosure ?? ConductorRunClosureCheck.Verify)(directory, leaf, inventory);
            if (!verdict.Intact)
                TryAppendConductEvent($"RUN_CLOSURE_CHECK_FAILED attempt={attempt} launch={launch} {Describe(verdict)}");
            else if (verdict.VerifiedInventory is { } verifiedInventory)
            {
                // Retain only the inventory actually hashed by this successful check.
                inventories[directory] = verifiedInventory;
            }
            return verdict;
        }
        static string Describe(ConductorRunClosureVerdict verdict) =>
            $"folder={Sanitize(verdict.Folder)} expected={verdict.Expected?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"} " +
            $"actual={verdict.Actual?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"} " +
            $"firstMissing={Sanitize(verdict.FirstMissing)} reason={verdict.Reason} lastChange={Sanitize(verdict.LastChange)}";

        fresh = null;
        failure = null;
        cancellationToken.ThrowIfCancellationRequested();
        var original = Check(folder, appLeaf);
        if (original.Intact) return true;
        failure = Describe(original);
        if (stageSuccessor is null && stageSuccessorWithHook is null && followerRunning is null)
        {
            failure += " recovery=staging-unavailable";
            return false;
        }
        ConductorPreparedSuccessor? replacement = null;
        try
        {
            // Publication and follower adoption both recover the closure without schema upgrades.
            replacement = stageSuccessor is not null ? stageSuccessor(cancellationToken) :
                stageSuccessorWithHook is not null ? stageSuccessorWithHook(static (_, _, _) => { }, cancellationToken) :
                homeBuildFollower!.PrepareCurrent(followerRunning!, blockedActivationCommit, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (replacement is null)
            {
                failure += " recovery=staging-unavailable";
                return false;
            }
            // Publication proves closure, not activation eligibility. Recovery must
            // honor a reverted HEAD and retain the fallback's identity on restore.
            if (string.Equals(replacement.RepositoryHead, blockedActivationCommit, StringComparison.OrdinalIgnoreCase))
            {
                failure += $" recovery=blocked-commit commit={Sanitize(replacement.RepositoryHead)}";
                return false;
            }
            if (retainedCommit is not null &&
                !string.Equals(replacement.RepositoryHead, retainedCommit, StringComparison.OrdinalIgnoreCase))
            {
                failure += $" recovery=retained-commit-mismatch expectedCommit={Sanitize(retainedCommit)} " +
                    $"actualCommit={Sanitize(replacement.RepositoryHead)}";
                return false;
            }
            var validated = Check(replacement.RunDirectory, Path.GetFileName(replacement.AppDllPath));
            if (!validated.Intact)
            {
                failure += $" recovery=validation-failed replacement=({Describe(validated)})";
                return false;
            }
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(replacement.RunDirectory)), StringComparison.OrdinalIgnoreCase))
            {
                failure += " recovery=not-a-fresh-folder";
                return false;
            }
            TryAppendConductEvent($"RUN_CLOSURE_RECOVERED attempt={attempt} launch={launch} folder={Sanitize(folder)} " +
                $"fresh={Sanitize(replacement.RunDirectory)} commit={replacement.RepositoryHead}");
            fresh = replacement;
            replacement = null; // Ownership passes to pendingSuccessor or currentBuild.
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            failure += $" recovery=publication-failed detail={Sanitize($"{ex.GetType().Name}:{ex.Message}")}";
            return false;
        }
        finally
        {
            replacement?.RunDirectoryLease?.Dispose();
        }
    }

    private static async Task<string> DescribeReadinessExit(
        Task<ConductorSupervisorProcessResult> runTask)
    {
        try
        {
            var result = await runTask.ConfigureAwait(false);
            return $"successor-exited-before-readiness exit={result.ExitCode}";
        }
        catch (Exception ex)
        {
            return $"successor-launch-failed {ex.GetType().Name}:{ex.Message}";
        }
    }

    private static async Task<ConductorSupervisorProcessResult?> ObserveStoppedSuccessor(
        Task<ConductorSupervisorProcessResult> runTask)
    {
        try
        {
            return await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void EmitHandoff(
        string status,
        int attempt,
        string detail,
        int processId,
        string stdoutPath,
        string stderrPath)
    {
        TryAppendConductEvent(detail);
        try
        {
            Record("handoff", status, attempt, detail, processId, stdoutPath, stderrPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[conduct supervisor] Could not record handoff run event: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void TryAppendConductEvent(string detail)
    {
        try
        {
            appendConductEvent?.Invoke("loop-handoff", null, detail);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[conduct supervisor] Could not append conduct event: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string Sanitize(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private void Record(
        string operation,
        string status,
        int attempt,
        string reason,
        int processId,
        string stdoutPath,
        string stderrPath)
    {
        var now = _timeProvider.GetUtcNow();
        eventStore.AppendAsync(new RunEventAppend(
                RunEventTypes.ConductorSupervision,
                null,
                operation,
                status,
                $"{reason} stdout={stdoutPath} stderr={stderrPath}",
                JsonSerializer.Serialize(new { attempt, processId, stdoutPath, stderrPath, occurredAt = now }),
                now))
            .GetAwaiter()
            .GetResult();
    }

    private static void PrepareOutputFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
    }

    private static void TryDeleteArtifact(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class SystemConductorSupervisorProcessHost(
    Func<ConductorSupervisorProcessRequest, ProcessStartInfo>? startInfoFactory = null,
    Func<IReadOnlyList<AcceptanceHolderLeaseRecord>>? liveGateHolders = null,
    Func<IReadOnlyList<SpawnRegistryEntry>>? activeWorkers = null)
    : IConductorSupervisorProcessHost
{
    public async Task<ConductorSupervisorProcessResult> RunAsync(
        ConductorSupervisorProcessRequest request,
        CancellationToken cancellationToken)
    {
        var startInfo = startInfoFactory?.Invoke(request) ?? BuildDefaultStartInfo(request);
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.WorkingDirectory = request.WorkingDirectory;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = request.WorkingDirectory;
        startInfo.Environment[ConductorContinuitySupervisor.StdoutLogPathEnvironmentVariable] = request.StdoutPath;
        startInfo.Environment[ConductorContinuitySupervisor.StderrLogPathEnvironmentVariable] = request.StderrPath;
        if (request.AdditionalEnvironment is not null)
            foreach (var pair in request.AdditionalEnvironment)
                startInfo.Environment[pair.Key] = pair.Value;

        using var stdoutWriter = CreateOutputWriter(request.StdoutPath);
        using var stderrWriter = CreateOutputWriter(request.StderrPath);
        var stdoutGate = new object();
        var stderrGate = new object();
        using var process = new HandleListLaunchedProcess { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                Console.Out.WriteLine(eventArgs.Data);
                lock (stdoutGate)
                {
                    stdoutWriter.WriteLine(eventArgs.Data);
                }
                try
                {
                    request.OnStandardOutputLine?.Invoke(eventArgs.Data);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        $"[conduct supervisor] Standard-output observer failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                Console.Error.WriteLine(eventArgs.Data);
                lock (stderrGate)
                {
                    stderrWriter.WriteLine(eventArgs.Data);
                }
            }
        };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start the supervised conductor process.");
        }
        DateTimeOffset? processStartedAt;
        try { processStartedAt = process.StartTime.ToUniversalTime(); }
        catch { processStartedAt = null; }
        try
        {
            request.OnProcessStarted?.Invoke(process.Id);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[conduct supervisor] Process-start observer failed: {ex.GetType().Name}: {ex.Message}");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var forcedStop = false;
            var terminationConfirmed = process.HasExited;
            try
            {
                if (!terminationConfirmed)
                {
                    if (OperatingSystem.IsWindows() && (liveGateHolders is not null || activeWorkers is not null) &&
                        processStartedAt is { } startedAt)
                    {
                        terminationConfirmed = ConductorForcedStop.Stop(process.Id, startedAt, () => process.Kill(),
                            () => process.WaitForExit(5000), liveGateHolders, activeWorkers);
                    }
                    else
                    {
                        process.Kill(entireProcessTree: true);
                        terminationConfirmed = process.WaitForExit(5000);
                    }
                    forcedStop = true;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                terminationConfirmed = process.HasExited;
            }

            return new ConductorSupervisorProcessResult(
                -1,
                process.Id,
                request.StdoutPath,
                request.StderrPath,
                terminationConfirmed,
                processStartedAt,
                forcedStop,
                ExitCodeObserved: false);
        }
        process.WaitForExit();
        return new ConductorSupervisorProcessResult(
            process.ExitCode,
            process.Id,
            request.StdoutPath,
            request.StderrPath,
            ProcessStartedAt: processStartedAt);
    }

    private static ProcessStartInfo BuildDefaultStartInfo(ConductorSupervisorProcessRequest request)
    {
        var commandLineArgs = Environment.GetCommandLineArgs();
        var hasCommandPrefix = request.CommandPrefix is { Count: > 0 };
        var executable = hasCommandPrefix
            ? request.CommandPrefix![0]
            : Environment.ProcessPath ?? "dotnet";
        var startInfo = new ProcessStartInfo(executable);
        if (hasCommandPrefix)
        {
            foreach (var argument in request.CommandPrefix!.Skip(1))
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            commandLineArgs.Length > 0)
        {
            startInfo.ArgumentList.Add(commandLineArgs[0]);
        }

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static StreamWriter CreateOutputWriter(string path) =>
        new(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
}
