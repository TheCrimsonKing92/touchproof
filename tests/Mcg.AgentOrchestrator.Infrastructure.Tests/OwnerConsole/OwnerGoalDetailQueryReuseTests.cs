using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its refs, state and event gates.
public sealed class OwnerGoalDetailQueryReuseTests : IDisposable, IOrchestratorStateQueries
{
    private readonly string _root = Directory.CreateTempSubdirectory("summary-").FullName;
    private readonly OwnerGoalDetailQuery _query;
    private string _version = "2026-01-01T00:00:00Z";
    private int _loads;
    private bool _metadataFailure;
    private bool _loadFailure;
    private Action? _duringRead;
    private Task? _wait;
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public OwnerGoalDetailQueryReuseTests()
    {
        var git = Path.Combine(_root, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        File.WriteAllText(Path.Combine(git, "config"), "[core]\nrepositoryformatversion = 0\nbare = false\n");
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        Write("main", 'a');
        foreach (var id in Ids) Write(GoalWorktrees.BranchName(new GoalId(id)), 'b');
        _query = new(this, new Tail(), repositoryDirectory: _root, integrationBranch: "main");
    }

    // Worktree branch names use the first eight characters of each goal id.
    private static readonly string[] Ids = Enumerable.Range(1, 5).Select(i => i.ToString("x8") + new string('0', 24)).ToArray();
    private string RefPath(string branch) => Path.Combine(_root, ".git", "refs", "heads", branch);
    private void Write(string branch, char value)
    {
        var path = RefPath(branch);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string(value, 40) + "\n");
    }

    private Task<OwnerGoalChangeSummary?> Load(int index = 0) => _query.LoadSummaryAsync(Ids[index], Token);

    [Fact]
    public async Task ChangedGoalSummaryUsesSummaryScopedReadNotFullLoad()
    {
        var path = Path.Combine(_root, "state.db");
        StateDbMigrations.EnsureUpToDate(path);
        var id = new GoalId(Ids[0]);
        var kernel = new AgentOrchestratorKernel();
        kernel.CreateGoal(id, "Selection");
        await new SqliteOrchestratorStateRepository(path).SaveAsync(kernel, Token);
        var reads = new List<GoalSnapshotReadObservation>();
        var state = SqliteOrchestratorStateRepository.OpenReadOnly(path, reads.Add);
        var query = new OwnerGoalDetailQuery(state, new Tail(), repositoryDirectory: _root, integrationBranch: "main");

        var first = await query.LoadSummaryAsync(id.Value, Token);
        Assert.Equal(id.Value, first?.GoalId);
        Assert.Same(first, await query.LoadSummaryAsync(id.Value, Token));
        Write(GoalWorktrees.BranchName(id), 'c');
        Assert.Equal(id.Value, (await query.LoadSummaryAsync(id.Value, Token))?.GoalId);

        Assert.Equal(new[] { id.Value, id.Value }, reads
            .Where(read => read.Operation == "summary-task-history-hydrate").Select(read => read.GoalId));
        Assert.DoesNotContain(reads, read => read.Operation is "task-history-hydrate" or "engineering-practices");
    }

    [Fact]
    public async Task AllThreeIdentityMembersInvalidateExactlyOnce()
    {
        for (var i = 0; i < 20; i++) Assert.Equal(Ids[0], (await Load())?.GoalId);
        Assert.Equal(1, _loads);
        _version = "2026-01-02T00:00:00Z";
        await Load();
        await Load();
        Assert.Equal(2, _loads);
        Write(GoalWorktrees.BranchName(new GoalId(Ids[0])), 'c');
        await Load();
        await Load();
        Assert.Equal(3, _loads);
        Write("main", 'd');
        await Load();
        await Load();
        Assert.Equal(4, _loads);
        Assert.Equal(Ids[1], (await Load(1))?.GoalId);
        Assert.Equal(Ids[0], (await Load())?.GoalId);
        Assert.Equal(5, _loads);
    }

    [Fact]
    public async Task FifthGoalEvictsLeastRecentlyUsedIncludingHitRecency()
    {
        Assert.Equal(4, OwnerGoalDetailQuery.SummaryMemoCapacity);
        for (var i = 0; i < 4; i++) await Load(i);
        await Load();
        await Load(4);
        await Load();
        Assert.Equal(5, _loads);
        await Load(1);
        Assert.Equal(6, _loads);
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("goal")]
    [InlineData("main")]
    public async Task UnreadableIdentityCannotReuseEvenAfterSuccessfulRead(string failure)
    {
        await Load();
        if (failure == "metadata") _metadataFailure = true;
        else File.Delete(RefPath(failure == "goal" ? GoalWorktrees.BranchName(new GoalId(Ids[0])) : "main"));
        _loadFailure = true;
        await Assert.ThrowsAsync<IOException>(() => Load());
        _loadFailure = false;
        Assert.NotNull(await Load());
        Assert.NotNull(await Load());
        Assert.Equal(4, _loads);
    }

    [Fact]
    public async Task FailedPromotionReadRetriesThenReusesRecoveredSummaryWithUnchangedIdentity()
    {
        var summary = new OwnerGoalChangeSummaryQuery(promotion: (_, _) => _loads == 1
            ? throw new IOException("temporary failure")
            : Task.FromResult<GoalPromotionFact?>(null));
        var query = new OwnerGoalDetailQuery(this, new Tail(), summary: summary,
            repositoryDirectory: _root, integrationBranch: "main");

        var degraded = await query.LoadSummaryAsync(Ids[0], Token);
        Assert.Equal("landing unavailable — IOException", degraded!.Landing);
        var recovered = await query.LoadSummaryAsync(Ids[0], Token);
        Assert.Equal("landing not recorded", recovered!.Landing);
        Assert.Same(recovered, await query.LoadSummaryAsync(Ids[0], Token));
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task ChangedDuringReadIsStaleAndRetried()
    {
        _duringRead = () => _version = "2026-01-03T00:00:00Z";
        var stale = await Load();
        Assert.Contains("stale", stale!.Changed.State, StringComparison.Ordinal);
        _duringRead = null;
        var fresh = await Load();
        Assert.DoesNotContain("stale", fresh!.Changed.State, StringComparison.Ordinal);
        Assert.Same(fresh, await Load());
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task OverlapRechecksAfterWaitAndCancellationIsLocal()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _wait = release.Task;
        var first = Load();
        await _entered.Task.WaitAsync(Token);
        var second = Load();
        using var cancel = new CancellationTokenSource();
        var waiter = _query.LoadSummaryAsync(Ids[0], cancel.Token);
        cancel.Cancel();
        try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter); }
        finally { release.SetResult(); }
        Assert.Same(await first, await second);
        Assert.Equal(1, _loads);
    }

    Task<IReadOnlyList<GoalSummary>> IOrchestratorStateQueries.ListGoalMetadataAsync(CancellationToken cancellationToken)
    {
        if (_metadataFailure) throw new IOException("metadata unavailable");
        return Task.FromResult<IReadOnlyList<GoalSummary>>(Ids.Select(id => new GoalSummary(id, "Active", id, _version)).ToArray());
    }

    async Task<AgentOrchestratorKernel> IOrchestratorStateQueries.LoadGoalsAsync(
        IReadOnlyCollection<GoalId> ids, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _loads);
        _entered.TrySetResult();
        if (_wait is not null) await _wait.WaitAsync(cancellationToken);
        if (_loadFailure) throw new IOException("load failed");
        _duringRead?.Invoke();
        var kernel = new AgentOrchestratorKernel();
        kernel.CreateGoal(Assert.Single(ids), "Selection");
        return kernel;
    }

    private sealed class Tail : IGoalEventTail
    {
        public IReadOnlyList<string> ReadLast(string goalId, int count) => [];
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
