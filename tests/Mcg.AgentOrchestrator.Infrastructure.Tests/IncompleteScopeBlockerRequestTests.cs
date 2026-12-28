using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;

public sealed class IncompleteScopeBlockerRequestTests
{
    [Theory]
    [InlineData(":2")]
    [InlineData(":2-3")]
    public void NamedFileIsImmediatelyEligibleWithFullEvidence(string citation)
    {
        using var fixture = new Fixture();
        var blocker = "exact-blocker - " + new string('x', 205) + $" outside scope at `{Fixture.Source}{citation}`.";
        Record(fixture.Kernel, fixture.Goal, blocker);

        var request = Assert.Single(fixture.Kernel.GetPendingHumanInput(fixture.Goal.Id));
        Assert.Equal(fixture.Goal.Id, request.GoalId);
        Assert.Equal(fixture.Goal.Tasks.Single().Id, request.TaskId);
        Assert.Equal(HumanWaitKind.SpecClarification, request.Kind);
        Assert.Contains(Fixture.Source, request.Question, StringComparison.Ordinal);
        Assert.Contains(blocker, request.Question, StringComparison.Ordinal);
        var timeline = fixture.Goal.Timeline;
        var requested = Assert.Single(timeline, item => item.Kind == ProgressKind.HumanInputRequested);
        Assert.Contains(blocker, requested.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(timeline, item => item.Message.Contains(blocker[..80], StringComparison.Ordinal) &&
            !item.Message.Contains(blocker, StringComparison.Ordinal));

        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => fixture.Checkout));
        Assert.Equal("worker-file-request", candidate.ForkKind);
        Assert.Equal(Fixture.Source, Assert.Single(candidate.Paths).CanonicalPath);
        Assert.True(candidate.Eligible, candidate.Describe());
    }

    [Fact]
    public void RepeatedBlockerWaitsOnOneRequestAcrossConductorAdvance()
    {
        var (kernel, goal) = SimpleGoal();
        var task = goal.Tasks.Single();
        const string blocker = "exact-blocker - outside scope at tests/FeatureTests.cs";
        Record(kernel, goal, blocker);
        var original = Assert.Single(kernel.GetPendingBlockingHumanInput(goal.Id));
        // A second completion for the dispatch reaches registrar deduplication without retrying a waiting task.
        var first = task.LastVerification!;
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, first with { CompletedAt = first.CompletedAt.AddTicks(1) });
        Assert.Equal(2, task.VerificationHistory.Count);
        Assert.Equal(original.Id, Assert.Single(kernel.GetPendingHumanInput(goal.Id)).Id);

        var result = MakeDriver().AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
        var wait = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal(GoalLifecycleState.AwaitingHumanInput, wait.State);
        Assert.DoesNotContain("UNCHANGED_CANDIDATE", wait.Reason, StringComparison.Ordinal);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, task.Status);
        Assert.Equal(GoalStatus.WaitingForHuman, goal.Status);
        Assert.True(HumanInputAnswerRouting.HasOpenBlockingRequest(goal, task, kernel.HumanInputRequests));
        Assert.Equal(original.Id, Assert.Single(kernel.GetPendingBlockingHumanInput(goal.Id)).Id);
    }

    [Theory]
    [InlineData("failing candidate fixture")]
    [InlineData("requires version 3.5")]
    [InlineData("e.g. another fixture")]
    [InlineData("target net9.0")]
    [InlineData("missing `Foo.Bar`")]
    [InlineData("requires .NET")]
    [InlineData("missing System.Text.Json")]
    [InlineData("requires Newtonsoft.Json")]
    [InlineData("missing System.Xml")]
    [InlineData("target net8.0/net9.0")]
    [InlineData("versions 1.5/2.0")]
    [InlineData("/tmp/file.cs C:\\src\\File.cs ../other/file.cs https://example.com/file.cs")]
    [InlineData("Cannot write src/Feature.cs")]
    public void NoScopeRequestKeepsAutomaticRetry(string evidence)
    {
        var (kernel, goal) = SimpleGoal();
        Record(kernel, goal, "exact-blocker - " + evidence);
        Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
        var task = goal.Tasks.Single();
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        var outcome = DispatchFailureClassifier.Classify(task, task.LastVerification!);
        Assert.Equal("incomplete-scope-declaration", TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt));
        Assert.Equal(RecoveryRecommendation.AutoRetry, outcome.RecoveryRecommendation);
        Assert.Equal("Developer declared the assigned implementation scope incomplete.", outcome.EvidenceSummary);
    }

    [Fact]
    public void MultipleReferencesShareOneQuestionAndKeepExplicitQuestionPrecedence()
    {
        const string blocker = "exact-blocker - 'cannot find src/First.cs:12-20', \"tests/Second.cs\", " +
            "`tools/Makefile` and src/First.cs. Update Directory.Build.props for net9.0.";
        var (kernel, goal) = SimpleGoal();
        Record(kernel, goal, blocker);
        var question = Assert.Single(kernel.GetPendingHumanInput(goal.Id)).Question;
        Assert.Contains("Request access to `src/First.cs:12`", question, StringComparison.Ordinal);
        Assert.Contains("Request access to `Directory.Build.props`", question, StringComparison.Ordinal);
        Assert.DoesNotContain("Request access to `net9.0`", question, StringComparison.Ordinal);
        Assert.Contains("Request access to `tests/Second.cs`", question, StringComparison.Ordinal);
        Assert.Contains("Request access to `tools/Makefile`", question, StringComparison.Ordinal);
        Assert.Contains(blocker, question, StringComparison.Ordinal);

        var (otherKernel, otherGoal) = SimpleGoal();
        Record(otherKernel, otherGoal, blocker, "Which behavior should I preserve?");
        var explicitQuestion = Assert.Single(otherKernel.GetPendingHumanInput(otherGoal.Id)).Question;
        Assert.StartsWith("Which behavior should I preserve?", explicitQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("Request access to", explicitQuestion, StringComparison.Ordinal);
    }

    private static void Record(AgentOrchestratorKernel kernel, Goal goal, string blocker, string? question = null)
    {
        var task = goal.Tasks.Single();
        var command = $"develop-{task.VerificationHistory.Count + 1}";
        DispatchTask(kernel, goal, task, command);
        var output = IncompleteScopeRetryRecovery.ResultBlock.Replace(
            "exact-blocker - failing candidate fixture", blocker, StringComparison.Ordinal);
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, new TaskVerificationRecord(
            command, @"C:\tmp", 0, output, "", DateTimeOffset.UtcNow,
            WorkerResultPresent: true, AssignedScopeComplete: false, HumanInputQuestion: question));
    }
}
