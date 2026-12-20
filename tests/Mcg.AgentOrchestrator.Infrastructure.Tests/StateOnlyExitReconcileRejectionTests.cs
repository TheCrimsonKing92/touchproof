using System.Text.Json;
using static ExitReconcileBuildControlSupport;

// Parallel-safe: each row owns its worktree, canonical state, journals and logs.
public sealed class StateOnlyExitReconcileRejectionTests
{
    [Theory]
    [InlineData("scope", "scope-invalid")]
    [InlineData("coverage", "history-invalid")]
    [InlineData("invalid-apparatus", "history-invalid")]
    [InlineData("prior-dispatch", "history-invalid")]
    [InlineData("other-dispatch", "history-invalid")]
    [InlineData("worktree", "history-invalid")]
    public void TerminalSweep_CorruptHistory_RejectsWithoutConsumption(string control, string diagnostic)
        => RunControl(control, diagnostic);

    internal static RejectionOutcome RunControl(string control, string diagnostic)
    {
        using var state = new StateOnlyExitReconcileFixture();
        var fixture = state.Inner;
        var invocation = state.Seed();
        ApplyAndSweepControl(fixture, invocation, control, diagnostic);

        fixture.Save();
        fixture.Reload();
        state.AssertOnlyReservedProcessIdentities();
        var afterFirstSweep = JsonSerializer.Serialize(fixture.Task.ToSnapshot());
        Assert.Equal(0, fixture.TerminalSweep(runner: fixture.ControlledCompletionRunner()));
        Assert.Equal(afterFirstSweep, JsonSerializer.Serialize(fixture.Task.ToSnapshot()));
        fixture.Reload();
        Assert.Equal(afterFirstSweep, JsonSerializer.Serialize(fixture.Task.ToSnapshot()));

        var outcome = CaptureRejection(fixture);
        Assert.Equal("worker-build-authority-rejected", outcome.FailureReason);
        Assert.Equal(0, outcome.CompletionLaunches);
        return outcome;
    }
}
