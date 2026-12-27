using static PreTesterDeferredEvidenceExitScenario;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class ConductorDriverTestsPreTesterDeferredEvidenceExitNotes
{

    [Theory]
    [InlineData("deferred naming DeferredAlphaTests")]
    [InlineData("deferred — DeferredAlphaTests")]
    public void NewlyParsedDeclarationStartsFocusedRunBeforeTester(string testsField)
    {
        using var scenario = new PreTesterDeferredEvidenceExitScenario(testsField, "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "DeferredAlphaTests");
        var order = new List<string>();
        var requests = new List<string>();
        var driver = scenario.Driver(request =>
        {
            order.Add("focused");
            requests.Add(request);
            return RetainedFindingEvidenceResults.RetainedEvidenceWithExecutedClasses(
                scenario.Root, request, CandidateSha);
        }, role => order.Add(role.ToString()));

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(["focused", "Tester"], order);
        Assert.Contains("DeferredAlphaTests", Assert.Single(requests), StringComparison.Ordinal);
        Assert.Empty(scenario.ExitNotes());
    }

    [Fact]
    public void PriorCompletedOutcomeRecordsOneNoteAndDoesNotRun()
    {
        using var scenario = new PreTesterDeferredEvidenceExitScenario("deferred naming DeferredAlphaTests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests", "DeferredAlphaTests");
        scenario.Kernel.RecordFindingEvidenceRun(scenario.Goal.Id, scenario.Tester.Id,
            PreTesterEvidenceIndexLines.FormatMarker(new PreTesterEvidenceEntry(
                "green", CandidateSha, "prior-receipt",
                ["Mcg.AgentOrchestrator.Infrastructure.Tests:DeferredAlphaTests"], [], null, [])));

        scenario.AssertSkipped("exit=prior-outcome-not-started prior=green " +
                               "parsed=DeferredAlphaTests not_run=DeferredAlphaTests");
    }

    [Fact]
    public void NoChangedOrResolvedClassRecordsOneNoteAndDoesNotRun()
    {
        using var scenario = new PreTesterDeferredEvidenceExitScenario("deferred naming MissingClass");

        scenario.AssertSkipped("exit=no-test-class-changed prior=<none> " +
                               "parsed=MissingClass not_run=MissingClass" + PreTesterDeferredEvidenceExitScenario.EmptySelectionReason);
    }

    [Fact]
    public void NoNormalizedClassRecordsOneNoteAndDoesNotRun()
    {
        using var scenario = new PreTesterDeferredEvidenceExitScenario("deferred naming DeferredAlphaTests",
            "Unconfigured.Tests", "DeferredAlphaTests");

        scenario.AssertSkipped("exit=no-test-class-changed prior=<none> " +
                               "parsed=DeferredAlphaTests not_run=DeferredAlphaTests" + PreTesterDeferredEvidenceExitScenario.EmptySelectionReason);
    }

    [Fact]
    public void ChangedClassInUnconfiguredProjectRecordsWhyItCannotRun()
    {
        using var scenario = new PreTesterDeferredEvidenceExitScenario(null, "Unconfigured.Tests", "DeferredAlphaTests");
        scenario.AssertSkipped("exit=changed-classes-not-runnable prior=<none> parsed=<none> not_run=DeferredAlphaTests" +
            " reason=The changed test classes have no configured focused evidence project, and no runnable test classes were declared.",
            (worktree, _, _) => PreTesterDiffTestClasses.Select(
                ["tests/Unconfigured.Tests/DeferredAlphaTests.cs"],
                ["tests/Unconfigured.Tests/Unconfigured.Tests.csproj", "tests/Unconfigured.Tests/DeferredAlphaTests.cs"],
                path => File.ReadAllText(Path.Combine(worktree, path))));
    }
}
