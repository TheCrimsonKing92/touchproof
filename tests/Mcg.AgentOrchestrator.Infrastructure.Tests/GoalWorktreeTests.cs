using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;


public sealed class GoalWorktreeReducedFixtureTests : GoalWorktreeTestBase
{
    [Xunit.Fact(DisplayName = "Reduced_seeded_repository_factory_creates_independent_current_state_stores")]
    public async Task ReducedSeededRepositoryFactoryCreatesIndependentCurrentStateStores()
    {
        var firstRepo = CreateReducedAcceptanceCohortRepository(renameInitialBranchToMain: false);
        var secondRepo = CreateReducedAcceptanceCohortRepository(renameInitialBranchToMain: false);
        try
        {
            var firstStatePath = OrchestratorWorkspace.ForDirectory(firstRepo).SqliteStatePath;
            var secondStatePath = OrchestratorWorkspace.ForDirectory(secondRepo).SqliteStatePath;
            Assert.NotEqual(firstRepo, secondRepo);
            Assert.NotEqual(firstStatePath, secondStatePath);
            Assert.True(StateDbMigrations.IsUpToDate(firstStatePath));
            Assert.True(StateDbMigrations.IsUpToDate(secondStatePath));

            var firstRepository = CreateMigratedStateRepository(firstStatePath);
            var firstKernel = await firstRepository.LoadAsync();
            var isolatedGoal = firstKernel.CreateGoal(
                "Persist only in the first reduced fixture",
                [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
            await firstRepository.SaveAsync(firstKernel);

            var reloadedFirst = await CreateMigratedStateRepository(firstStatePath).LoadAsync();
            var reloadedSecond = await CreateMigratedStateRepository(secondStatePath).LoadAsync();
            Assert.Equal(isolatedGoal.Id, Assert.Single(reloadedFirst.Goals).Id);
            Assert.Empty(reloadedSecond.Goals);
        }
        finally
        {
            DeleteDirectory(firstRepo);
            DeleteDirectory(secondRepo);
        }
    }
}

internal sealed class GoalWorktreeCleanupHooksBuilder
{
    private readonly GoalWorktreeCleanupHooks defaults = new();
    private readonly Func<string, GoalWorktreeDeleteResult> defaultDeleteForCleanup;

    public Action<string, int> BuildServerShutdown { get; set; }
    public DotnetBuildStorageRoot? BuildStorageRoot { get; set; }
    public ISandboxAclHelper SandboxAclHelper { get; set; }
    public Func<int, bool> TryKillRecordedProcess { get; set; }
    public Func<string, bool> DeleteDirectory { get; set; }
    public Func<string, GoalWorktreeDeleteResult> DeleteDirectoryForCleanup { get; set; }
    public Action<string, int, TimeSpan>? DeleteRetryWait { get; set; }
    public Func<string, int, string, bool, GitCli.GitResult> RunWorktreeRemove { get; set; }
    public Func<string, int, bool, GitCli.GitResult> RunWorktreePrune { get; set; }
    public Func<string, GitCli.GitResult> RunWorktreeList { get; set; }
    public Action<OrphanWorktreeSweepOutcome> OrphanSweepOutcomeSink { get; set; }
    public Func<string, IReadOnlyList<WorktreeLockHolder>> FindLockHoldersForCleanup { get; set; }
    public Action<GoalWorktreeCleanupWarning> CleanupWarningSink { get; set; }
    private Func<Func<long>?> cleanupElapsedFactory;
    public Func<long>? CleanupElapsedMilliseconds
    {
        get => cleanupElapsedFactory();
        set => cleanupElapsedFactory = () => value;
    }
    public Func<DateTimeOffset> CleanupUtcNow { get; set; }
    public TimeSpan CleanupBackoffDuration { get; set; }
    public TimeSpan CleanupBudgetExhaustedBackoffDuration { get; set; }
    public GoalWorktreeCleanupOptions CleanupOptions { get; set; }
    public string? CleanupAttentionStoreDirectory { get; set; }

    public GoalWorktreeCleanupHooksBuilder()
    {
        BuildServerShutdown = defaults.BuildServerShutdown;
        SandboxAclHelper = new DelegateSandboxAclHelper(defaults.ResetSandboxAcl);
        TryKillRecordedProcess = defaults.TryKillRecordedProcess;
        DeleteDirectory = defaults.DeleteDirectory;
        DeleteDirectoryForCleanup = defaults.DeleteDirectoryForCleanup;
        defaultDeleteForCleanup = DeleteDirectoryForCleanup;
        RunWorktreeRemove = defaults.RunWorktreeRemove;
        RunWorktreePrune = defaults.RunWorktreePrune;
        RunWorktreeList = defaults.RunWorktreeList;
        OrphanSweepOutcomeSink = defaults.OrphanSweepOutcomeSink;
        FindLockHoldersForCleanup = defaults.FindLockHoldersForCleanup;
        CleanupWarningSink = defaults.CleanupWarningSink;
        cleanupElapsedFactory = defaults.CleanupElapsedMilliseconds;
        CleanupUtcNow = defaults.CleanupUtcNow;
        CleanupBackoffDuration = defaults.CleanupBackoffDuration();
        CleanupBudgetExhaustedBackoffDuration = defaults.CleanupBudgetExhaustedBackoffDuration();
        CleanupOptions = defaults.CleanupOptions();
        CleanupAttentionStoreDirectory = defaults.CleanupAttentionStoreDirectory();
    }

    public GoalWorktreeCleanupHooks Build()
    {
        // The builder belongs to one test. Each operation receives a value snapshot,
        // including callbacks whose return values must not follow later arrangement.
        var acl = SandboxAclHelper;
        var elapsedFactory = cleanupElapsedFactory;
        var backoff = CleanupBackoffDuration;
        var budgetBackoff = CleanupBudgetExhaustedBackoffDuration;
        var options = CleanupOptions;
        var attentionDirectory = CleanupAttentionStoreDirectory;
        var hooks = defaults with
        {
            BuildServerShutdown = BuildServerShutdown,
            BuildStorageRoot = BuildStorageRoot,
            ResetSandboxAcl = acl.ResetSandboxAcl,
            TryKillRecordedProcess = TryKillRecordedProcess,
            DeleteDirectory = DeleteDirectory,
            DeleteRetryWait = DeleteRetryWait,
            RunWorktreeRemove = RunWorktreeRemove,
            RunWorktreePrune = RunWorktreePrune,
            RunWorktreeList = RunWorktreeList,
            OrphanSweepOutcomeSink = OrphanSweepOutcomeSink,
            FindLockHoldersForCleanup = FindLockHoldersForCleanup,
            CleanupWarningSink = CleanupWarningSink,
            CleanupElapsedMilliseconds = elapsedFactory,
            CleanupUtcNow = CleanupUtcNow,
            CleanupBackoffDuration = () => backoff,
            CleanupBudgetExhaustedBackoffDuration = () => budgetBackoff,
            CleanupOptions = () => options,
            CleanupAttentionStoreDirectory = () => attentionDirectory
        };
        return ReferenceEquals(DeleteDirectoryForCleanup, defaultDeleteForCleanup)
            ? hooks
            : hooks with { DeleteDirectoryForCleanup = DeleteDirectoryForCleanup };
    }

    public void ConfigureCleanup(GoalWorktreeCleanupOptions options, string? attentionStoreDirectory = null)
    {
        CleanupOptions = options.Validate();
        CleanupAttentionStoreDirectory = string.IsNullOrWhiteSpace(attentionStoreDirectory)
            ? null
            : Path.GetFullPath(attentionStoreDirectory);
    }

    private sealed class DelegateSandboxAclHelper(Action<string, int> reset) : ISandboxAclHelper
    {
        public void ResetSandboxAcl(string worktreePath, int timeoutMilliseconds) => reset(worktreePath, timeoutMilliseconds);
    }
}

// Audit fault hooks are process-wide and accept no workspace/goal scope. Exclude other
// collections while these injectors run, including callers with independently owned stores.
[Xunit.Collection(TestCollections.CliProcessEnvironment)]
public sealed class GoalWorktreeTestsAcceptanceRetry : GoalWorktreeTestBase
{
    [Xunit.Fact(DisplayName = "acceptance-retry_returns_failed_goal_to_verified_without_mutating_tasks")]
    public void AcceptanceRetryReturnsFailedGoalToVerifiedWithoutMutatingTasks()
    {
        var repo = CreateSeededRepository();
        try
        {
            const string operatorReason = "Build slot was locked by a stale test host.";
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Re-gate environmental acceptance failure", repo);
            var task = goal.Tasks.Single();
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.Equal(1, kernel.RecordCriterionRetryFeedback(goal.Id, task.Id, ["prior automatic retry"]));
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["infrastructure tests: Cli"],
                "Acceptance failed in the environment.",
                branchHeadSha: mainHead,
                mainHeadSha: mainHead));

            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            OperatorInbox.RecordLandingEscalation(workspace, goal, "Acceptance failed.", "conductor:acceptance");
            var context = CreateAcceptanceContext(kernel, repo, goal);

            var output = CaptureConsole(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "Build slot was locked", "by a stale test host.", "--confirm-acceptance-retry"],
                context));

            Assert.Contains("Acceptance retry scheduled", output);
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Null(goal.LatestAcceptanceFailure);
            Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
            Assert.Equal(1, goal.OperatorAcceptanceRegateCount);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            Assert.Null(task.LastDispatch);
            Assert.NotNull(task.LastVerification);

            var journalEntry = GoalOperationJournal.Read(repo, goal.Id).Entries
                .Last(entry => entry.Operation == "acceptance-retry");
            Assert.Equal(operatorReason, journalEntry.OperatorReason);
            Assert.Equal(mainHead, journalEntry.PriorGateMainSha);
            Assert.Equal(mainHead, journalEntry.CurrentHeadMainSha);
            Assert.Equal(1, journalEntry.OperatorRegateCount);

            using var escalationDocument = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json")));
            var escalation = escalationDocument.RootElement.GetProperty("items")[0];
            Assert.Equal(goal.Id.Value, escalation.GetProperty("goalId").GetString());
            Assert.Equal("acceptance-retry", escalation.GetProperty("resolvedBy").GetString());
            Assert.Equal(operatorReason, escalation.GetProperty("resolutionReason").GetString());
            Assert.False(escalation.GetProperty("resolvedAtUtc").ValueKind == JsonValueKind.Null);

            var restoredGoal = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot()).GetGoal(goal.Id);
            Assert.Equal(0, restoredGoal.AutomaticAcceptanceRetryCount);
            Assert.Equal(1, restoredGoal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_requires_confirmation_before_goal_validation")]
    public void AcceptanceRetryRequiresConfirmationBeforeGoalValidation()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Guard acceptance retry", repo);
            var context = CreateAcceptanceContext(kernel, repo, goal);

            var usageError = Assert.Throws<ArgumentException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired"],
                context));
            Assert.Equal(CliCommandHelp.AcceptanceRetryUsage, usageError.Message);

            var stateError = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                context));
            Assert.Contains("is Verified, not AcceptanceFailed", stateError.Message);
            Assert.Equal(0, goal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_names_incomplete_task_and_correct_recovery_verb")]
    public void AcceptanceRetryNamesIncompleteTaskAndCorrectRecoveryVerb()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Reject re-gate over failed work", repo);
            var task = goal.Tasks.Single();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["environmental failure"],
                "Acceptance failed."));
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "Implementation is now known to be wrong.");

            var error = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "try again", "--confirm-acceptance-retry"],
                CreateAcceptanceContext(kernel, repo, goal)));

            Assert.Contains("task 1 is Failed", error.Message);
            Assert.Contains($"retry {goal.Id.Value[..8]} 1 <reason>", error.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
            Assert.NotNull(goal.LatestAcceptanceFailure);
            Assert.Equal(0, goal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_requires_passed_verification_for_completed_tasks")]
    public void AcceptanceRetryRequiresPassedVerificationForCompletedTasks()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Reject completed work without a passed receipt", repo);
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed."));
            var snapshot = kernel.ExportSnapshot();
            var goalSnapshot = Assert.Single(snapshot.Goals);
            var taskSnapshot = Assert.Single(goalSnapshot.Tasks);
            var corruptKernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals =
                [
                    goalSnapshot with
                    {
                        Tasks = [taskSnapshot with { LastVerification = null }]
                    }
                ]
            });

            var error = Assert.Throws<InvalidOperationException>(() =>
                corruptKernel.ValidateAcceptanceGateRetry(goal.Id, "environment repaired"));

            Assert.Contains("task 1", error.Message);
            Assert.Contains("Completed but has no verification", error.Message);
            Assert.Contains("verify-manual", error.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, corruptKernel.GetGoal(goal.Id).Status);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_requires_prior_gate_main_sha_before_mutating_goal")]
    public void AcceptanceRetryRequiresPriorGateMainShaBeforeMutatingGoal()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Reject unverifiable acceptance retry journal", repo);
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["environmental failure"],
                "Acceptance failed without a main SHA."));

            var error = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                CreateAcceptanceContext(kernel, repo, goal)));

            Assert.Contains("prior failing gate's main HEAD SHA", error.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
            Assert.NotNull(goal.LatestAcceptanceFailure);
            Assert.Equal(0, goal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_allows_cancelled_task_and_caps_operator_regates_at_three")]
    public void AcceptanceRetryAllowsCancelledTaskAndCapsOperatorRegatesAtThree()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Bound repeated environmental re-gates", repo);
            var task = goal.Tasks.Single();
            var context = CreateAcceptanceContext(kernel, repo, goal);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();

            for (var attempt = 1; attempt <= Goal.OperatorAcceptanceRegateCap; attempt++)
            {
                Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, $"Acceptance attempt {attempt}."));
                Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                    goal.Id,
                    ["transient environment failure"],
                    $"Acceptance attempt {attempt} failed.",
                    mainHeadSha: mainHead));
                if (attempt == 1)
                {
                    kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Cancelled, "Operator deliberately descoped task.");
                    kernel.RecordTaskVerification(
                        goal.Id,
                        task.Id,
                        new TaskVerificationRecord(
                            "stale verification",
                            repo,
                            1,
                            string.Empty,
                            "Failed before the task was deliberately cancelled.",
                            DateTimeOffset.UtcNow));
                }

                OperatorInbox.RecordLandingEscalation(
                    context.Workspace,
                    goal,
                    $"Acceptance attempt {attempt} failed.",
                    "conductor:acceptance");
                CliCommandHandlers.Execute(
                    ["acceptance-retry", goal.Id.Value[..8], $"environment repair {attempt}", "--confirm-acceptance-retry"],
                    context);
                Assert.Equal(attempt, goal.OperatorAcceptanceRegateCount);
                Assert.Equal(WorkTaskStatus.Cancelled, task.Status);
            }

            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Acceptance attempt four."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["persistent environment failure"],
                "Acceptance attempt four failed.",
                mainHeadSha: mainHead));

            var error = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "fourth repair", "--confirm-acceptance-retry"],
                context));
            Assert.Contains("cap of 3 operator re-gates", error.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
            Assert.Equal(Goal.OperatorAcceptanceRegateCap, goal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_refuses_corrupt_escalation_store_without_mutating_goal")]
    public void AcceptanceRetryRefusesCorruptEscalationStoreWithoutMutatingGoal()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Preserve failed state when escalation audit cannot load", repo);
            var task = goal.Tasks.Single();
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            var context = CreateAcceptanceContext(kernel, repo, goal);
            Directory.CreateDirectory(context.Workspace.OrchestratorDirectory);
            File.WriteAllText(
                Path.Combine(context.Workspace.OrchestratorDirectory, "landing-escalations.json"),
                "{ malformed");

            var error = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                context));

            Assert.Contains("Could not read landing escalation store", error.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
            Assert.NotNull(goal.LatestAcceptanceFailure);
            Assert.Equal(0, goal.OperatorAcceptanceRegateCount);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            Assert.DoesNotContain(
                GoalOperationJournal.Read(repo, goal.Id).Entries,
                entry => entry.Operation == "acceptance-retry");

            File.WriteAllText(
                Path.Combine(context.Workspace.OrchestratorDirectory, "landing-escalations.json"),
                """{"items":[]}""");
            var missingError = Assert.Throws<InvalidOperationException>(() => CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                context));
            Assert.Contains("no unresolved landing escalation", missingError.Message);
            Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
            Assert.Equal(0, goal.OperatorAcceptanceRegateCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_migrates_legacy_escalation_before_resolving_it")]
    public void AcceptanceRetryMigratesLegacyEscalationBeforeResolvingIt()
    {
        var repo = CreateSeededRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Resolve a pre-upgrade landing escalation", repo);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            var failureOccurredAt = goal.LatestAcceptanceFailure!.OccurredAt;
            var escalationPath = Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json");
            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            File.WriteAllText(
                escalationPath,
                JsonSerializer.Serialize(new
                {
                    items = new[]
                    {
                        new
                        {
                            goalId = goal.Id.Value,
                            reason = "Acceptance failed.",
                            integrationBranch = "conductor:acceptance",
                            escalatedAt = DateTimeOffset.UtcNow,
                            resolvedAtUtc = (DateTimeOffset?)null,
                            resolvedBy = (string?)null,
                            resolutionReason = (string?)null
                        }
                    }
                }));

            CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                CreateAcceptanceContext(kernel, repo, goal));

            using var document = JsonDocument.Parse(File.ReadAllText(escalationPath));
            var escalation = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("acceptance-retry", escalation.GetProperty("resolvedBy").GetString());
            Assert.Equal(
                "environment repaired",
                escalation.GetProperty("resolutionReason").GetString());
            Assert.Equal(
                failureOccurredAt,
                escalation.GetProperty("acceptanceFailureOccurredAt").GetDateTimeOffset());
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_stale_acceptance_failed_snapshot_cannot_reopen_resolved_escalation")]
    public void AcceptanceRetryStaleAcceptanceFailedSnapshotCannotReopenResolvedEscalation()
    {
        var repo = CreateSeededRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Do not reopen a resolved acceptance incident", repo);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            var staleGoal = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot()).GetGoal(goal.Id);
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                "Acceptance failed.",
                "conductor:acceptance");

            CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                CreateAcceptanceContext(kernel, repo, goal));
            OperatorInbox.RecordLandingEscalation(
                workspace,
                staleGoal,
                "Acceptance failed.",
                "conductor:acceptance");

            using var escalationDocument = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json")));
            var escalation = Assert.Single(escalationDocument.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("acceptance-retry", escalation.GetProperty("resolvedBy").GetString());
            Assert.NotEqual(JsonValueKind.Null, escalation.GetProperty("resolvedAtUtc").ValueKind);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_old_resolution_callback_does_not_resolve_newer_failure")]
    public async Task AcceptanceRetryOldResolutionCallbackDoesNotResolveNewerFailure()
    {
        var repo = CreateSeededRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var firstFailureAt = new DateTimeOffset(2026, 7, 26, 4, 0, 0, TimeSpan.Zero);
            var kernel = new AgentOrchestratorKernel(new TestClock(firstFailureAt));
            var goal = CreateCompletedGoal(kernel, "Preserve a newer live acceptance incident", repo);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            var oldFailureOccurredAt = goal.LatestAcceptanceFailure!.OccurredAt;
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                "Acceptance failed.",
                "conductor:acceptance");

            var newerKernel = AgentOrchestratorKernel.FromSnapshot(
                kernel.ExportSnapshot(),
                new TestClock(firstFailureAt.AddMinutes(1)));
            Assert.Equal(1, newerKernel.RetryAcceptanceGate(goal.Id, "First environment repair."));
            Assert.True(newerKernel.BeginGoalAcceptanceVerification(goal.Id, "Re-run acceptance."));
            Assert.True(newerKernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["second transient environment failure"],
                "Acceptance failed again.",
                mainHeadSha: mainHead));
            var newerGoal = newerKernel.GetGoal(goal.Id);
            var newerFailureOccurredAt = newerGoal.LatestAcceptanceFailure!.OccurredAt;
            Assert.NotEqual(oldFailureOccurredAt, newerFailureOccurredAt);

            using var resolutionEntered = new ManualResetEventSlim();
            using var newerEscalationRecorded = new ManualResetEventSlim();
            using var resolutionHook = OperatorInbox.UseBeforeLandingEscalationResolution(() =>
            {
                resolutionEntered.Set();
                Assert.True(newerEscalationRecorded.Wait(TimeSpan.FromSeconds(10)));
            });

            var resolutionTask = Task.Run(() => OperatorInbox.ResolveLandingEscalation(
                workspace,
                goal,
                "First environment repair.",
                acceptanceFailureOccurredAt: oldFailureOccurredAt));
            Assert.True(resolutionEntered.Wait(TimeSpan.FromSeconds(10)));
            OperatorInbox.RecordLandingEscalation(
                workspace,
                newerGoal,
                "Acceptance failed again.",
                "conductor:acceptance");
            newerEscalationRecorded.Set();

            Assert.False(await resolutionTask);
            using var escalationDocument = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json")));
            var escalation = Assert.Single(escalationDocument.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(newerFailureOccurredAt, escalation.GetProperty("acceptanceFailureOccurredAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, escalation.GetProperty("resolvedAtUtc").ValueKind);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_outbox_rolls_back_with_commit_and_replays_pending_audit")]
    public void AcceptanceRetryOutboxRollsBackWithCommitAndReplaysPendingAudit()
    {
        var repo = CreateSeededRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var failOutboxCommit = false;
            var repository = CreateMigratedStateRepository(
                workspace.SqliteStatePath,
                statementObserver: null,
                telemetryOptions: null,
                beforeOutboxCommit: () =>
                {
                    if (failOutboxCommit)
                    {
                        throw new IOException("Injected SQLite commit failure.");
                    }
                });
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Roll back re-gate when audit persistence fails", repo);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                "Acceptance failed.",
                "conductor:acceptance");
            repository.SaveAsync(kernel).GetAwaiter().GetResult();
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var providers = new InMemoryModelProviderRegistry([]);
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = goal;

            failOutboxCommit = true;
            var commitError = Assert.Throws<IOException>(() => CliPersistentStateRunner.ExecuteCommand(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                repository,
                workspace,
                ref agents,
                providers,
                ref profiles,
                ref currentGoal));
            Assert.Contains("Injected SQLite commit failure", commitError.Message);
            AssertAcceptanceRetryRolledBack(repository, goal.Id);
            Assert.Empty(repository
                .ListOutboxMessagesAsync(GoalOperationJournal.AcceptanceRetryAuditOutboxKind)
                .GetAwaiter()
                .GetResult());
            Assert.DoesNotContain(
                GoalOperationJournal.Read(repo, goal.Id).Entries,
                entry => entry.Operation == "acceptance-retry");
            using (var unresolvedDocument = JsonDocument.Parse(
                       File.ReadAllText(Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json"))))
            {
                var unresolved = Assert.Single(
                    unresolvedDocument.RootElement.GetProperty("items").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, unresolved.GetProperty("resolvedAtUtc").ValueKind);
            }

            failOutboxCommit = false;
            using (OperatorInbox.UseBeforeLandingEscalationResolution(() =>
                throw new IOException("Injected post-commit audit failure.")))
            {
                var changedDespiteAuditError = CliPersistentStateRunner.ExecuteCommand(
                    ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                    repository,
                    workspace,
                    ref agents,
                    providers,
                    ref profiles,
                    ref currentGoal);
                Assert.True(changedDespiteAuditError);
                var committedGoal = repository.LoadAsync().GetAwaiter().GetResult().GetGoal(goal.Id);
                Assert.Equal(GoalStatus.Verified, committedGoal.Status);
                Assert.Null(committedGoal.LatestAcceptanceFailure);
                Assert.Equal(1, committedGoal.OperatorAcceptanceRegateCount);
                Assert.Single(repository
                    .ListOutboxMessagesAsync(GoalOperationJournal.AcceptanceRetryAuditOutboxKind)
                    .GetAwaiter()
                    .GetResult());
            }
            var newerKernel = repository.LoadAsync().GetAwaiter().GetResult();
            Assert.True(newerKernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance again."));
            Assert.True(newerKernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["second transient environment failure"],
                "Acceptance failed again.",
                mainHeadSha: mainHead));
            var newerGoal = newerKernel.GetGoal(goal.Id);
            var newerFailureOccurredAt = newerGoal.LatestAcceptanceFailure!.OccurredAt;
            OperatorInbox.RecordLandingEscalation(
                workspace,
                newerGoal,
                "Acceptance failed again.",
                "conductor:acceptance");
            repository.SaveAsync(newerKernel).GetAwaiter().GetResult();

            var changed = CliPersistentStateRunner.ExecuteCommand(
                ["goals"],
                repository,
                workspace,
                ref agents,
                providers,
                ref profiles,
                ref currentGoal,
                skipReadOnlyRoute: true);

            Assert.False(changed);
            Assert.Empty(repository
                .ListOutboxMessagesAsync(GoalOperationJournal.AcceptanceRetryAuditOutboxKind)
                .GetAwaiter()
                .GetResult());
            Assert.Single(
                GoalOperationJournal.Read(repo, goal.Id).Entries,
                entry => entry.Operation == "acceptance-retry");
            using var resolvedDocument = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(workspace.OrchestratorDirectory, "landing-escalations.json")));
            var currentEscalation = Assert.Single(
                resolvedDocument.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(
                newerFailureOccurredAt,
                currentEscalation.GetProperty("acceptanceFailureOccurredAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, currentEscalation.GetProperty("resolvedAtUtc").ValueKind);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_outbox_quarantines_poison_without_blocking_unrelated_command")]
    public void AcceptanceRetryOutboxQuarantinesPoisonWithoutBlockingUnrelatedCommand()
    {
        var repo = CreateSeededRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            var orphanKernel = new AgentOrchestratorKernel();
            var orphanGoal = orphanKernel.CreateGoal("Orphaned acceptance retry audit");
            var messages = new OrchestratorStateOutboxMessage[]
            {
                new(
                    "acceptance-retry-audit:malformed",
                    GoalOperationJournal.AcceptanceRetryAuditOutboxKind,
                    "{ malformed",
                    DateTimeOffset.UtcNow),
                GoalOperationJournal.CreateAcceptanceRetryAuditMessage(
                    orphanGoal,
                    "environment repaired",
                    new string('a', 40),
                    new string('b', 40),
                    1,
                    DateTimeOffset.UtcNow)
            };
            repository.TransactWithOutboxAsync(
                    (_, _) => Task.FromResult((
                        ShouldSave: false,
                        Result: 0,
                        OutboxMessages: (IReadOnlyList<OrchestratorStateOutboxMessage>)messages)))
                .GetAwaiter()
                .GetResult();

            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var providers = new InMemoryModelProviderRegistry([]);
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            var changed = CliPersistentStateRunner.ExecuteCommand(
                ["goals"],
                repository,
                workspace,
                ref agents,
                providers,
                ref profiles,
                ref currentGoal,
                skipReadOnlyRoute: true);

            Assert.False(changed);
            Assert.Empty(repository
                .ListOutboxMessagesAsync(GoalOperationJournal.AcceptanceRetryAuditOutboxKind)
                .GetAwaiter()
                .GetResult());
            using var connection = new SqliteConnection(
                $"Data Source={workspace.SqliteStatePath};Mode=ReadOnly;Pooling=False;");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM state_outbox
                WHERE quarantined_at IS NOT NULL
                  AND quarantine_reason IS NOT NULL
                """;
            Assert.Equal(2L, (long)command.ExecuteScalar()!);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_outbox_simultaneous_drainers_apply_audit_once")]
    public async Task AcceptanceRetryOutboxSimultaneousDrainersApplyAuditOnce()
    {
        var repo = CreateSeededRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Claim acceptance retry audit once", repo);
            var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["transient environment failure"],
                "Acceptance failed.",
                mainHeadSha: mainHead));
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                "Acceptance failed.",
                "conductor:acceptance");
            repository.SaveAsync(kernel).GetAwaiter().GetResult();

            using var pendingAuditHook = GoalOperationJournal.UseBeforeAcceptanceRetryAppend(() =>
                throw new IOException("Leave the committed audit pending."));
            RunPersistentCommand(
                repository,
                workspace,
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"]);
            Assert.Single(repository
                .ListOutboxMessagesAsync(GoalOperationJournal.AcceptanceRetryAuditOutboxKind)
                .GetAwaiter()
                .GetResult());

            using var firstDrainerEnteredJournal = new ManualResetEventSlim();
            using var releaseFirstDrainer = new ManualResetEventSlim();
            var journalHookCalls = 0;
            using var drainerHook = GoalOperationJournal.UseBeforeAcceptanceRetryAppend(() =>
            {
                Assert.Equal(1, Interlocked.Increment(ref journalHookCalls));
                firstDrainerEnteredJournal.Set();
                Assert.True(releaseFirstDrainer.Wait(TimeSpan.FromSeconds(10)));
            });

            var firstDrainer = Task.Factory.StartNew(
                () => RunPersistentCommand(repository, workspace, ["goals"], skipReadOnlyRoute: true),
                CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
            Assert.True(firstDrainerEnteredJournal.Wait(TimeSpan.FromSeconds(10)));
            var secondDrainerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondDrainer = Task.Factory.StartNew(
                () =>
                {
                    secondDrainerStarted.SetResult();
                    return RunPersistentCommand(
                        // The primary helper already migrated this store; a competing drainer must not run DDL.
                        new SqliteOrchestratorStateRepository(workspace.SqliteStatePath),
                        workspace,
                        ["goals"],
                        skipReadOnlyRoute: true);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
            await secondDrainerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            releaseFirstDrainer.Set();

            Assert.False(await firstDrainer);
            Assert.False(await secondDrainer);
            Assert.Equal(1, journalHookCalls);
            Assert.Empty(await repository.ListOutboxMessagesAsync(
                GoalOperationJournal.AcceptanceRetryAuditOutboxKind));
            Assert.Single(
                GoalOperationJournal.Read(repo, goal.Id).Entries,
                entry => entry.Operation == "acceptance-retry");
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static bool RunPersistentCommand(
        ITransactionalOrchestratorStateRepository repository,
        OrchestratorWorkspace workspace,
        IReadOnlyList<string> args,
        bool skipReadOnlyRoute = false)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        return CliPersistentStateRunner.ExecuteCommand(
            args,
            repository,
            workspace,
            ref agents,
            providers,
            ref profiles,
            ref currentGoal,
            skipReadOnlyRoute: skipReadOnlyRoute);
    }

    private static void AssertAcceptanceRetryRolledBack(
        SqliteOrchestratorStateRepository repository,
        GoalId goalId)
    {
        var committedGoal = repository.LoadAsync().GetAwaiter().GetResult().GetGoal(goalId);
        Assert.Equal(GoalStatus.AcceptanceFailed, committedGoal.Status);
        Assert.NotNull(committedGoal.LatestAcceptanceFailure);
        Assert.Equal(0, committedGoal.OperatorAcceptanceRegateCount);
    }
}

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class GoalWorktreeAcceptanceContentionTests : GoalWorktreeTestBase
{
    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void AcceptanceAttemptUsesOwnedStorageForRealPermitWait(bool useOwningRoot)
    {
        using var owner = new TemporaryBuildStorageRoot();
        using var other = new TemporaryBuildStorageRoot();
        var parentRoot = Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
        var attemptRoot = Path.Combine(Path.GetTempPath(), $"mcg-owned-acceptance-{Guid.NewGuid():N}");
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateCompletedGoal(kernel, "Verify the owned acceptance permit namespace.", Environment.CurrentDirectory);
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Owned.cs"], "branch", "main");
        var heldPermits = new List<FileStream>();
        try
        {
            for (var slot = 0; slot < DotnetBuildEnvironmentManager.BuildConcurrencySlotCount; slot++)
            {
                heldPermits.Add(DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: owner.StorageRoot), TimeSpan.Zero));
            }

            _ = DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: other.StorageRoot);
            var selectedRoot = useOwningRoot ? owner.StorageRoot : other.StorageRoot;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, buildPermitBusyTimeout: TimeSpan.Zero, buildStorageRoot: selectedRoot);
            var decision = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative,
                (item, _, _, _, _) => ConductorParallelAcceptanceRunResult.Accepted(
                    item, AcceptanceVerificationSummary.PassedWithNoUnmetCriteria));
            Assert.True(Directory.Exists(DotnetBuildEnvironmentManager.GoalRoot(goal.Id, selectedRoot)));
            void AssertBlocked() => Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot, decision.Attempt.Outcome);
            if (useOwningRoot)
            {
                AssertBlocked();
                Assert.Equal(AcceptanceBuildPermitWaitReason.AllPermitsBusy, decision.Attempt.BuildPermitWaitReason);
            }
            else
            {
                Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, decision.Attempt.Outcome);
                Assert.Throws<Xunit.Sdk.EqualException>(AssertBlocked);
            }
            Assert.Equal(parentRoot, Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable));
        }
        finally
        {
            foreach (var permit in heldPermits)
                permit.Dispose();

            if (Directory.Exists(attemptRoot)) Directory.Delete(attemptRoot, recursive: true);
        }
    }

    [Xunit.Fact]
    public void AcceptanceLaunchCarriesExplicitStorageWithoutChangingAttemptMetadata()
    {
        using var owner = new TemporaryBuildStorageRoot();
        var parentRoot = Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
        Assert.False(string.IsNullOrWhiteSpace(parentRoot));
        Assert.NotEqual(parentRoot, owner.StorageRoot.RootPath);
        var attemptRoot = Path.Combine(Path.GetTempPath(), $"mcg-storage-transport-{Guid.NewGuid():N}");
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateCompletedGoal(kernel, "Preserve acceptance storage across owned child launch.", Environment.CurrentDirectory);
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Owned.cs"], "branch", "main");
        try
        {
            ConductorParallelAcceptanceOwnedProcessLaunch? observedLaunch = null;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, executionDirectory: attemptRoot, buildStorageRoot: owner.StorageRoot,
                isProcessAlive: _ => true,
                launchOwnedProcess: launch =>
                {
                    observedLaunch = launch;
                    return new ConductorParallelAcceptanceOwnedProcessLaunchResult(Environment.ProcessId);
                });
            var decision = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative,
                (item, _, _, _, _) => ConductorParallelAcceptanceRunResult.Accepted(
                    item, AcceptanceVerificationSummary.PassedWithNoUnmetCriteria));
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var json = File.ReadAllText(decision.Attempt.MetadataPath);
            var restored = Assert.IsType<ConductorParallelAcceptanceAttempt>(
                JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(json, options));
            Assert.NotNull(observedLaunch);
            Assert.Equal(owner.StorageRoot, observedLaunch.BuildStorageRoot);
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject().ContainsKey("buildStorageRoot"));
            var startInfo = ConductorParallelAcceptanceAttemptCoordinator.BuildOwnedProcessStartInfo(
                restored, observedLaunch.BuildStorageRoot, "dotnet", [typeof(GoalWorktreeAcceptanceContentionTests).Assembly.Location]);
            Assert.Equal(owner.StorageRoot.RootPath, startInfo.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable]);
            Assert.Equal(parentRoot, Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable));

            var legacyStart = ConductorParallelAcceptanceAttemptCoordinator.BuildOwnedProcessStartInfo(
                restored, null, "dotnet", [typeof(GoalWorktreeAcceptanceContentionTests).Assembly.Location]);
            Assert.False(legacyStart.Environment.ContainsKey(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable));
        }
        finally
        {
            if (Directory.Exists(attemptRoot)) Directory.Delete(attemptRoot, recursive: true);
        }
    }

    [Xunit.Fact(DisplayName = "GoalWorktree_acceptance_contention_reconciles_blocked_attempt_before_clean_regate")]
    public void GoalWorktreeAcceptanceContentionReconcilesBlockedAttemptBeforeCleanRegate()
    {
        using var isolatedRoot = new TemporaryBuildStorageRoot();
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateCompletedGoal(kernel, "Verify clean acceptance re-gate.", Environment.CurrentDirectory);
        var candidate = ConductorParallelAcceptanceCandidate.Create(
            goal,
            0,
            ["src/Regate.cs"],
            "branch",
            "main");
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(goal.Id, "contention-incumbent", storageRoot: isolatedRoot.StorageRoot);
        var buildPermit = environment.BuildPermitIndex
            ?? throw new InvalidOperationException("Goal build permit was not assigned.");
        var attemptRoot = Path.Combine(Path.GetTempPath(), $"mcg-regate-{Guid.NewGuid():N}");
        var permitLeases = new List<FileStream>();

        try
        {
            ConductorParallelAcceptanceAttemptDecision blocked;
            try
            {
                foreach (var permitIndex in Enumerable.Range(0, DotnetBuildEnvironmentManager.BuildConcurrencySlotCount))
                {
                    permitLeases.Add(DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(
                        DotnetBuildEnvironmentManager.CreateStableSlotAttempt(permitIndex, storageRoot: isolatedRoot.StorageRoot),
                        TimeSpan.Zero));
                }

                var blockedCoordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                    attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                    runInline: true,
                    buildPermitBusyTimeout: TimeSpan.Zero, buildStorageRoot: isolatedRoot.StorageRoot);
                blocked = blockedCoordinator.Evaluate(
                    candidate,
                    ConductorAutonomyPolicy.Conservative,
                    (attemptCandidate, _, _, _, _) => ConductorParallelAcceptanceRunResult.Accepted(
                        attemptCandidate,
                        AcceptanceVerificationSummary.PassedWithNoUnmetCriteria));

                Xunit.Assert.Equal(
                    ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot,
                    blocked.Attempt.Outcome);
                Xunit.Assert.Equal(
                    AcceptanceBuildPermitWaitReason.AllPermitsBusy,
                    blocked.Attempt.BuildPermitWaitReason);
                blockedCoordinator.MarkReconciled(blocked.Attempt);
            }
            finally
            {
                foreach (var permitLease in permitLeases)
                {
                    permitLease.Dispose();
                }
            }

            var regateCoordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                runInline: true, buildStorageRoot: isolatedRoot.StorageRoot);
            var regated = regateCoordinator.Evaluate(
                candidate,
                ConductorAutonomyPolicy.Conservative,
                (attemptCandidate, _, lease, _, _) =>
                {
                    Xunit.Assert.NotNull(lease);
                    return ConductorParallelAcceptanceRunResult.Accepted(
                        attemptCandidate,
                        AcceptanceVerificationSummary.PassedWithNoUnmetCriteria);
                });

            Xunit.Assert.Equal(
                ConductorParallelAcceptanceAttemptOutcome.Passed,
                regated.Attempt.Outcome);
            Xunit.Assert.Equal(GoalStatus.Verified, goal.Status);
            Xunit.Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(buildPermit, storageRoot: isolatedRoot.StorageRoot));
        }
        finally
        {
            if (Directory.Exists(attemptRoot))
            {
                Directory.Delete(attemptRoot, recursive: true);
            }
        }
    }

    [Xunit.Fact(DisplayName = "GoalWorktree_concurrent_verified_goals_produce_complete_isolated_partition_sets")]
    public async Task GoalWorktreeConcurrentVerifiedGoalsProduceCompleteIsolatedPartitionSets()
    {
        using var isolatedRoot = new TemporaryBuildStorageRoot();
        var kernel = new AgentOrchestratorKernel();
        var goalA = CreateCompletedGoal(kernel, "Verify isolated acceptance A.", Environment.CurrentDirectory);
        var goalAPermit = DotnetBuildEnvironmentManager.CreateAttempt(goalA.Id, "permit-probe", storageRoot: isolatedRoot.StorageRoot).BuildPermitIndex
            ?? throw new InvalidOperationException("Goal A build permit was not assigned.");
        var goalB = CreateCompletedGoal(kernel, "Verify isolated acceptance B.", Environment.CurrentDirectory);
        var goalBPermit = DotnetBuildEnvironmentManager.CreateAttempt(goalB.Id, "permit-probe", storageRoot: isolatedRoot.StorageRoot).BuildPermitIndex
            ?? throw new InvalidOperationException("Goal B build permit was not assigned.");
        for (var attempt = 0;
             attempt < 128 && goalAPermit == goalBPermit;
             attempt++)
        {
            goalB = CreateCompletedGoal(
                kernel,
                $"Verify isolated acceptance B retry {attempt}.",
                Environment.CurrentDirectory);
            goalBPermit = DotnetBuildEnvironmentManager.CreateAttempt(goalB.Id, "permit-probe", storageRoot: isolatedRoot.StorageRoot).BuildPermitIndex
                ?? throw new InvalidOperationException("Goal B build permit was not assigned.");
        }

        Xunit.Assert.NotEqual(goalAPermit, goalBPermit);
        var candidateA = ConductorParallelAcceptanceCandidate.Create(
            goalA,
            0,
            ["src/AcceptanceA.cs"],
            "branch-a",
            "main");
        var candidateB = ConductorParallelAcceptanceCandidate.Create(
            goalB,
            1,
            ["src/AcceptanceB.cs"],
            "branch-b",
            "main");
        var attemptRoot = Path.Combine(Path.GetTempPath(), $"mcg-concurrent-gates-{Guid.NewGuid():N}");
        var bothExecuting = new CountdownEvent(2);
        var release = new ManualResetEventSlim();
        var coverageByGoal = new ConcurrentDictionary<string, TestCoverageInvariantResult>();
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, buildStorageRoot: isolatedRoot.StorageRoot);

        try
        {
            ConductorParallelAcceptanceRunResult RunPartition(
                ConductorParallelAcceptanceCandidate candidate,
                DotnetBuildEnvironmentLease? lease)
            {
                Xunit.Assert.NotNull(lease);
                bothExecuting.Signal();
                Xunit.Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                var testName = $"{candidate.GoalPrefix}.PartitionRuns";
                var trx = WritePassingTrx(lease!.Environment.ArtifactsPath, testName);
                var coverage = TestCoverageInvariant.Evaluate(
                    new HashSet<string>([testName], StringComparer.OrdinalIgnoreCase),
                    [new TestPartitionCoverage($"{candidate.GoalPrefix}-partition", true, [trx])]);
                coverageByGoal[candidate.Goal.Id.Value] = coverage;
                return ConductorParallelAcceptanceRunResult.Accepted(
                    candidate,
                    AcceptanceVerificationSummary.PassedWithNoUnmetCriteria);
            }

            var attemptA = Task.Run(() => coordinator.Evaluate(
                candidateA,
                ConductorAutonomyPolicy.Conservative,
                (candidate, _, lease, _, _) => RunPartition(candidate, lease)));
            var attemptB = Task.Run(() => coordinator.Evaluate(
                candidateB,
                ConductorAutonomyPolicy.Conservative,
                (candidate, _, lease, _, _) => RunPartition(candidate, lease)));

            Xunit.Assert.True(bothExecuting.Wait(TimeSpan.FromSeconds(5)));
            release.Set();
            var decisions = await Task.WhenAll(attemptA, attemptB);

            Xunit.Assert.All(
                decisions,
                decision => Xunit.Assert.Equal(
                    ConductorParallelAcceptanceAttemptOutcome.Passed,
                    decision.Attempt.Outcome));
            Xunit.Assert.Equal(2, coverageByGoal.Count);
            Xunit.Assert.All(coverageByGoal.Values, coverage =>
            {
                Xunit.Assert.True(coverage.Passed);
                Xunit.Assert.Empty(coverage.EmptyPartitions);
            });
            Xunit.Assert.Equal(
                GoalStatus.Verified,
                goalA.Status);
            Xunit.Assert.Equal(GoalStatus.Verified, goalB.Status);
            Xunit.Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(goalAPermit, storageRoot: isolatedRoot.StorageRoot));
            Xunit.Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(goalBPermit, storageRoot: isolatedRoot.StorageRoot));
        }
        finally
        {
            release.Set();
            if (Directory.Exists(attemptRoot))
            {
                Directory.Delete(attemptRoot, recursive: true);
            }
        }
    }

    private static string WritePassingTrx(string directory, string testName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.trx");
        File.WriteAllText(
            path,
            $"""
            <TestRun>
              <TestDefinitions>
                <UnitTest id="1" name="{testName}" />
              </TestDefinitions>
              <Results>
                <UnitTestResult testId="1" testName="{testName}" outcome="Passed" />
              </Results>
            </TestRun>
            """);
        return path;
    }

    private sealed class TemporaryBuildStorageRoot : IDisposable
    {
        public DotnetBuildStorageRoot StorageRoot { get; }
        private readonly string _root;

        public TemporaryBuildStorageRoot()
        {
            _root = Path.Combine(
                Path.GetTempPath(),
                $"{DotnetBuildEnvironmentManager.RootDirectoryName}-goal-contention-{Guid.NewGuid():N}");
            StorageRoot = new DotnetBuildStorageRoot(_root);

        }

        public void Dispose()
        {

            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
