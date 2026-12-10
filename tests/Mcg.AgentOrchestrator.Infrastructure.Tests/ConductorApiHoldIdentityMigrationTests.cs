using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the key, fingerprint, and provider runner are injected.
public sealed class ConductorApiHoldIdentityMigrationTests
{
    internal const string Key = "migration-fixture-key";
    internal static string LegacyIdentity { get; } = "api-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)));

    [Fact]
    public void Apply_RewritesAllProvenAttemptsAndOnlyReportsChangedGoals()
    {
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = ProviderHoldDispatchScenarioTests.NewGoal(kernel);
        var task = Assert.Single(goal.Tasks);
        task.RecordDispatch(new("claude-cli", "older", ".", clock.UtcNow, ClaudeApiHoldIdentity: LegacyIdentity));
        task.RecordDispatch(new("claude-cli", "unrelated", ".", clock.UtcNow.AddSeconds(1), ClaudeApiHoldIdentity: "api-" + new string('f', 64)));
        task.RecordDispatch(new("claude-cli", "latest", ".", clock.UtcNow.AddSeconds(2), ClaudeApiHoldIdentity: LegacyIdentity));
        var untouchedGoal = ProviderHoldDispatchScenarioTests.Record(kernel, clock, "", "", credential: null);
        var untouched = Assert.Single(untouchedGoal.Tasks).LastDispatch;
        var original = task.DispatchHistory.ToArray();
        var migration = CreateMigration(Key);
        var shortIdentity = migration.Fingerprint!.Compute(Key);

        Assert.Equal(goal.Id, Assert.Single(migration.Apply(kernel)));

        Assert.Equal(original.Length, task.DispatchHistory.Count);
        Assert.Equal(original[0] with { ClaudeApiHoldIdentity = shortIdentity }, task.DispatchHistory[0]);
        Assert.Same(original[1], task.DispatchHistory[1]);
        Assert.Equal(original[2] with { ClaudeApiHoldIdentity = shortIdentity }, task.DispatchHistory[2]);
        Assert.Same(task.DispatchHistory[2], task.LastDispatch);
        Assert.Same(untouched, Assert.Single(untouchedGoal.Tasks).LastDispatch);
        Assert.Empty(migration.Apply(kernel));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(" \t", false)]
    [InlineData("wrong-key", false)]
    [InlineData(Key, true)]
    public void Apply_LeavesUnprovenOrAlreadyKeyedIdentityUntouched(string? currentKey, bool alreadyKeyed)
    {
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var migration = CreateMigration(currentKey);
        var identity = alreadyKeyed ? migration.Fingerprint!.Compute(Key) : LegacyIdentity;
        var task = Assert.Single(ProviderHoldDispatchScenarioTests.Record(kernel, clock, "", "", credential: null, apiRoute: identity).Tasks);
        var original = Assert.Single(task.DispatchHistory);

        Assert.Empty(migration.Apply(kernel));

        Assert.Equal(identity, Assert.Single(task.DispatchHistory).ClaudeApiHoldIdentity);
        Assert.Same(original, Assert.Single(task.DispatchHistory));
        Assert.Same(original, task.LastDispatch);
    }

    [Fact]
    public void Apply_RejectsDuplicateStoredTimestamps()
    {
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = ProviderHoldDispatchScenarioTests.Record(kernel, clock, "", "", credential: null, apiRoute: LegacyIdentity);
        var goalSnapshot = kernel.ExportGoalSnapshot(goal.Id);
        var taskSnapshot = Assert.Single(goalSnapshot.Tasks);
        var dispatch = Assert.Single(taskSnapshot.DispatchHistory!);
        var duplicate = dispatch with { ClaudeApiHoldIdentity = "api-" + new string('f', 64) };
        var restored = AgentOrchestratorKernel.FromSnapshot(new(
            [goalSnapshot with { Tasks = [taskSnapshot with { DispatchHistory = [dispatch, duplicate] }] }], []), clock);
        var task = Assert.Single(Assert.Single(restored.Goals).Tasks);
        var original = task.DispatchHistory.ToArray();

        Assert.Empty(CreateMigration(Key).Apply(restored));

        Assert.Equal(2, task.DispatchHistory.Count);
        Assert.Same(original[0], task.DispatchHistory[0]);
        Assert.Equal(LegacyIdentity, task.DispatchHistory[0].ClaudeApiHoldIdentity);
        Assert.Same(original[1], task.DispatchHistory[1]);
        Assert.Equal(duplicate.ClaudeApiHoldIdentity, task.DispatchHistory[1].ClaudeApiHoldIdentity);
    }

    [Fact]
    public void Apply_RechecksAfterKeyAndHistoryChangesAndPreservesClearedPointer()
    {
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = ProviderHoldDispatchScenarioTests.NewGoal(kernel);
        var task = Assert.Single(goal.Tasks);
        var currentKey = "wrong-key";
        var migration = new ConductorApiHoldIdentityMigration
        {
            ReadEnvironment = _ => currentKey,
            Fingerprint = ClaudeApiHoldFingerprint.FromSecret(new byte[32]),
        };
        task.RecordDispatch(new("claude-cli", "older", ".", clock.UtcNow, ClaudeApiHoldIdentity: LegacyIdentity));
        Assert.Empty(migration.Apply(kernel));

        currentKey = Key;
        Assert.Equal(goal.Id, Assert.Single(migration.Apply(kernel)));
        Assert.Empty(migration.Apply(kernel));

        task.RecordDispatch(new("claude-cli", "latest", ".", clock.UtcNow, ClaudeApiHoldIdentity: LegacyIdentity));
        task.ClearLastDispatch();
        Assert.Equal(goal.Id, Assert.Single(migration.Apply(kernel)));
        Assert.All(task.DispatchHistory, dispatch => Assert.Equal(migration.Fingerprint.Compute(Key), dispatch.ClaudeApiHoldIdentity));
        Assert.Null(task.LastDispatch);
    }

    [Fact]
    public async Task Apply_RewrittenDispatchStillMatchesAndProbesTheLegacyHold()
    {
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = ProviderHoldDispatchScenarioTests.Record(kernel, clock, "You've hit your weekly limit", "",
            credential: null, apiRoute: LegacyIdentity);
        var hold = Assert.Single(ProviderUsageHoldView.Read(kernel.Goals, clock.UtcNow)).Hold;
        var migration = CreateMigration(Key);
        var fingerprint = migration.Fingerprint!;
        Assert.Contains(LegacyIdentity, hold.BindingKey, StringComparison.Ordinal);

        Assert.Equal(goal.Id, Assert.Single(migration.Apply(kernel)));
        var dispatch = Assert.Single(goal.Tasks).LastDispatch!;

        Assert.Equal(fingerprint.Compute(Key), dispatch.ClaudeApiHoldIdentity);
        Assert.True(fingerprint.IsCurrentKeyIdentity(dispatch.ClaudeApiHoldIdentity, Key, StringComparison.Ordinal));
        Assert.True(ProviderHoldBinding.Matches(dispatch, hold.BindingKey,
            identity => fingerprint.IsCurrentKeyIdentity(identity, Key, StringComparison.Ordinal)));
        var probe = new ProviderHoldAvailabilityProbe(WorkerProfileCatalog.Default(),
            (_, _) => Task.FromResult(new WorkerProcessRunResult(0, "AVAILABLE", "", false)))
        {
            ReadEnvironment = migration.ReadEnvironment,
            Fingerprint = fingerprint,
        };
        var result = await probe.CheckAsync(hold, dispatch, TestContext.Current.CancellationToken);
        Assert.Equal("available", result.Outcome);
    }

    internal static ConductorApiHoldIdentityMigration CreateMigration(string? key) => new()
    {
        ReadEnvironment = name => name == ClaudeCredentialSource.ApiKeyEnvironmentVariable ? key : null,
        Fingerprint = ClaudeApiHoldFingerprint.FromSecret(new byte[32]),
    };
}
