using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GateObligationSelectorPreAdmissionTests;
using Admission = Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop.SoloAcceptanceAdmission;
using AdmissionKind = Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop.SoloAcceptanceAdmissionKind;
using SoloInventoryPass = Mcg.AgentOrchestrator.App.Orchestration.GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass;

// Parallel-safe: each test owns its kernel, inventory cache and progress sink.
public sealed class GateObligationSelectorSoloAdmissionRoutingTests
{
    [Theory]
    [InlineData("Unmatched", false)]
    [InlineData("Ambiguous", false)]
    [InlineData("Unmatched", true)]
    [InlineData("Ambiguous", true)]
    public void UnresolvedSelectors_HoldAndRouteToExpectedDeveloper(string kind, bool hasCompletedDevelopers)
    {
        var (kernel, goal) = CreateGoal(["PlannedTests", "LaterTests"],
            AgentRole.Developer, AgentRole.Developer, AgentRole.Developer);
        var targetId = goal.Tasks[hasCompletedDevelopers ? 1 : 2].Id;
        if (hasCompletedDevelopers)
        {
            var snapshot = kernel.ExportSnapshot();
            var goalSnapshot = Assert.Single(snapshot.Goals);
            kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [goalSnapshot with
                {
                    Tasks =
                    [
                        goalSnapshot.Tasks[0] with { Status = WorkTaskStatus.Completed },
                        goalSnapshot.Tasks[1] with { Status = WorkTaskStatus.Completed },
                        goalSnapshot.Tasks[2]
                    ]
                }]
            });
            goal = kernel.GetGoal(goal.Id);
        }

        var lines = new List<string>();
        var pass = new SoloInventoryPass(new(), lines.Add);
        var inventory = kind == "Ambiguous"
            ? Inventory("Fixture.PlannedTestsOne", "Fixture.PlannedTestsTwo")
            : Inventory("Fixture.OtherTests");

        var result = Evaluate(kernel, goal, pass, () => inventory);

        Assert.Equal(AdmissionKind.UnresolvedObligationSelector, result.Kind);
        Assert.Contains("selector-not-found: PlannedTests", result.Reason);
        var obligation = Assert.Single(goal.GateTestObligations);
        var feedback = Assert.Single(goal.Tasks, task => task.Id == targetId).CriterionRetryFeedback;
        var prefix = $"GATE_OBLIGATION_SELECTOR_UNRESOLVED obligation={obligation.Id}";
        Assert.Collection(feedback,
            line => Assert.StartsWith($"{prefix} selector=PlannedTests candidate={Candidate} kind={kind}. ", line),
            line => Assert.StartsWith($"{prefix} selector=LaterTests candidate={Candidate} kind=Unmatched. ", line));
        Assert.All(goal.Tasks.Where(task => task.Id != targetId), task => Assert.Empty(task.CriterionRetryFeedback));
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line =>
        {
            Assert.StartsWith("GATE_TEST_OBLIGATION_PRE_ADMISSION_ROUTED ", line);
            Assert.Contains($" task={targetId.Value} ", line);
        });
    }

    [Fact]
    public void RepeatedAdmission_AddsNoFurtherFeedback()
    {
        var (kernel, goal) = CreateGoal(["PlannedTests"], AgentRole.Developer);
        var lines = new List<string>();
        var pass = new SoloInventoryPass(new(), lines.Add);
        var inventory = Inventory("Fixture.OtherTests");
        var developer = Assert.Single(goal.Tasks);

        Assert.Equal(AdmissionKind.UnresolvedObligationSelector, Evaluate(kernel, goal, pass, () => inventory).Kind);
        var first = Assert.Single(developer.CriterionRetryFeedback);

        Assert.Equal(AdmissionKind.UnresolvedObligationSelector, Evaluate(kernel, goal, pass, () => inventory).Kind);
        Assert.Equal(first, Assert.Single(developer.CriterionRetryFeedback));
        Assert.Equal(1, developer.CriterionRetryCount);
        Assert.StartsWith("GATE_TEST_OBLIGATION_PRE_ADMISSION_ROUTED ", Assert.Single(lines));
    }

    [Fact]
    public void GoalWithoutDeveloperTask_HoldsAndSkipsRouting()
    {
        var (kernel, goal) = CreateGoal(["PlannedTests"], AgentRole.Tester);
        var lines = new List<string>();
        var pass = new SoloInventoryPass(new(), lines.Add);

        var result = Evaluate(kernel, goal, pass, () => Inventory("Fixture.OtherTests"));

        Assert.Equal(AdmissionKind.UnresolvedObligationSelector, result.Kind);
        Assert.All(goal.Tasks, task => Assert.Empty(task.CriterionRetryFeedback));
        var obligation = Assert.Single(goal.GateTestObligations);
        Assert.Equal($"GATE_TEST_OBLIGATION_PRE_ADMISSION_ROUTE_SKIPPED goal={goal.Id.Value} " +
            $"obligation={obligation.Id} selector=PlannedTests candidate={Candidate} reason=no-developer-task",
            Assert.Single(lines));
    }

    [Theory]
    [InlineData("throw", "InvalidDataException: inventory read failed")]
    [InlineData("null", "inventory reader returned no inventory")]
    [InlineData("empty", "declared inventory is empty")]
    public void UnavailableInventory_AdmitsWithOneWarningAndNoFeedback(string failure, string expectedCause)
    {
        var (kernel, goal) = CreateGoal(["PlannedTests", "LaterTests"], AgentRole.Developer, AgentRole.Developer);
        var lines = new List<string>();
        var pass = new SoloInventoryPass(new(), lines.Add);

        var result = Evaluate(kernel, goal, pass, () => failure switch
        {
            "throw" => throw new InvalidDataException("inventory read failed"),
            "null" => null,
            "empty" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        });

        Assert.Equal(AdmissionKind.Admissible, result.Kind);
        Assert.Equal($"GATE_OBLIGATION_SELECTOR_PRE_ADMISSION_WARNING goal={goal.Id.Value[..8]} " +
            $"candidate={Candidate} result=admitted cause={expectedCause}", Assert.Single(lines));
        Assert.All(goal.Tasks, task => Assert.Empty(task.CriterionRetryFeedback));
    }

    [Fact]
    public void ResolvedSelector_AdmitsWithoutFeedback()
    {
        var (kernel, goal) = CreateGoal(["PlannedTests"], AgentRole.Developer);
        var lines = new List<string>();
        var pass = new SoloInventoryPass(new(), lines.Add);

        var result = Evaluate(kernel, goal, pass, () => Inventory("Fixture.PlannedTests"));

        Assert.Equal(AdmissionKind.Admissible, result.Kind);
        Assert.Empty(lines);
        Assert.All(goal.Tasks, task => Assert.Empty(task.CriterionRetryFeedback));
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal) CreateGoal(string[] selectors, params AgentRole[] roles)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Verify the planned tests",
            roles.Select(role => new TaskSpec(TaskId.New(), $"Run {role} work", role)).ToArray());
        kernel.RecordGoalRefinement(goal.Id,
            new RefinedSpec(goal.Objective, ["Worker checks output"], VerificationClass.TestVerifiable, [], []));
        kernel = GateTestObligationIntakeTests.Seed(kernel, goal, selectors);
        return (kernel, kernel.GetGoal(goal.Id));
    }

    private static Admission Evaluate(AgentOrchestratorKernel kernel, Goal goal, SoloInventoryPass pass,
        Func<IReadOnlyList<AcceptanceTestClassDescriptor>?> scan) =>
        GateObligationSelectorPreAdmissionClassifier.CheckSoloWithStore(kernel, goal, null, Candidate, null, pass,
            () => (Candidate, null), scan,
            new(AdmissionKind.Admissible, ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Fixture.cs"])));
}
