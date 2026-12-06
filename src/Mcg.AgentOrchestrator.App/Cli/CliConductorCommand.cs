using System.ComponentModel;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.App.OwnerConsole;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliConductorCommand
{
    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals("conductor", StringComparison.OrdinalIgnoreCase);

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        IConductorProcessLauncher? launcher = null, IConductorLockProbe? lockProbe = null,
        Func<DateTimeOffset>? bootTime = null, Func<string?>? mainCommit = null,
        TextWriter? output = null, TextWriter? error = null,
        Func<OrchestratorWorkspace, ITransactionalOrchestratorStateRepository>? stateRepository = null,
        OrchestratorHome? home = null,
        Func<string, IReadOnlyList<StoreSetupResult>>? storeSetup = null, TimeProvider? time = null,
        Action? verifyBinding = null, WorkspaceInvocationBinding? invocationBinding = null,
        IProcessJobProbe? jobProbe = null, Action<ConductorStatusSnapshot>? observeStatus = null,
        ConductorGitResolution? gitResolution = null, Action<GoalSnapshotReadObservation>? readObserver = null,
        IUserPathReader? userPathReader = null, UserPathSandboxClassifier? userPathClassifier = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        lockProbe ??= new SystemConductorLockProbe();
        var isStop = args.Count >= 2 && args[1].Equals("stop", StringComparison.OrdinalIgnoreCase);
        var drain = false;
        var drainTimeoutSeconds = ConductorDrainSignal.DefaultTimeoutSeconds;
        if (isStop
            ? !ConductorDrainSignal.TryParseStopArguments(args, out drain, out drainTimeoutSeconds)
            : args.Count < 2 || args.Count > 3 ||
            args.Count == 3 && !(args[1].Equals("start", StringComparison.OrdinalIgnoreCase) &&
                args[2].Equals("--clear-stop", StringComparison.OrdinalIgnoreCase)) &&
                !(args[1].Equals("setup", StringComparison.OrdinalIgnoreCase) && args[2].Equals("--plan", StringComparison.OrdinalIgnoreCase)) &&
                !args[1].Equals("apply-intents", StringComparison.OrdinalIgnoreCase) &&
                !CliConductorStatusJsonQueryCommand.IsConductorStatusJsonCommand(args))
        {
            error.WriteLine(CliCommandHelp.ConductorUsage);
            return 1;
        }
        try
        {
            storeSetup ??= _ => WorkspaceStoreSetup.Run(workspace, verifyBinding);
            if (args[1].Equals("setup", StringComparison.OrdinalIgnoreCase))
            {
                verifyBinding?.Invoke();
                if (args.Count == 3)
                {
                    output.WriteLine($"repository: {workspace.RootDirectory}; execution: {workspace.ExecutionDirectory}; project: {workspace.ProjectName}; tenant: {workspace.TenantName}; state: {workspace.OrchestratorDirectory}");
                    var plan = StoreSetupRunner.Plan(workspace.OrchestratorDirectory, includeState: true);
                    foreach (var entry in plan)
                    {
                        var compatibility = entry.PendingSteps is { Count: > 0 } steps
                            ? " compatibility " + string.Join(",", steps.Select(step => FormattableString.Invariant($"{step.Number}:{step.Compatibility}")))
                            : "";
                        output.WriteLine($"{entry.StoreName}: recorded {entry.RecordedVersion?.ToString() ?? "missing"}; required {entry.RequiredVersion}; action {entry.Action} ({entry.DatabasePath}){compatibility}");
                    }
                    var statePlan = plan.Single(entry => entry.StoreName == StateDbMigrations.StoreName);
                    // Keep current-state plans readable by the incumbent supervisor during handoff.
                    if (statePlan.RequiresMigration)
                        output.WriteLine($"{ConductorHandoffSchemaUpgrade.StateCompatibilityKey}={StateDbMigrations.ClassifyPendingStateSteps(statePlan)}");
                    StoreSetupRunner.RequireCompatible(plan);
                    if (plan.Any(entry => entry.RequiresMigration))
                    {
                        if (lockProbe.ActiveOwnerPid(workspace) is { } activeOwner)
                        {
                            error.WriteLine($"Forward migration refused: active conductor pid {activeOwner}; stop/detach and restart with a compatible runtime.");
                            return 1;
                        }
                        output.WriteLine("Forward migration requires exclusive conductor ownership: stop/detach, explicit new-runtime setup, then new-runtime restart; retain only a compatible fallback.");
                    }
                    return 0;
                }
                if (!TryRunStoreSetup(workspace, storeSetup, error, out var results))
                    return 1;
                foreach (var result in results)
                    output.WriteLine($"{result.StoreName}: version {result.Version} ({result.DatabasePath})");
                return 0;
            }
            var ownership = lockProbe.ActiveOwnership(workspace);
            var owner = ownership?.Pid;
            switch (args[1].ToLowerInvariant())
            {
                case "apply-intents" when args.Count == 3:
                    return ApplyIntents(args, workspace, owner, stateRepository, output, error, verifyBinding);
                case "start":
                    return Start(workspace, owner, args.Count == 3, launcher ?? (OperatingSystem.IsWindows()
                             ? new HandleListConductorProcessLauncher() : new SystemConductorProcessLauncher()),
                         output, error, home ?? OrchestratorHome.ResolveForProcess(), storeSetup, invocationBinding,
                         jobProbe ?? (launcher is null ? ProcessJobTrapProbe.Native : ProcessJobTrapProbe.UnknownProbe),
                         gitResolution ?? (launcher is null ? ConductorGitResolution.Current : ConductorGitResolution.NotChecked));
                case "status":
                    var snapshot = ConductorStatusSnapshotReader.Read(workspace, owner,
                        (bootTime ?? (() => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)))(),
                        mainCommit ?? (() => ResolveMainCommit(workspace)), ownership: ownership,
                        now: (time ?? TimeProvider.System).GetUtcNow(), readObserver: readObserver,
                        userPathReader: userPathReader ?? new WindowsUserPathReader(), userPathClassifier: userPathClassifier);
                    observeStatus?.Invoke(snapshot);
                    if (CliConductorStatusJsonQueryCommand.IsConductorStatusJsonCommand(args))
                        output.WriteLine(ConductorStatusAgentReadView.Render(snapshot, time ?? TimeProvider.System));
                    else
                    {
                        CliConductorStatusReader.Print(snapshot, output);
                        ConductorStatusDirectives.Print(workspace, output, time ?? TimeProvider.System);
                    }
                    return 0;
                case "stop":
                    if (owner is null)
                    {
                        output.WriteLine("No conductor is running; nothing to stop.");
                        return 0;
                    }
                    var stopFile = workspace.ConductorStopFilePath;
                    if (drain)
                    {
                        var drainFile = ConductorDrainSignal.PathFor(stopFile);
                        ConductorDrainSignal.Write(drainFile, drainTimeoutSeconds);
                        output.WriteLine(FormattableString.Invariant(
                            $"Drain requested for conductor pid {owner}. {drainFile} timeoutSeconds={drainTimeoutSeconds:G}"));
                        output.WriteLine("The conductor will wait for in-flight work, then stop. If the timeout expires, it will detach.");
                        if (ConductorWatchSleep.IsStopRequested(stopFile))
                            output.WriteLine("The pending plain stop takes precedence.");
                        return 0;
                    }
                    using (new FileStream(stopFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
                    if (output is OwnerConsoleStructuredWriter stopped) stopped.Mark(OwnerConsoleFieldSnapshot.Create("conductor-stop",
                        new("pid", "Conductor PID", owner?.ToString()), new("path", "Stop file path", stopFile)));
                    output.WriteLine($"Stop requested for conductor pid {owner}. {stopFile}");
                    output.WriteLine("This is a detach, not a drain: live workers are detached without waiting for them to finish.");
                    return 0;
                default:
                    error.WriteLine(CliCommandHelp.ConductorUsage);
                    return 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            Win32Exception or TimeoutException or JsonException)
        {
            error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static bool TryRunStoreSetup(OrchestratorWorkspace workspace,
        Func<string, IReadOnlyList<StoreSetupResult>> storeSetup, TextWriter error,
        out IReadOnlyList<StoreSetupResult> results)
    {
        try
        {
            results = storeSetup(workspace.OrchestratorDirectory);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error.WriteLine($"Error: {ex.Message}");
            results = Array.Empty<StoreSetupResult>();
            return false;
        }
    }

    private static int ApplyIntents(IReadOnlyList<string> args, OrchestratorWorkspace workspace, int? owner,
        Func<OrchestratorWorkspace, ITransactionalOrchestratorStateRepository>? stateRepository,
        TextWriter output, TextWriter error, Action? verifyBinding)
    {
        if (owner is not null)
        {
            error.WriteLine($"Refused: conductor running (pid {owner}); the running conductor applies pending intents on its next tick.");
            return 1;
        }

        if (args[2].Equals("--workspace", StringComparison.OrdinalIgnoreCase))
            return ApplyWorkspaceIntents(workspace, stateRepository, output, verifyBinding);

        ProgramStartupLifecycle.EnsureStateDbInitialized(args, workspace);
        var repository = stateRepository is null
            ? new SqliteOrchestratorStateRepository(workspace.SqliteStatePath)
            : stateRepository(workspace);
        var prefix = args[2];
        var matches = repository.ListGoalMetadataAsync().GetAwaiter().GetResult()
            .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
        {
            error.WriteLine($"Error: Goal '{prefix}' was not found.");
            return 1;
        }
        if (matches.Length > 1)
        {
            error.WriteLine($"Error: Goal prefix '{prefix}' is ambiguous.");
            return 1;
        }

        var goalId = new GoalId(matches[0].Id);
        var attempts = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"), workspace.IntegrationBranch, workspace.ExecutionDirectory);
        var outcome = OperatorIntentGoalApplication.ApplyOffline(
            workspace, repository, OperatorIntentCoordinator.CreateDefault(workspace), attempts, goalId)
            .GetAwaiter().GetResult();
        switch (outcome)
        {
            case OperatorIntentOfflineOutcome.Applied applied:
                foreach (var line in applied.Lines)
                    output.WriteLine(line);
                return 0;
            case OperatorIntentOfflineOutcome.NothingPending:
                output.WriteLine($"No pending operator intents for goal {goalId.Value[..Math.Min(8, goalId.Value.Length)]}");
                return 0;
            case OperatorIntentOfflineOutcome.Refused refused:
                error.WriteLine(refused.Message);
                return 1;
            case OperatorIntentOfflineOutcome.NotDurable notDurable:
                error.WriteLine($"Not applied: {notDurable.Reason} The claimed intents stay for the next applier run or conductor tick.");
                return 1;
            default:
                throw new InvalidOperationException($"Unexpected offline operator intent outcome: {outcome.GetType().Name}.");
        }
    }

    private static int ApplyWorkspaceIntents(OrchestratorWorkspace workspace,
        Func<OrchestratorWorkspace, ITransactionalOrchestratorStateRepository>? stateRepository,
        TextWriter output, Action? verifyBinding)
    {
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        verifyBinding?.Invoke();
        if (!StateDbMigrations.IsUpToDate(workspace.SqliteStatePath))
            WorkspaceStoreSetup.RunWithOwnership(workspace);
        var repository = stateRepository?.Invoke(workspace) ?? new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace,
            new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction(),
                repository as IOrchestratorStateOutboxRepository));
        var lines = coordinator.ExecuteWorkspacePending(repository.LoadAsync().GetAwaiter().GetResult(), out var deferred);
        if (lines.Count == 0)
            output.WriteLine("No pending workspace intents.");
        foreach (var line in lines)
            output.WriteLine(line);
        return deferred ? 1 : 0;
    }

    private static string? ResolveMainCommit(OrchestratorWorkspace workspace)
    {
        try
        {
            var result = GitCli.Run(workspace.ExecutionDirectory, "rev-parse", "--verify", "--quiet", $"refs/heads/{workspace.IntegrationBranch}");
            if (!result.Succeeded || result.DrainTimedOut) return null;
            var commit = result.Output.Trim();
            return commit.Length == 0 ? null : commit;
        }
        catch (Exception)
        {
            // Main lookup is optional status evidence; git failures must keep status successful.
            return null;
        }
    }

    private static int Start(OrchestratorWorkspace workspace, int? owner, bool clearStop,
        IConductorProcessLauncher launcher, TextWriter output, TextWriter error, OrchestratorHome home,
        Func<string, IReadOnlyList<StoreSetupResult>> storeSetup, WorkspaceInvocationBinding? invocationBinding,
        IProcessJobProbe jobProbe, ConductorGitResolution gitResolution)
    {
        var job = jobProbe.Read();
        if (ProcessJobTrapProbe.Traps(job))
        {
            error.WriteLine($"Refused: this shell's job ends its processes when it closes and does not allow breakaway (jobFlags={ProcessJobTrapProbe.FormatFlags(job.LimitFlags!.Value)}); start the conductor from a terminal outside that job.");
            return 1;
        }
        if (gitResolution.RefusesStart)
        {
            error.WriteLine($"Refused: git resolves to the raw MinGW binary '{gitResolution.ResolvedPath}'; expected '{gitResolution.ExpectedCmdPath}'. Start the conductor from a shell whose PATH resolves git under cmd.");
            return 1;
        }
        if (owner is not null)
        {
            error.WriteLine($"Refused: conductor already running (pid {owner}).");
            return 1;
        }
        var stopFile = workspace.ConductorStopFilePath;
        if (File.Exists(stopFile))
        {
            if (!clearStop)
            {
                error.WriteLine($"Refused: stop file exists: {stopFile}. Use --clear-stop to remove it and start.");
                return 1;
            }
            File.Delete(stopFile);
        }
        if (!TryRunStoreSetup(workspace, storeSetup, error, out _))
            return 1;
        ConductorLaunchRequest request;
        if (OperatingSystem.IsWindows())
        {
            // The script used to make this second check after setup and binding validation.
            invocationBinding?.Verify(workspace);
            if (File.Exists(stopFile))
            {
                error.WriteLine($"Refused: stop file exists: {stopFile}.");
                return 1;
            }
            request = ConductorStartLaunchPlan.Create(workspace, invocationBinding);
        }
        else
        {
            List<string> launchArguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    Path.Combine(home.InstallRootDirectory, "scripts", "Start-OrchestratorCommand.ps1"),
                    "-Name", "conduct-loop-daemon", "-RepositoryRoot", workspace.RootDirectory,
                    "-ExpectedStateDirectory", workspace.OrchestratorDirectory];
            if (invocationBinding?.DisposableFixture == true) launchArguments.Add("-DisposableFixture");
            if (invocationBinding is not null)
                launchArguments.AddRange(["-AppDll", typeof(OrchestratorWorkspace).Assembly.Location]);
            launchArguments.AddRange(["conduct", "--loop", "--daemon", "--watch",
                    "--poll-seconds", "120", "--max-duration", "43200"]);
            launchArguments.Add($"--project={workspace.ProjectName}");
            launchArguments.Add($"--tenant={workspace.TenantName}");
            request = new ConductorLaunchRequest("pwsh",
                launchArguments,
                workspace.ExecutionDirectory,
                new Dictionary<string, string> { ["MCG_DISPATCH_MAX_RUNTIME_MIN"] = "120" },
                [CliProtectedProcessEnvironment.ProtectedPidVariable,
                    CliProtectedProcessEnvironment.ProtectedStartTicksVariable]);
        }
        var result = launcher.Launch(request);
        if (result.ExitCode != 0)
        {
            error.WriteLine(result.ExitCode == 2
                ? $"Refused: stop file exists: {stopFile}."
                : $"Conductor launcher failed (exit {result.ExitCode}): {result.StandardError}");
            return 1;
        }
        using var receipt = JsonDocument.Parse(result.StandardOutput ?? "");
        var pid = receipt.RootElement.GetProperty("pid").GetInt32();
        var stdoutPath = receipt.RootElement.GetProperty("stdoutPath").GetString();
        if (output is OwnerConsoleStructuredWriter started) started.Mark(OwnerConsoleFieldSnapshot.Create("conductor-start",
            new("pid", "Conductor PID", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("path", "Stdout log path", stdoutPath)));
        output.WriteLine($"Conductor launched: pid {pid}; stdout log: {stdoutPath}");
        output.WriteLine("Check status: touchproof.cmd conductor status");
        return 0;
    }
}

internal sealed class CliGoalIntentConstruction : IGoalIntentConstruction
{
    public bool IsSupportedCommand(IReadOnlyList<string> arguments) =>
        CliKeyedGoalCreationSubmission.IsCommand(arguments);

    public void Build(
        GoalCreationOperatorIntentPayload payload,
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IGoalLifecycleEventWriter eventWriter,
        CollaborationItemRaise raiseCollaborationItem,
        Action<Goal, string, IReadOnlyCollection<string>?> finalize)
    {
        // Pending intents from before submission validation can still carry a follow-up flag.
        CliKeyedGoalCreationSubmission.ValidateCreationOnly(payload.CreationArguments);
        var arguments = EpicAtCreation.UseResolvedArgument(
            payload.CreationArguments, ResolveIntentEpic(payload, workspace)).ToArray();
        string? briefPath = null;
        try
        {
            if (payload.BriefFileValueIndex is { } index)
            {
                briefPath = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("goal-creation"), $"{Guid.NewGuid():N}.txt");
                File.WriteAllText(briefPath, payload.Objective);
                arguments[index] = briefPath;
            }

            var agents = payload.Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            _ = CliCommandDispatcher.ExecuteCommand(arguments, kernel, workspace, ref agents,
                new InMemoryModelProviderRegistry([]), ref profiles, ref currentGoal,
                eventWriter: eventWriter, refinementCollaborationItemRaise: raiseCollaborationItem,
                finalizeGoalCreation: finalize);
        }
        finally
        {
            if (briefPath is not null) File.Delete(briefPath);
        }
    }

    private static string ResolveIntentEpic(GoalCreationOperatorIntentPayload payload, OrchestratorWorkspace workspace) =>
        payload.RequestedEpicId ?? EpicAtCreation.RequireGoalEpic(workspace,
            EpicAtCreation.ResolveGoalArgument(workspace, payload.CreationArguments),
            CliCommandHandlers.ResolveSourceBacklogItem(workspace, payload.CreationArguments, payload.Objective)?.Id);

    public void ValidatePrepared(
        AgentOrchestratorKernel currentKernel,
        GoalSnapshot prepared,
        OrchestratorWorkspace workspace,
        IReadOnlyCollection<string>? sourceDependencies,
        bool allowTerminalSourceClaimTakeover) =>
        GoalCreationPreconditionValidator.Validate(currentKernel, prepared, workspace,
            preparedSourceBacklogDependencies: sourceDependencies,
            allowTerminalSourceClaimTakeover: allowTerminalSourceClaimTakeover);

    public void Complete(
        GoalCreationOperatorIntentPayload payload,
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        bool replayed)
    {
        if (replayed)
            return;

        if (payload.Mode == "full")
            GoalCitedDefectAdvisory.Warn(goal.Objective, () => kernel.Goals, goal, workspace.ConductEventsLogPath);
        if (GoalCreationSummaryView.IsRequested(payload.CreationArguments))
            GoalCreationSummaryView.Print(goal, "created", workspace.PortfolioStorePath);
    }
}
