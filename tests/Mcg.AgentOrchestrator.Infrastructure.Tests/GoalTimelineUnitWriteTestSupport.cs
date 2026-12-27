using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class GoalTimelineUnitWriteTestSupport
{
    internal static GoalLifecycleEventWriter Writer(GoalTaskHistoryTestFixture fixture) =>
        new(Path.Combine(Path.GetDirectoryName(fixture.DatabasePath)!, "goal-events"));

    internal static StateLogLine[] Read(GoalLifecycleEventWriter writer, GoalId id) =>
        File.ReadLines(writer.EventFilePath(id)).Select(StateLogDivergenceComparer.ParseLine).OfType<StateLogLine>().ToArray();
}
