namespace Mcg.AgentOrchestrator.Core;

public static class GoalEventFilePaths
{
    public const string DirectoryName = "goal-events";

    public static string EventsDirectory(string orchestratorDirectory) =>
        Path.Combine(orchestratorDirectory, DirectoryName);

    public static string GoalFile(string eventsDirectory, string goalId) =>
        Path.Combine(eventsDirectory, FileName(goalId));

    public static string RelativeGoalFile(string goalId) =>
        $"{DirectoryName}/{FileName(goalId)}";

    private static string FileName(string goalId) => $"{goalId}.jsonl";
}
