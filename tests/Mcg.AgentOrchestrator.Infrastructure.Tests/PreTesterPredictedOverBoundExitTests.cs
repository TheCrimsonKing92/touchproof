using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using Scenario = ConductorDriverTestsPreTesterDeferredEvidenceExitNotes.Scenario;

public sealed class PreTesterPredictedOverBoundExitTests
{
    private const string Project = "Mcg.AgentOrchestrator.Infrastructure.Tests";

    [Theory]
    [InlineData(60, 50)]
    [InlineData(55, null)]
    public void OverBoundSelectionAbandonsStartedEntryAndDispatchesTesterWithoutLaunching(int alphaSeconds, int? betaSeconds)
    {
        using var scenario = CreateScenario();
        var roles = new List<AgentRole>();
        var launchRequests = new List<string>();
        var driver = scenario.Driver(_ => throw new Xunit.Sdk.XunitException("Over-bound evidence must not run."), roles.Add);
        driver.PreTesterRecorder = new(
            (goal, task, entry, note) => scenario.Kernel.RecordFindingEvidenceRequest(goal, task, entry, note),
            (goal, task, entry, note) => scenario.Kernel.RecordFindingEvidenceRun(goal, task, entry, note));
        driver.PreTesterLaunchRequestProbe = (request, _) => launchRequests.Add(request);
        driver.PreTesterSerialCostInputs = (_, _) => CostInputs(alphaSeconds, betaSeconds);

        var result = driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal([AgentRole.Tester], roles);
        Assert.Empty(launchRequests);
        Assert.Null(driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(scenario.Goal.Id.Value));
        var started = Assert.Single(scenario.Goal.Timeline, item =>
            item.TaskId == scenario.Tester.Id && item.Kind == ProgressKind.FindingEvidenceRequestRecorded &&
            PreTesterEvidenceEntryReader.Read(item)?.Outcome == "started");
        var abandoned = PreTesterEvidenceIndexLines.Latest(scenario.Goal, scenario.Tester.Id, scenario.Candidate);
        Assert.NotNull(abandoned);
        Assert.Equal("abandoned", abandoned.Outcome);
        Assert.Equal("predicted-over-bound", abandoned.AbandonmentReason);
        Assert.Equal(PreTesterEvidenceEntryReader.Read(started)!.ReceiptId, abandoned.ReceiptId);
        var note = Assert.Single(scenario.ExitNotes());
        Assert.Contains("exit=predicted-over-bound", note, StringComparison.Ordinal);
        Assert.Contains("predicted_seconds=110 bound_seconds=100", note, StringComparison.Ordinal);
    }

    [Fact]
    public void PredictionBetweenSelectedAndUnselectedBoundsSkipsLaunch()
    {
        using var scenario = CreateScenario();
        var settings = AcceptanceGateEngineSettings.Parse("""
            {
              "checks": [
                { "name": "selected", "type": "dotnet-test", "runner": "vstest",
                  "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                  "timeoutMinutes": 10 },
                { "name": "unselected", "type": "dotnet-test", "runner": "vstest",
                  "project": "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj",
                  "timeoutMinutes": 30 }
              ]
            }
            """);
        Assert.Collection(settings.DeclaredDotnetTestChecks,
            check => Assert.Equal(10, check.TimeoutMinutes),
            check => Assert.Equal(30, check.TimeoutMinutes));
        const string attempt = "duration-history";
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(scenario.Worktree, attempt,
            [new(attempt, "selected", "DeferredAlphaTests", 1000),
             new(attempt, "selected", "DeferredBetaTests", 1000)],
            window: 1, completed: true, passed: true));
        var roles = new List<AgentRole>();
        var launchRequests = new List<string>();
        var driver = scenario.Driver(_ => throw new Xunit.Sdk.XunitException("Over-bound evidence must not run."),
            roles.Add, settings);
        driver.PreTesterLaunchRequestProbe = (request, _) => launchRequests.Add(request);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal([AgentRole.Tester], roles);
        Assert.Empty(launchRequests);
        Assert.Null(driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(scenario.Goal.Id.Value));
        var note = Assert.Single(scenario.ExitNotes());
        Assert.Contains("exit=predicted-over-bound", note, StringComparison.Ordinal);
        Assert.Contains("predicted_seconds=2000 bound_seconds=1505", note, StringComparison.Ordinal);
    }

    [Fact]
    public void ShortMtpSelectionUsesPlannedBoundAndSkipsLaunch()
    {
        using var scenario = CreateScenario();
        var settings = MtpSettings();
        const string request = Project + ":DeferredAlphaTests; " + Project + ":DeferredBetaTests";
        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            request, settings, scenario.Worktree, out var checks, out _, out var rejection), rejection.Detail);
        Assert.All(checks, check => Assert.Equal("mtp", check.Runner));
        Assert.Equal(TimeSpan.FromMinutes(10), checks.Max(check => settings.ResolveCheckTimeout(check.TimeoutMinutes)));
        Assert.Equal(TimeSpan.FromMinutes(40), settings.ResolveCheckTimeout(null));

        const string attempt = "duration-history";
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(scenario.Worktree, attempt,
            [new(attempt, "selected", "DeferredAlphaTests", 1000),
             new(attempt, "selected", "DeferredBetaTests", 1000)],
            window: 1, completed: true, passed: true));
        var roles = new List<AgentRole>();
        var driver = scenario.Driver(_ => throw new Xunit.Sdk.XunitException("Over-bound MTP evidence must not run."),
            roles.Add, settings);
        driver.PreTesterLaunchRequestProbe = (_, _) => throw new Xunit.Sdk.XunitException("Launch probe must not run.");

        var result = driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal([AgentRole.Tester], roles);
        Assert.Null(driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(scenario.Goal.Id.Value));
        var note = Assert.Single(scenario.ExitNotes());
        Assert.Contains("exit=predicted-over-bound", note, StringComparison.Ordinal);
        Assert.Contains("predicted_seconds=2000 bound_seconds=1505", note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4, 10)]
    [InlineData(5, 40)]
    public void MtpBooleanFilterUsesPositiveTermCountForLaunch(int positiveTerms, int timeoutMinutes)
    {
        var names = Enumerable.Range(1, positiveTerms).Select(index => $"DeferredMtp{index}Tests").ToArray();
        using var scenario = new Scenario(null, Project, names[0]);
        foreach (var name in names.Skip(1))
            File.WriteAllText(Path.Combine(scenario.Worktree, "tests", Project, name + ".cs"),
                $"public class {name} {{ [Xunit.Fact] public void Runs() {{}} }}");

        var positives = string.Join('|', names.Select(name => "FullyQualifiedName~" + name));
        var filter = $"({positives})&Category!=Slow";
        var settings = MtpSettings();
        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            Project + ":" + filter, settings, scenario.Worktree, out var checks, out _, out var rejection), rejection.Detail);
        var check = Assert.Single(checks);
        Assert.Equal("mtp", check.Runner);
        Assert.Equal(TimeSpan.FromMinutes(timeoutMinutes), settings.ResolveCheckTimeout(check.TimeoutMinutes));

        const string attempt = "duration-history";
        // The existing estimator uses the history median as fallback for this composite selector.
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(scenario.Worktree, attempt,
            [new(attempt, "selected", names[0], 2000)], window: 1, completed: true, passed: true));
        var launchRequests = new List<string>();
        var executedRequests = new List<string>();
        var driver = scenario.Driver(request =>
        {
            executedRequests.Add(request);
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                scenario.Root, request, scenario.Candidate, names);
        }, _ => { }, settings);
        driver.PreTesterDiffSelection = (_, _, _) => [new(Project, filter)];
        driver.PreTesterLaunchRequestProbe = (request, _) => launchRequests.Add(request);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        if (positiveTerms == 4)
        {
            Assert.Empty(launchRequests);
            Assert.Empty(executedRequests);
            Assert.Contains("predicted_seconds=2000 bound_seconds=1505", Assert.Single(scenario.ExitNotes()),
                StringComparison.Ordinal);
            return;
        }

        var launched = Assert.Single(launchRequests);
        Assert.Equal(launched, Assert.Single(executedRequests));
        Assert.EndsWith(":" + filter, launched, StringComparison.Ordinal);
        Assert.DoesNotContain(";", launched, StringComparison.Ordinal);
        Assert.Empty(scenario.ExitNotes());
    }

    [Theory]
    [InlineData(40, 50)] // Under the bound.
    [InlineData(50, 50)] // Equal to the bound.
    public void AtOrUnderBoundRunsTheSelectionBeforeTester(int alphaSeconds, int? betaSeconds)
    {
        using var scenario = CreateScenario();
        var order = new List<string>();
        var requests = new List<string>();
        var driver = scenario.Driver(request =>
        {
            order.Add("focused");
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(scenario.Root, request, scenario.Candidate);
        }, role => order.Add(role.ToString()));
        driver.PreTesterLaunchRequestProbe = (request, _) => requests.Add(request);
        driver.PreTesterSerialCostInputs = (_, _) => CostInputs(alphaSeconds, betaSeconds);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(["focused", "Tester"], order);
        var request = Assert.Single(requests);
        Assert.Contains("DeferredAlphaTests", request, StringComparison.Ordinal);
        Assert.Contains("DeferredBetaTests", request, StringComparison.Ordinal);
        Assert.Equal("green", PreTesterEvidenceIndexLines.Latest(scenario.Goal, scenario.Tester.Id, scenario.Candidate)?.Outcome);
        Assert.Empty(scenario.ExitNotes());
    }

    [Fact]
    public void UnreadableHistoryRecordsReasonAndStillRunsBeforeTester()
    {
        using var scenario = CreateScenario();
        var order = new List<string>();
        var launchRequests = new List<string>();
        const string failure = "class-history-read:JsonException";
        var historyPath = AcceptanceClassDurationHistoryStore.ResolveStorePath(scenario.Worktree);
        Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
        File.WriteAllText(historyPath, "{broken");
        var driver = scenario.Driver(request =>
        {
            order.Add("focused");
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(scenario.Root, request, scenario.Candidate);
        }, role => order.Add(role.ToString()));
        driver.PreTesterLaunchRequestProbe = (request, _) => launchRequests.Add(request);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(["focused", "Tester"], order);
        Assert.Single(launchRequests);
        Assert.Empty(scenario.ExitNotes());
        var note = Assert.Single(scenario.Goal.Timeline, item => item.TaskId == scenario.Developer.Id &&
            item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("pre-tester-deferred-evidence cost-unavailable:", StringComparison.Ordinal));
        Assert.Contains($"route=serial-launch reason={failure}", note.Message, StringComparison.Ordinal);
    }

    private static AcceptanceGateEngineSettings MtpSettings() => AcceptanceGateEngineSettings.Parse("""
        {
          "engine": {
            "timeouts": { "defaultMinutes": 40 },
            "mtpInvocations": [
              { "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                "executablePathTemplate": "bin/{projectName}{executableExtension}",
                "arguments": ["{executable}", "--no-ansi"] }
            ]
          }
        }
        """);

    private static Scenario CreateScenario()
    {
        var scenario = new Scenario("deferred naming DeferredAlphaTests, DeferredBetaTests", Project, "DeferredAlphaTests");
        File.WriteAllText(Path.Combine(scenario.Worktree, "tests", Project, "DeferredBetaTests.cs"),
            "public class DeferredBetaTests { [Xunit.Fact] public void Runs() {} }");
        return scenario;
    }

    private static PreTesterSerialEvidenceCostGuard.Inputs CostInputs(int alphaSeconds, int? betaSeconds)
    {
        var medians = new Dictionary<string, double> { ["DeferredAlphaTests"] = alphaSeconds };
        if (betaSeconds is { } value)
            medians.Add("DeferredBetaTests", value);
        return new(medians, 1, new(40, 15, 5));
    }
}
