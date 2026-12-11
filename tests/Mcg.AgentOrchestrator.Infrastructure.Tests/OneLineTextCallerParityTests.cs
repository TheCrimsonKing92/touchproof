using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class OneLineTextCallerParityTests
{
    private const string Sample = "a\rb\nc\r\nd\te\u0085f\"g";

    [Fact]
    public void Quoted_events_keep_their_previous_detail()
    {
        const string expected = "a b c  d\te\u0085f'g";
        Assert.Equal(expected, AgentRosterReloader.Sanitize(Sample));
        Assert.Equal(expected, OrphanFixtureReaper.Clean(Sample));
        var result = new TerminalGoalSweepOwnedRootResult(0, 0, 0, 0, [], DeferredReason: Sample);
        Assert.Equal($"SWEEP_OWNED_ROOT_DEFERRED reason=\"{expected}\"", Assert.Single(result.OperatorEvents));
    }

    [Fact]
    public void Diagnostics_keep_their_previous_mapping_and_cap()
    {
        const string expected = "a b c  d e\u0085f\"g";
        Assert.Equal(expected, ConductorDiagnosticText.BoundSingleLine(Sample));
        var fill = new string('x', 512 - expected.Length);
        Assert.Equal(expected + fill, ConductorDiagnosticText.BoundSingleLine(Sample + fill + "extra"));
    }

    [Fact]
    public void Self_check_text_keeps_the_previous_mapping()
    {
        Assert.Equal("a b c  d\te\u0085f\"g", DeveloperCriteriaSelfCheck.OneLine(Sample));
    }
}
