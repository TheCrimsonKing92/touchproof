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
