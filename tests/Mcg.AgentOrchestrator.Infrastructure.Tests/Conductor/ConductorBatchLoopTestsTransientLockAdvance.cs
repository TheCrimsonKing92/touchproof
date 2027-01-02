using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class ConductorBatchLoopTestsTransientLockAdvance(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Xunit.Fact]
    public void AdvanceTransientLockOnceRetriesAndAdvancesWithoutFaultIsolation()
    {
        var run = RunAdvance(attempt => attempt == 1 ? ThrowLocked(5) : true);

        Assert.Equal(2, run.Attempts);
        Assert.Single(run.Delays);
        Assert.Equal(1, run.Summary.Advanced);
        Assert.Equal(0, run.Summary.Held);
        Assert.Equal(0, run.Summary.Escalated);
        Assert.Empty(run.Reaped);
        Assert.DoesNotContain(run.Decisions, message => message.Contains("fault isolating goal", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Decisions, message => message.Contains("ADVANCE_TRANSIENT_LOCK_HELD", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void AdvanceTransientLockOnEveryAttemptHoldsGoalWithoutReapOrSetAside()
    {
        var run = RunAdvance(_ => ThrowLocked(6));

        Assert.Equal(3, run.Attempts);
        Assert.Collection(run.Delays,
            first => Assert.Equal(TimeSpan.FromMilliseconds(56.25), first),
            second => Assert.Equal(TimeSpan.FromMilliseconds(112.5), second));
        Assert.Equal(1, run.Summary.Held);
        Assert.Equal(0, run.Summary.Escalated);
        Assert.Empty(run.Reaped);
        Assert.DoesNotContain(run.Decisions, message => message.Contains("fault isolating goal", StringComparison.Ordinal));
        var decision = Assert.Single(run.Decisions, message => message.Contains("ADVANCE_TRANSIENT_LOCK_HELD", StringComparison.Ordinal));
        Assert.Contains("sqliteCode=6", decision);
        Assert.Contains("attempts=3/3", decision);
        Assert.Contains("callSite=ConductorBatchLoopTestsTransientLockAdvance.ThrowLocked", decision);
        Assert.Contains("ADVANCE_TRANSIENT_LOCK_HELD", run.Output);
    }

    [Xunit.Fact]
    public void HeldGoalCanAdvanceOnTheVeryNextTick()
    {
        var run = RunAdvance(attempt => attempt <= 3 ? ThrowLocked(6) : true, ticks: 2);

        Assert.Equal(4, run.Attempts);
        Assert.Equal(1, run.Summary.Held);
        Assert.Equal(1, run.Summary.Advanced);
        Assert.Empty(run.Reaped);
    }

    [Xunit.Fact]
    public void AdvanceNonTransientFaultStillFaultIsolatesReapsAndEscalates()
    {
        var run = RunAdvance(_ => throw new InvalidOperationException("generic advance fault"));

        Assert.Equal(1, run.Attempts);
        Assert.Empty(run.Delays);
        Assert.Equal(1, run.Summary.Escalated);
        Assert.Equal(run.GoalId, Assert.Single(run.Reaped));
        Assert.Single(run.Decisions, message => message.Contains("fault isolating goal", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Decisions, message => message.Contains("ADVANCE_TRANSIENT_LOCK_HELD", StringComparison.Ordinal));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThrowLocked(int code) => throw new SqliteException("database is locked", code);

    private sealed record AdvanceRun(BatchLoopSummary Summary, GoalId GoalId, int Attempts,
        List<TimeSpan> Delays, List<GoalId> Reaped, string[] Decisions, string Output);

    private static AdvanceRun RunAdvance(Func<int, bool> accept, int ticks = 1)
    {
        var (kernel, goal) = SimpleGoal("advance under contention");
        PassVerification(kernel, goal, goal.Tasks.Single());
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var reaped = new List<GoalId>();
        var driver = MakeDriver(
            runAcceptance: _ => accept(++attempts),
            isVerificationGateSatisfied: _ => true);
        var loop = new ConductorBatchLoop(
            reapGoalRunningDispatches: (_, reapedGoal) => reaped.Add(reapedGoal.Id),
            // Normal loop shutdown detaches eligible goals and defaults to the reap callback.
            detachGoalRunningDispatches: (_, _) => { },
            writeJitter: () => 0.5,
            advanceLockRetryDelay: delays.Add);
        BatchLoopSummary? summary = null;
        var output = AsyncLocalConsoleRouter.Capture(() => summary = loop.Run(
            kernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(),
            maxIterations: ticks, watchInterval: TimeSpan.FromMilliseconds(1), sleepFunc: _ => false));
        var decisions = kernel.GetGoal(goal.Id).Timeline
            .Where(item => item.Kind == ProgressKind.GoalPolicyDecision)
            .Select(item => item.Message).ToArray();
        return new AdvanceRun(summary!, goal.Id, attempts, delays, reaped, decisions, output);
    }
}
