using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTerminalAttentionClosureTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    public async Task TerminalSaveResolvesAllOpenItemTypesWithoutAnAnswer(GoalStatus terminalStatus)
    {
        var dbPath = Path.Combine(_directory, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        var repository = new SqliteOrchestratorStateRepository(dbPath);
        var store = CollaborationItemStore.ForDirectory(_directory);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Finishing goal", [task]);
        var active = kernel.CreateGoal("Still active", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.ActivateGoal(active.Id, AgentCatalog.Default().Agents);
        await repository.SaveAsync(kernel);

        foreach (var type in new[] { CollaborationItemType.Decision, CollaborationItemType.Notice,
                     CollaborationItemType.Clarification, CollaborationItemType.Verify })
            await store.RaiseAsync(type, goal.Id.Value, "Open", "Details", $"open-{type}");
        Assert.True(await store.TryMarkDeliveredAsync("open-Notice"));
        await store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value, "Answered", "Details", "answered");
        Assert.True(await store.TryResolveAsync("answered", "keep this human answer"));
        await store.RaiseAsync(CollaborationItemType.Decision, active.Id.Value, "Other goal", "Details");

        if (terminalStatus == GoalStatus.Completed)
        {
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Implementation done.");
            kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("verify", _directory, 0, "passed", "", DateTimeOffset.UnixEpoch));
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Acceptance verification started."));
            kernel.CompleteGoal(goal.Id, "Landed.");
            await repository.SaveAsync(kernel);
        }
        else
        {
            await repository.TransactAsync((stored, _) =>
            {
                stored.CancelGoal(goal.Id, "Cancelled by operator.");
                return Task.FromResult((true, true));
            });
        }

        var items = await store.ListAsync(goal.Id.Value);
        var closed = items.Where(item => item.CorrelationKey != "answered").ToArray();
        Assert.Equal(4, closed.Length);
        Assert.All(closed, item =>
        {
            Assert.Equal(CollaborationItemStatus.Resolved, item.Status);
            Assert.Contains(terminalStatus.ToString(), item.Resolution);
            Assert.Empty(item.AnswerHistory!);
        });
        Assert.Equal("keep this human answer", Assert.Single(items, item => item.CorrelationKey == "answered").Resolution);
        Assert.Equal(CollaborationItemStatus.Raised, Assert.Single(await store.ListAsync(active.Id.Value)).Status);

        var raisedLate = await store.RaiseAsync(CollaborationItemType.Verify, goal.Id.Value, "Late", "Details");
        Assert.Equal(CollaborationItemStatus.Resolved, raisedLate.Status);
        Assert.Contains(terminalStatus.ToString(), raisedLate.Resolution);
    }

    [Fact]
    public async Task GoalStateCommitResolvesItemRaisedWhileStateWriteIsUncommitted()
    {
        var beforeCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationToken = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_directory, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        var repository = new SqliteOrchestratorStateRepository(dbPath)
        {
            BeforeGoalStateOutboxCommit = () =>
            {
                beforeCommit.SetResult();
                allowCommit.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
            }
        };
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Finishing goal");
        await repository.SaveAsync(kernel, cancellationToken);
        var store = CollaborationItemStore.ForDirectory(_directory);

        var transaction = Task.Run(() => repository.TransactGoalStateWithOutboxAsync(
            "terminal-attention-test", goal.Id, (state, _) =>
            {
                var cancelled = state! with { Goal = state.Goal with { Status = GoalStatus.Cancelled } };
                return Task.FromResult<(bool, GoalStateSnapshot?, bool, IReadOnlyList<OrchestratorStateOutboxMessage>)>(
                    (true, cancelled, true, []));
            }, cancellationToken), cancellationToken);
        try
        {
            try
            {
                await beforeCommit.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException("The goal-state transaction did not signal BeforeGoalStateOutboxCommit.", ex);
            }
            var item = await store.RaiseAsync(CollaborationItemType.Notice, goal.Id.Value, "Racing", "Details",
                cancellationToken: cancellationToken);
            Assert.Equal(CollaborationItemStatus.Raised, item.Status);
        }
        finally
        {
            allowCommit.TrySetResult();
            await transaction;
        }

        var resolved = Assert.Single(await store.ListAsync(goal.Id.Value, cancellationToken));
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Contains(nameof(GoalStatus.Cancelled), resolved.Resolution);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
