using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static ConductorDriverSharedHelpers;

internal static class ActionableRedFailureTrx
{
    internal static void WriteFailureTrx(string path, string testName) =>
        File.WriteAllText(path, $"""
            <TestRun><Results><UnitTestResult testName="{testName}" outcome="Failed">
            <Output><ErrorInfo><Message>fatal: synthetic too big</Message>
            <StackTrace>at Synthetic.First()
            at Synthetic.Second()</StackTrace></ErrorInfo></Output>
            </UnitTestResult></Results></TestRun>
            """);
}
