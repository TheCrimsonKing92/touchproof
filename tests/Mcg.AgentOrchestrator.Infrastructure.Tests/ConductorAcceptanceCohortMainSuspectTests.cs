using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorAcceptanceCohortMainSuspectTests
{
    [Fact]
    public void DiagnosticList_BoundsTestCountAndRemovesWhitespace()
    {
        var tests = Enumerable.Range(0, 12).Select(index => $"Tests.Shared.Fails({index}, arg)\n").ToArray();
        var formatted = ConductorAcceptanceCohortMainSuspect.FormatTests(tests);
        Assert.Contains("Fails(9,_arg)_", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("Fails(10", formatted, StringComparison.Ordinal);
        Assert.EndsWith(" more=2", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', formatted);
        Assert.Equal("main-suspect", ConductorAcceptanceCohortMainSuspect.FailureToken);
    }
}
