using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PreTesterDerivedTimeoutTests
{
    [Theory]
    [InlineData(897.7, 23)]
    [InlineData(null, 10)]
    [InlineData(300d, 10)]
    [InlineData(400d, 10)]
    public void SelectionDeadlineUsesPlannerTimeout(double? maximumSeconds, int expectedMinutes)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            const string project = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
            var path = Path.Combine(root, project);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "FamilyTests.cs"), "public class FamilyTests { }");
            if (maximumSeconds is double seconds)
            {
                Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(root, "loaded",
                    [new("loaded", "Balanced 1", "FamilyTests", seconds)], 20, true, true));
            }

            var settings = new AcceptanceGateEngineSettings
            {
                MtpInvocations = [new() { Project = project, ExecutablePathTemplate = "bin/{projectName}{executableExtension}" }]
            };
            var goal = new AgentOrchestratorKernel().CreateGoal("Focused evidence",
                [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
            var selected = new DeveloperDeferredTestSelection([new("Infrastructure.Tests", "FullyQualifiedName~FamilyTests")], []);
            var guards = PreTesterGuardSelections.Create(new(), root, [], "candidate");
            var entry = PreTesterSelectionMemo.Entry.Create(new(goal.Id, TaskId.New(), "candidate", null, "input"),
                guards, selected, selected, new([], []), null, null, null);

            Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(entry.Request, settings, root,
                out var checks, out _, out var rejection), rejection.Detail);
            var planned = Assert.Single(checks);
            Assert.Equal(expectedMinutes, planned.TimeoutMinutes);

            var deadline = PreTesterSerialEvidenceLaunch.ReadSelectionDeadline(goal, root, settings, entry);
            Assert.Equal(expectedMinutes * 60d, deadline.CheckTimeoutSeconds);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
