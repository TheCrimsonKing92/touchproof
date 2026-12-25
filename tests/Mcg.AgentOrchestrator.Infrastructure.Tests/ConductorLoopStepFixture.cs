using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class ConductorLoopStepFixture
{
    internal static ConductorDriver FixtureDriver() => ConductorBatchLoopTestsShared.MakeDriver();

    internal static BatchTickSummary OneTick(ConductorBatchLoop loop, AgentOrchestratorKernel kernel, ConductorDriver driver)
    {
        BatchTickSummary? captured = null;
        loop.Run(kernel, driver, ConductorAutonomyPolicy.Conservative, ConductorBatchLoopTestsShared.NoStopPath(), maxIterations: 1, onTick: tick => captured = tick);
        return Assert.IsType<BatchTickSummary>(captured);
    }

    internal static string Phase(BatchTickSummary tick, string phase) => Regex.Replace(
        Assert.Single(tick.ProgressLines!, line => line.StartsWith($"PHASE_TIMING tick={tick.Tick} phase={phase} ", StringComparison.Ordinal)), @" ts=\S+$", "");
}
