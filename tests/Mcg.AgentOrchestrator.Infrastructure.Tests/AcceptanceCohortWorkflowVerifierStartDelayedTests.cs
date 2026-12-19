// Parallel-safe: every scenario owns its repository, storage roots and coordinator.
public sealed class AcceptanceCohortWorkflowVerifierStartDelayedTests : AcceptanceCohortWorkflowBackgroundSupport
{
    [Fact]
    public void LandsBothGoalsAfterTimerReleasesDelayedStart()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookCalls = 0;
        var timerFired = 0;
        try
        {
            AssertLongTrainGateLandsBothGoals(beforeVerifierStart: async context =>
            {
                Interlocked.Increment(ref hookCalls);
                await context.FirstTickProgressLines;
                using var timer = TimeProvider.System.CreateTimer(_ =>
                {
                    Interlocked.Exchange(ref timerFired, 1);
                    release.TrySetResult();
                }, null, TimeSpan.FromSeconds(11), Timeout.InfiniteTimeSpan);
                await release.Task;
            });

            Assert.Equal(1, Volatile.Read(ref hookCalls));
            Assert.Equal(1, Volatile.Read(ref timerFired));
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
