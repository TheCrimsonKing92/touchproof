using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its temporary workspace or in-memory dispatch history.
public sealed class ReducedPackageReceiptRoleTests
{
    [Theory]
    [InlineData(AgentRole.Tester, false, ContextDeliveryMode.MandatoryFile)]
    [InlineData(AgentRole.Developer, true, ContextDeliveryMode.OnDemandFile)]
    public void DispatchWithSwitchOn_RecordsReductionForDeveloperOnly(
        AgentRole role, bool expectedReduced, ContextDeliveryMode expectedTimelineMode)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Work on the scoped change.", role);
            var goal = kernel.CreateGoal("Preserve complete context.", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var contextDirectory = Path.Combine(root, ".orchestrator-context", goal.Id.Value);
            Directory.CreateDirectory(contextDirectory);
            File.WriteAllText(Path.Combine(contextDirectory, "artifact-registry.json"), """{"artifacts":[]}""");

            var brief = TypedBriefSourceFixture.Create(goal, task, "Work on the scoped change.");
            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, contextDirectory, brief, reducedDeveloperPackage: true);
            var receipt = WorkerProfileDispatcher.CreateDispatchReceipt(
                package, WorkerContextPackageBuilder.Render(package), task.RequiredRole, reducedDeveloperPackage: true);
            ContextUsageTestFixture.Add(kernel, goal, task, ContextUsageTestFixture.Start, "gpt-5", receipt);

            var recorded = Assert.IsType<WorkerContextPackageReceipt>(task.LastDispatch?.ContextPackageReceipt);
            Assert.Equal(expectedReduced, recorded.ReducedDeveloperPackage);
            var timeline = Assert.Single(recorded.Sections, section => section.LogicalIdentity == "goal/timeline.json");
            Assert.Equal(expectedTimelineMode, timeline.DeliveryMode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UsageWithHistoricalTesterFlag_GroupsItWithFullPackagesInTextAndJson()
    {
        const string model = "gpt-5";
        var kernel = new AgentOrchestratorKernel();
        var tester = new TaskSpec(TaskId.New(), "Test", AgentRole.Tester);
        var developer = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Compare context packages", [tester, developer]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var start = ContextUsageTestFixture.Start;
        var reduced = ContextUsageTestFixture.Receipt(10_000, 0, 100, 5000) with { ReducedDeveloperPackage = true };
        ContextUsageTestFixture.Add(kernel, goal, tester, start, model, reduced);
        ContextUsageTestFixture.Add(kernel, goal, tester, start.AddMinutes(1), model,
            ContextUsageTestFixture.Receipt(30_000, 0, 100, 5000));
        ContextUsageTestFixture.Add(kernel, goal, developer, start.AddMinutes(2), model, reduced);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliContextUsageCommand.Run(["context-usage"], () => [goal], output, error));
        var report = output.ToString();
        Assert.Contains($"Tester | {model} | dispatches=2 reported-input=2 package=full |", report);
        Assert.Contains($"Developer | {model} | dispatches=1 reported-input=1 package=reduced |", report);
        Assert.DoesNotContain($"Tester | {model} | dispatches=1 reported-input=1 package=reduced |", report);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliContextUsageCommand.Run(["context-usage", "--json"], () => [goal], output, error));
        Assert.Empty(error.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var rows = document.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        var testerRow = Assert.Single(rows, row => row.GetProperty("role").GetString() == "Tester");
        Assert.Equal("full", testerRow.GetProperty("package").GetString());
        Assert.Equal(2, testerRow.GetProperty("dispatchCount").GetInt32());
        Assert.Equal(20_000d, testerRow.GetProperty("input").GetProperty("median").GetDouble());
        var developerRow = Assert.Single(rows, row => row.GetProperty("role").GetString() == "Developer");
        Assert.Equal("reduced", developerRow.GetProperty("package").GetString());
        Assert.Equal(1, developerRow.GetProperty("dispatchCount").GetInt32());
    }
}
