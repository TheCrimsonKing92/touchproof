using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class OperatorLessonRetirementSupport
{
    internal static void Add(OperatorLessonHarness fixture, string id, string? untilGoal) =>
        Assert.True(fixture.LessonStore.TryAppendLesson(new OperatorLesson(id, "When fixture fails",
            "Inspect proof", ["steward"], [], "tester", OperatorActorKind.Human, "cli",
            fixture.Now, null, null, null, null, null, untilGoal), "record-" + id));
}
