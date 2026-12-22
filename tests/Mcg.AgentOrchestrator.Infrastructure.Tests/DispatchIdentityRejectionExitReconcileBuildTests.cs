using static ExitReconcileBuildControlSupport;

// Parallel-safe: all negative stimuli affect only fixture-owned files and canonical state.
public sealed class DispatchIdentityRejectionExitReconcileBuildTests
{
    [Theory]
    [InlineData("coverage", "history-invalid")]
    public async Task TerminalSweep_CoverageControl_NativeMatchesStateOnly(string control, string diagnostic)
    {
        using var fixture = new ExitReconcileBuildFixture();
        var invocation = await fixture.CompleteNativeDispatch();
        ApplyAndSweepControl(fixture, invocation, control, diagnostic);
        var native = CaptureRejection(fixture);

        var stateOnly = StateOnlyExitReconcileRejectionTests.RunControl(control, diagnostic);

        Assert.Equal(native, stateOnly);
    }
}
