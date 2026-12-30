using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed class CliExecutionContext(
    AgentOrchestratorKernel kernel,
    OrchestratorWorkspace workspace,
    IModelProviderRegistry providers,
    IReadOnlyList<AgentDefinition> agents,
    WorkerProfileCatalog workerProfiles,
    Goal? currentGoal,
    Func<AgentOrchestratorKernel>? reloadKernel = null,
    Action<AgentOrchestratorKernel>? persistKernel = null,
    Func<AcceptanceMergeCommitRequest, AcceptanceMergeCommitResult>? finalizeAcceptanceMerge = null,
    Action<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>>? persistGoalKernel = null,
    Func<AcceptanceHostStopRequest, AcceptanceHostStopResult>? stopAcceptanceHosts = null,
    CliPhaseTimingRecorder? phaseTimings = null,
    Action? releaseConductLoopLease = null,
    Action? reacquireConductLoopLease = null,
    Func<AgentOrchestratorKernel>? reloadResolvedParkedHumanWaitKernel = null,
    Func<AgentOrchestratorKernel>? reloadParkedGoalSafetyNetKernel = null,
    Action<OrchestratorStateOutboxMessage>? registerStateOutboxMessage = null,
    Func<IReadOnlyCollection<string>, AgentOrchestratorKernel>? reloadKernelForGoals = null,
    Action<string>? registerPostCommitFailure = null,
    TextReader? standardInput = null,
    bool? isStandardInputRedirected = null,
    Action? registerAcceptanceGuardAbort = null,
    Func<AcceptanceMergeGuardPreflightRequest, AcceptanceMergeGuardPreflightResult>? prepareAcceptanceMergeGuard = null,
    Action<Goal, string, IReadOnlyCollection<string>?>? finalizeGoalCreation = null,
    CollaborationItemRaise? refinementCollaborationItemRaise = null,
    Func<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>, IReadOnlyList<GoalSnapshotCheckpointResult>>? checkpointGoalKernel = null,
    TransientSqliteLoadHold? initialConductLoopLoadHold = null,
    Action<Goal, GoalReplacementCommand, string>? finalizeGoalReplacement = null,
    Action? reportGoalCreationProgress = null,
    Action<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>>? persistCriticalGoalKernel = null,
    Action<GoalSnapshot>? recordDurableGoalBaseline = null,
    Action<Action>? registerPostCommitAction = null,
    Func<IReadOnlyCollection<GoalId>, AgentOrchestratorKernel>? loadOperatorIntentTargets = null)
{
public AgentOrchestratorKernel Kernel { get; } = kernel;

public bool IsReadOnlyQuery { get; init; }
internal BacklogIntakeContinuationHost? BacklogContinuation { get; init; }
public OrchestratorProjectRegistry? ProjectRegistry { get; init; }

public IClock? DiagnosticsClock { get; init; }

public IPullRequestPublisher? PullRequestPublisher { get; init; }

public TransientSqliteLoadHold? InitialConductLoopLoadHold { get; } = initialConductLoopLoadHold;

public AgentOrchestratorKernel ReloadKernel() => reloadKernel?.Invoke() ?? Kernel;

public AgentOrchestratorKernel LoadOperatorIntentTargets(IReadOnlyCollection<GoalId> goalIds) =>
    loadOperatorIntentTargets?.Invoke(goalIds)
    ?? throw new InvalidOperationException("Target-scoped operator-intent loading is unavailable.");

public AgentOrchestratorKernel ReloadKernel(IReadOnlyCollection<string> additionalHydratedGoalIds) =>
    reloadKernelForGoals?.Invoke(additionalHydratedGoalIds) ?? ReloadKernel();

public AgentOrchestratorKernel ReloadParkedGoalSafetyNetKernel() =>
    reloadParkedGoalSafetyNetKernel?.Invoke() ?? new AgentOrchestratorKernel();

public AgentOrchestratorKernel ReloadResolvedParkedHumanWaitKernel() =>
    reloadResolvedParkedHumanWaitKernel?.Invoke() ?? new AgentOrchestratorKernel();

/// <summary>
/// Durably commits the current kernel state mid-command. Long-running loops (conduct --loop/--watch)
/// run outside the single wrapping state transaction and call this per tick so each tick's progress
/// survives a reload or a killed process. No-op for ordinary commands (which commit on return).
/// </summary>
public void PersistCheckpoint(AgentOrchestratorKernel checkpointKernel) => persistKernel?.Invoke(checkpointKernel);

public bool HasCheckpointPersistence => persistKernel is not null;

internal Action<Goal, string?>? CommitLifecycleCreation { private get; init; }

internal void PersistLifecycleCreation(Goal goal, string? epicId)
{
    if (CommitLifecycleCreation is { } commit)
    {
        commit(goal, epicId);
        return;
    }

    PersistCheckpoint(Kernel);
    if (epicId is not null)
        EpicAtCreation.AssignGoalAfterCommit(this, goal, epicId);
}

public void PersistGoalCheckpoint(AgentOrchestratorKernel checkpointKernel, IReadOnlyCollection<GoalId> changedGoalIds) =>
    persistGoalKernel?.Invoke(checkpointKernel, changedGoalIds);

public void PersistCriticalGoalCheckpoint(
    AgentOrchestratorKernel checkpointKernel,
    IReadOnlyCollection<GoalId> changedGoalIds)
{
    if (persistCriticalGoalKernel is null)
    {
        throw new InvalidOperationException(
            "Critical goal persistence is unavailable; worker start was aborted.");
    }

    persistCriticalGoalKernel(checkpointKernel, changedGoalIds);
}

public void RecordDurableGoalBaseline(GoalSnapshot snapshot) =>
    recordDurableGoalBaseline?.Invoke(snapshot);

public IReadOnlyList<GoalSnapshotCheckpointResult> CheckpointGoals(
    AgentOrchestratorKernel checkpointKernel,
    IReadOnlyCollection<GoalId> changedGoalIds)
{
    if (checkpointGoalKernel is not null)
        return checkpointGoalKernel(checkpointKernel, changedGoalIds);

    if (persistGoalKernel is not null)
    {
        // Legacy callbacks report success by returning and provide no snapshot acknowledgements.
        var requested = changedGoalIds.ToHashSet();
        var batches = checkpointKernel.Goals
            .Where(goal => requested.Contains(goal.Id))
            .Select(goal => (Goal: goal, Entries: goal.PendingTimeline))
            .Where(batch => batch.Entries.Count > 0)
            .ToArray();
        persistGoalKernel(checkpointKernel, changedGoalIds);
        foreach (var batch in batches)
            batch.Goal.AcknowledgeTimeline(batch.Entries);
    }
    return changedGoalIds.Select(goalId => new GoalSnapshotCheckpointResult(
        goalId.Value,
        GoalSnapshotCheckpointDisposition.Durable,
        SaveResult: null,
        Store: "state",
        DatabasePath: "unknown",
        Operation: "legacy-checkpoint")).ToArray();
}

public void CommitWithState(
    OrchestratorStateOutboxMessage message,
    Action applyCommittedSideEffect)
{
    if (registerStateOutboxMessage is null)
    {
        applyCommittedSideEffect();
        return;
    }

    registerStateOutboxMessage(message);
}

/// <summary>
/// Records a command failure that must be surfaced only after the surrounding state transaction
/// commits. Direct/in-memory callers have no transaction boundary, so they fail immediately.
/// </summary>
public void FailAfterCommit(string failure)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(failure);
    if (registerPostCommitFailure is null)
    {
        throw new InvalidOperationException(failure);
    }

    registerPostCommitFailure(failure);
}

public void RunAfterCommit(Action action)
{
    ArgumentNullException.ThrowIfNull(action);
    if (registerPostCommitAction is null)
        action();
    else
        registerPostCommitAction(action);
}

public OrchestratorWorkspace Workspace { get; } = workspace;

public WorkerTargetHome TargetHome => WorkerTargetHomeFactory.For(OrchestratorHome.ResolveForLaunch(Workspace.ExecutionDirectory), Workspace);

internal BacklogQueryReadContext? BacklogReads { get; init; }

public string AgentCatalogPath => Workspace.AgentCatalogPath;

public IModelProviderRegistry Providers { get; } = providers;

public string WorkerProfilePath => Workspace.WorkerProfilePath;

public IReadOnlyList<AgentDefinition> Agents { get; set; } = agents;

public WorkerProfileCatalog WorkerProfiles { get; set; } = workerProfiles;

public Goal? CurrentGoal { get; set; } = currentGoal;

public TextReader StandardInput { get; } = standardInput ?? Console.In;

public bool IsStandardInputRedirected { get; } = isStandardInputRedirected ?? Console.IsInputRedirected;

public IGoalAcceptanceVerifier AcceptanceVerifier { get; init; } = new GoalAcceptanceVerifier(CrosswalkExecutableComposition.ForProcess);

public bool RunInjectedAcceptanceVerifierInCurrentProcess { get; init; }

public ICompletionBuildEvidenceOperation? CompletionBuildEvidence { get; init; }

public Action<BatchTickSummary>? ConductorTickObserver { get; init; }

internal ConductorDriver? ConductLoopDriverForTests { get; init; }

internal Func<int, int?>? ResolverObservationParentProcessIdForTests { get; init; }
internal string? ResolverObservationAppOutputDirectoryForTests { get; init; }

    private ICliGoalWorktreeService? worktrees;

    public ICliGoalWorktreeService Worktrees
    {
        get => worktrees ?? new DefaultCliGoalWorktreeService(CleanupContext, Workspace.IntegrationBranch, TargetHome);
        init => worktrees = value;
    }

    public WorktreeCleanupContext CleanupContext { get; init; } =
        new(GoalWorktreeCleanupOptions.Default);

    public GoalWorktreeCleanupHooks CleanupHooks => CleanupContext.Hooks;

public IGoalLifecycleEventWriter EventWriter { get; init; } = NullGoalLifecycleEventWriter.Instance;

internal PostLandingCanaryCoordinator? PostLandingCanary { get; init; }

public CollaborationItemRaise? RefinementCollaborationItemRaise { get; } = refinementCollaborationItemRaise;

public Func<long>? GoalMarkLandedElapsedMilliseconds { get; init; }

public CliPhaseTimingRecorder PhaseTimings { get; } = phaseTimings ?? CliPhaseTimingRecorder.Null;

public TimeSpan? StableSlotAcquisitionTimeout { get; init; }

public Func<TimeSpan?, Action<DotnetBuildStableSlotWait>?, DotnetBuildEnvironmentLease>? StableSlotSelector { get; init; }

public TimeSpan? RunGoalPollInterval { get; init; }

public RunGoalService.SleepFunc? RunGoalSleep { get; init; }

public Func<Goal, Task<RunGoalService.RunGoalResult>>? RunGoalOverride { get; init; }

public Action ReleaseConductLoopLease { get; } = releaseConductLoopLease ?? (() => { });

public Action ReacquireConductLoopLease { get; } = reacquireConductLoopLease ?? (() => { });

public AcceptanceMergeCommitResult FinalizeAcceptanceMerge(AcceptanceMergeCommitRequest request) =>
    finalizeAcceptanceMerge?.Invoke(request) ?? request.Merge();

public AcceptanceMergeGuardPreflightResult PrepareAcceptanceMergeGuard(AcceptanceMergeGuardPreflightRequest request)
{
    if (prepareAcceptanceMergeGuard is not null)
    {
        return prepareAcceptanceMergeGuard(request);
    }

    var currentGuard = AcceptanceMergeGuard.Capture(ReloadKernel([request.GoalId.Value]), request.GoalId);
    return new AcceptanceMergeGuardPreflightResult(
        currentGuard,
        AcceptanceMergeGuard.Compare(request.ProposedGuard, currentGuard));
}

public void RegisterAcceptanceGuardAbort() => registerAcceptanceGuardAbort?.Invoke();

public void FinalizeGoalCreation(Goal goal, string epicId, IReadOnlyCollection<string>? preparedSourceBacklogDependencies = null)
{
    if (finalizeGoalCreation is null)
        EpicAtCreation.AssignGoalAfterCommit(this, goal, epicId);
    else
        finalizeGoalCreation(goal, epicId, preparedSourceBacklogDependencies);
}

public bool HasGoalCreationFinalizer => finalizeGoalCreation is not null;

public bool HasGoalReplacementFinalizer => finalizeGoalReplacement is not null;

public void ReportGoalCreationProgress() => reportGoalCreationProgress?.Invoke();

internal Action<Goal, string>? CommitBacklogIntakeGoal { get; init; }

public void FinalizeGoalReplacement(Goal goal, GoalReplacementCommand command, string epicId) =>
    (finalizeGoalReplacement ?? throw new InvalidOperationException("goal-replace requires durable replacement support."))(goal, command, epicId);

public AcceptanceHostStopResult StopAcceptanceHosts(AcceptanceHostStopRequest request) =>
    stopAcceptanceHosts?.Invoke(request) ?? AcceptanceHostStopper.Stop(request);
}

internal sealed record GoalReplacementCommand(
    GoalId PredecessorGoalId,
    Guid RequestId,
    GoalReplacementDisposition Disposition,
    string Reason,
    string Objective,
    string ExpectedOwnerGoalId,
    long ExpectedClaimVersion,
    string RequestedPipeline,
    string RequestedAgentOverrides);

internal sealed class CliPhaseTimingRecorder(string commandName, bool enabled = true)
{
    public static CliPhaseTimingRecorder Null { get; } = new("none", enabled: false);

    public void Record(string phase, TimeSpan elapsed, params (string Key, object? Value)[] context)
    {
        if (!enabled)
        {
            return;
        }

        var fields = context
            .Where(item => item.Value is not null)
            .Select(item => $"{item.Key}={FormatValue(item.Value!)}")
            .ToArray();
        var suffix = fields.Length == 0 ? string.Empty : " " + string.Join(' ', fields);
        Console.WriteLine($"PHASE_TIMING command={commandName} phase={phase} elapsedMs={Math.Max(0, (long)elapsed.TotalMilliseconds)}{suffix}");
    }

    private static string FormatValue(object value)
    {
        var text = value switch
        {
            bool flag => flag ? "true" : "false",
            TimeSpan duration => $"{Math.Max(0, (long)duration.TotalMilliseconds)}ms",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        };

        return text.IndexOfAny([' ', '\t', '\r', '\n', '"']) < 0
            ? text
            : $"\"{text.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }
}

internal sealed record AcceptanceMergeCommitRequest(
    GoalId GoalId,
    AcceptanceMergeGuardSnapshot ExpectedGuard,
    string? TestedWorktreeHead,
    bool PassingGateReceiptRecorded,
    Func<AcceptanceMergeCommitResult> Merge,
    string CompletionReason);

internal sealed record AcceptanceMergeGuardPreflightRequest(
    GoalId GoalId,
    AcceptanceMergeGuardSnapshot ProposedGuard,
    string? CurrentBranchHeadSha,
    string? CurrentMainHeadSha);

internal sealed record AcceptanceMergeGuardPreflightResult(
    AcceptanceMergeGuardSnapshot CurrentGuard,
    AcceptanceMergeGuardMismatch? GuardAbort);

internal sealed record AcceptanceMergeCommitResult(
    bool FastForwarded,
    string? Message,
    AcceptanceMergeGuardMismatch? GuardAbort = null,
    GoalPromotionFact? Publication = null,
    bool CheckoutPending = false)
{
    public bool GuardAborted => GuardAbort is not null;
}

internal interface ICliGoalWorktreeService
{
    string BranchName(GoalId goalId);

    string Ensure(string executionDirectory, GoalId goalId);

    string? TryResolve(string executionDirectory, GoalId goalId);

    GoalWorktreeRemoveResult Remove(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel? kernel = null,
        int? gitTimeoutMilliseconds = null);

    GoalWorktreeRemoveResult RemoveTerminalNow(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel kernel);

    bool IsGitWorkTree(string executionDirectory);

    GoalWorktreeMergeResult? TryFastForwardMerge(string executionDirectory, GoalId goalId);

    GoalWorktreeMergeResult? TryFastForwardMerge(
        string executionDirectory,
        GoalId goalId,
        Func<string?> mutationBlocker)
    {
        var blockReason = mutationBlocker();
        return !string.IsNullOrWhiteSpace(blockReason)
            ? new GoalWorktreeMergeResult(
                false,
                BranchName(goalId),
                $"Fast-forward blocked before merge: {blockReason}",
                null)
            : TryFastForwardMerge(executionDirectory, goalId);
    }

    GoalWorktreeRebaseResult TryRebaseOntoMain(string executionDirectory, GoalId goalId);

    bool NeedsRebaseOntoMain(string executionDirectory, GoalId goalId);

    bool IsWorktreeClean(string executionDirectory, GoalId goalId);

    bool HasChangesAgainstMain(string executionDirectory, GoalId goalId);

    string ResolveHead(string worktreePath);

    IReadOnlyList<string> GetChangedFiles(string worktreePath);

    GoalAcceptanceEvidenceBundle BuildAcceptanceEvidence(
        AgentOrchestratorKernel kernel,
        Goal goal,
        string? worktreePath,
        AcceptanceVerificationResult? verification,
        bool verificationSkipped,
        string? executionDirectory = null,
        bool verificationAlreadyPassed = false);
}

internal sealed class DefaultCliGoalWorktreeService : ICliGoalWorktreeService
{
    private readonly string trunkBranch;
    private readonly GoalWorktreeCleanupHooks cleanupHooks;
    private readonly WorkerTargetHome? targetHome;

    public DefaultCliGoalWorktreeService(WorktreeCleanupContext cleanupContext, string? integrationBranch = null, WorkerTargetHome? targetHome = null)
    {
        ArgumentNullException.ThrowIfNull(cleanupContext);
        cleanupHooks = cleanupContext.Hooks;
        trunkBranch = TrunkBranchName.Resolve(integrationBranch);
        this.targetHome = targetHome;
    }

    public string BranchName(GoalId goalId) => GoalWorktrees.BranchName(goalId);

    public string Ensure(string executionDirectory, GoalId goalId) =>
        GoalWorktrees.Ensure(executionDirectory, goalId, cleanupHooks, trunkBranch);

    public string? TryResolve(string executionDirectory, GoalId goalId) => GoalWorktrees.TryResolve(executionDirectory, goalId);

    public GoalWorktreeRemoveResult Remove(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel? kernel = null,
        int? gitTimeoutMilliseconds = null) =>
        gitTimeoutMilliseconds is { } timeout
            ? GoalWorktrees.Remove(executionDirectory, goalId, kernel, timeout, hooks: cleanupHooks)
            : GoalWorktrees.Remove(executionDirectory, goalId, kernel, cleanupHooks);

    public GoalWorktreeRemoveResult RemoveTerminalNow(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel kernel) =>
        GoalWorktrees.RemoveTerminalNow(executionDirectory, goalId, kernel, cleanupHooks);

    public bool IsGitWorkTree(string executionDirectory) => GoalWorktrees.IsGitWorkTree(executionDirectory);

    public GoalWorktreeMergeResult? TryFastForwardMerge(string executionDirectory, GoalId goalId) =>
        GoalWorktrees.TryFastForwardMerge(executionDirectory, goalId);

    public GoalWorktreeMergeResult? TryFastForwardMerge(
        string executionDirectory,
        GoalId goalId,
        Func<string?> mutationBlocker) =>
        GoalWorktrees.TryFastForwardMerge(executionDirectory, goalId, mutationBlocker);

    public GoalWorktreeRebaseResult TryRebaseOntoMain(string executionDirectory, GoalId goalId) =>
        GoalWorktrees.TryRebaseOntoMain(executionDirectory, goalId, trunkBranch: trunkBranch);

    public bool NeedsRebaseOntoMain(string executionDirectory, GoalId goalId) =>
        CommitAncestryReader.IsAncestor(executionDirectory, "HEAD", BranchName(goalId)).Outcome != CommitAncestryOutcome.Ancestor;

    public bool IsWorktreeClean(string executionDirectory, GoalId goalId) => GoalWorktrees.IsWorktreeClean(executionDirectory, goalId);

    public bool HasChangesAgainstMain(string executionDirectory, GoalId goalId) =>
        GoalWorktrees.HasChangesAgainstMain(executionDirectory, goalId, trunkBranch);

    public string ResolveHead(string worktreePath)
    {
        var result = GitCli.Run(worktreePath, "rev-parse", "HEAD");
        return result.Succeeded
            ? result.Output.Trim()
            : string.Empty;
    }

    public IReadOnlyList<string> GetChangedFiles(string worktreePath) =>
        GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktreePath, trunkBranch);

    public GoalAcceptanceEvidenceBundle BuildAcceptanceEvidence(
        AgentOrchestratorKernel kernel,
        Goal goal,
        string? worktreePath,
        AcceptanceVerificationResult? verification,
        bool verificationSkipped,
        string? executionDirectory = null,
        bool verificationAlreadyPassed = false) =>
        GoalAcceptanceEvidenceBundleBuilder.Build(
            kernel, goal, worktreePath, verification, verificationSkipped,
            cleanupHooks.BuildStorageRoot, trunkBranch, executionDirectory, targetHome, verificationAlreadyPassed);
}

internal sealed record AcceptanceHostStopRequest(
    GoalId GoalId,
    string? WorktreePath,
    TimeSpan Timeout);

internal sealed record AcceptanceHostProcess(
    int ProcessId,
    string ProcessName,
    string? CommandLine,
    string? LogPath);

internal sealed record AcceptanceHostStopResult(
    bool Succeeded,
    string Message,
    IReadOnlyList<AcceptanceHostProcess> RemainingHosts)
{
    public static AcceptanceHostStopResult Success(string message) => new(true, message, []);
}

internal static class AcceptanceHostStopper
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(100);

    public static AcceptanceHostStopResult Stop(AcceptanceHostStopRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.WorktreePath))
        {
            return AcceptanceHostStopResult.Success("Stop-host: no goal worktree registered.");
        }

        if (TryGetCurrentGoalAppHost(request.WorktreePath, out var currentHost))
        {
            return new AcceptanceHostStopResult(
                false,
                $"BLOCKER step=stop-host reason=current-process-bound-to-worktree hosts={FormatHost(currentHost)} action=\"Run acceptance from a root-hosted CLI, or stop this exact app-host PID after this response and rerun acceptance.\"",
                [currentHost]);
        }

        var hosts = FindGoalAppHosts(request.WorktreePath).ToList();
        if (hosts.Count == 0)
        {
            return AcceptanceHostStopResult.Success("Stop-host: no goal app-host process detected.");
        }

        foreach (var host in hosts)
        {
            TryKillProcessTree(host.ProcessId);
        }

        var deadline = DateTimeOffset.UtcNow.Add(request.Timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var remaining = hosts.Where(host => IsRunning(host.ProcessId)).ToList();
            if (remaining.Count == 0)
            {
                return AcceptanceHostStopResult.Success($"Stop-host: stopped {hosts.Count} goal app-host process(es).");
            }

            Thread.Sleep(DefaultPollInterval);
        }

        var survivors = hosts.Where(host => IsRunning(host.ProcessId)).ToList();
        if (survivors.Count == 0)
        {
            return AcceptanceHostStopResult.Success($"Stop-host: stopped {hosts.Count} goal app-host process(es).");
        }

        var hostDetails = string.Join("; ", survivors.Select(FormatHost));
        return new AcceptanceHostStopResult(
            false,
            $"BLOCKER step=stop-host reason=timeout timeout={request.Timeout.TotalSeconds:0}s hosts={hostDetails} action=\"Stop exact PID(s), inspect log path(s), then rerun acceptance.\"",
            survivors);
    }

    private static IEnumerable<AcceptanceHostProcess> FindGoalAppHosts(string worktreePath)
    {
        var candidates = EnumerateCandidateProcesses();
        var commandLines = ProcessCommandLines.Read(candidates.Select(process => process.ProcessId));
        var normalizedWorktree = NormalizePath(worktreePath);
        foreach (var candidate in candidates)
        {
            commandLines.TryGetValue(candidate.ProcessId, out var commandLine);
            var haystacks = new[] { candidate.ExecutablePath, commandLine };
            if (!haystacks.Any(value => ReferencesPath(value, normalizedWorktree)))
            {
                continue;
            }

            if (!IsAppHost(candidate.ProcessName, candidate.ExecutablePath, commandLine))
            {
                continue;
            }

            yield return new AcceptanceHostProcess(
                candidate.ProcessId,
                candidate.ProcessName,
                commandLine,
                TryExtractLogPath(commandLine));
        }
    }

    private static bool TryGetCurrentGoalAppHost(string worktreePath, out AcceptanceHostProcess host)
    {
        using var current = Process.GetCurrentProcess();
        var commandLines = ProcessCommandLines.Read([Environment.ProcessId]);
        commandLines.TryGetValue(Environment.ProcessId, out var commandLine);
        var executablePath = TryGetExecutablePath(current);
        var normalizedWorktree = NormalizePath(worktreePath);
        if (IsAppHost(current.ProcessName, executablePath, commandLine) &&
            (ReferencesPath(executablePath, normalizedWorktree) || ReferencesPath(commandLine, normalizedWorktree)))
        {
            host = new AcceptanceHostProcess(
                Environment.ProcessId,
                current.ProcessName,
                commandLine,
                TryExtractLogPath(commandLine));
            return true;
        }

        host = new AcceptanceHostProcess(0, string.Empty, null, null);
        return false;
    }

    private static List<(int ProcessId, string ProcessName, string? ExecutablePath)> EnumerateCandidateProcesses()
    {
        var result = new Dictionary<int, (int ProcessId, string ProcessName, string? ExecutablePath)>();
        foreach (var processName in new[] { "Mcg.AgentOrchestrator.App", "dotnet" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(processName))
                {
                    using (process)
                    {
                        if (process.Id == Environment.ProcessId)
                        {
                            continue;
                        }

                        result[process.Id] = (process.Id, process.ProcessName, TryGetExecutablePath(process));
                    }
                }
            }
            catch
            {
                // Best-effort process discovery; unreadable process groups are skipped.
            }
        }

        return result.Values.ToList();
    }

    private static bool IsAppHost(string processName, string? executablePath, string? commandLine)
    {
        return processName.Equals("Mcg.AgentOrchestrator.App", StringComparison.OrdinalIgnoreCase) ||
            Contains(commandLine, "Mcg.AgentOrchestrator.App") ||
            Contains(commandLine, "App.dll") ||
            Contains(executablePath, "Mcg.AgentOrchestrator.App");
    }

    private static bool ReferencesPath(string? value, string normalizedPath)
    {
        return value is not null &&
            NormalizePath(value).Contains(normalizedPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string? value, string needle) =>
        value?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;

    private static string NormalizePath(string value) =>
        value.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);

    private static string? TryGetExecutablePath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractLogPath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var markerIndex = commandLine.IndexOf(".log", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return null;
        }

        var start = commandLine.LastIndexOfAny(['"', ' '], markerIndex);
        var end = commandLine.IndexOfAny(['"', ' '], markerIndex);
        start = start < 0 ? 0 : start + 1;
        end = end < 0 ? commandLine.Length : end;
        return commandLine[start..end];
    }

    private static void TryKillProcessTree(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The timeout check below reports survivors; exited or inaccessible processes need no action here.
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static string FormatHost(AcceptanceHostProcess host)
    {
        var log = string.IsNullOrWhiteSpace(host.LogPath) ? "unknown" : host.LogPath;
        return $"pid={host.ProcessId} name={host.ProcessName} log={log}";
    }
}
