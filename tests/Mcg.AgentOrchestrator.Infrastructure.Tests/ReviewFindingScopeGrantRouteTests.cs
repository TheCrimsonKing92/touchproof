using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;

public sealed class ReviewFindingScopeGrantRouteTests
{
    private const string StableId = "input-contract";
    private const string InScope = "src/Example/EntryPoint.cs";

    [Fact]
    public void FirstOccurrenceWaitsWithoutSpendingARound()
    {
        using var scenario = new Scenario();
        var round = scenario.Round;
        var dispatch = scenario.Developer.LastDispatch;

        var first = scenario.Observe();
        var request = Assert.Single(scenario.Author.Kernel.HumanInputRequests);
        Assert.Equal(HumanWaitKind.SpecClarification, request.Kind);
        Assert.Equal(scenario.Developer.Id, request.TaskId);
        Assert.Contains(Fixture.Source, request.Question);
        Assert.Contains(StableId, request.Question);
        Assert.True(ConductorAuthorItems.IsAuthorOfferedHumanInput(request, scenario.Goal));
        Assert.True(AuthorScopeGrantEligibility.ForRequest(request, scenario.Goal, _ => scenario.Author.Checkout)?.Eligible);
        Assert.Contains(request.Id.Value, first.Evidence);
        Assert.Contains(request.Id.Value, scenario.Observe().Evidence);
        Assert.Single(scenario.Author.Kernel.HumanInputRequests);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, scenario.Developer.Status);
        Assert.Same(dispatch, scenario.Developer.LastDispatch);
        Assert.False(request.IsCompleted);
        Assert.Empty(scenario.Retries);
        Assert.Equal(round, scenario.Round);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantsPrecedeOneDeveloperRetry(bool multiple)
    {
        using var scenario = new Scenario(multiple: multiple);
        var round = scenario.Round;
        scenario.Observe();
        await scenario.Grant(Fixture.Source);
        if (multiple)
        {
            scenario.Observe();
            await scenario.Grant(Fixture.Second);
        }
        Assert.Equal(round, scenario.Round);
        Assert.Empty(scenario.Retries);

        scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);
        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.TaskId);
        Assert.Contains(StableId, retry.Message);
        Assert.Contains(Fixture.Source, retry.Message);
        Assert.Contains("Update the input handling.", retry.Message);
        if (multiple)
        {
            Assert.Contains("second-input", retry.Message);
            Assert.Contains(Fixture.Second, retry.Message);
        }
        Assert.Equal(round + 1, scenario.Round);

        PassVerification(scenario.Author.Kernel, scenario.Goal, scenario.Developer, hasCommittedChanges: true);
        PassVerification(scenario.Author.Kernel, scenario.Goal,
            scenario.Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester));
        scenario.Review(Fixture.Source, FindingCategory.Correctness);
        Assert.Equal(scenario.Developer.Id, scenario.Observe().TargetTaskId);
        Assert.All(scenario.Author.Kernel.HumanInputRequests, request => Assert.True(request.IsCompleted));
        Assert.Equal(multiple ? 2 : 1, scenario.Author.GrantDecisions().Length);
        Assert.Equal(multiple ? 2 : 1, scenario.Author.Kernel.HumanInputRequests.Count());
        Assert.Single(scenario.Retries);
    }

    [Theory]
    [InlineData(Fixture.Denied, "scope-add: The implementation needs this change.")]
    [InlineData(Fixture.Source, "The requested change exceeds my authority.")]
    [InlineData(Fixture.Source, "ask-owner")]
    public async Task DenialHoldsOneDecision(string file, string answer)
    {
        using var scenario = new Scenario(file);
        var round = scenario.Round;
        scenario.Observe();
        const string reason = "The owner must confirm the intended behavior.";
        if (answer == "ask-owner")
            await scenario.Author.RunAuthorAskOwner("May we change this behavior?", reason);
        else
            await scenario.Author.RunAuthor(answer);

        var hold = Assert.IsType<GoalHoldState>(scenario.Goal.CurrentHold);
        Assert.Equal("author-owner-question", hold.State);
        Assert.Contains(file, hold.Blocker);
        Assert.Contains(StableId, hold.Blocker);
        Assert.Contains(answer == "ask-owner" ? reason : answer, hold.Blocker);
        if (file == Fixture.Denied) Assert.Contains("author-grant-ineligible", hold.Blocker);
        scenario.Observe();
        Assert.Same(hold, scenario.Goal.CurrentHold);
        Assert.False(Assert.Single(scenario.Author.Kernel.HumanInputRequests).IsCompleted);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, scenario.Developer.Status);
        Assert.Empty(await scenario.Author.Pending());
        Assert.Empty(scenario.Retries);
        Assert.Equal(round, scenario.Round);
    }

    [Theory]
    [InlineData(InScope, FindingCategory.Correctness, AgentRole.Developer)]
    [InlineData(Fixture.Source, FindingCategory.TestEvidence, AgentRole.Tester)]
    [InlineData(ReviewFindingConvergence.NoFileAnchor, FindingCategory.SpecDefect, null)]
    public void ExistingRoutesRemain(string file, FindingCategory category, AgentRole? target)
    {
        using var scenario = new Scenario(file, category);
        var observation = scenario.Observe();
        Assert.Empty(scenario.Author.Kernel.HumanInputRequests);
        if (target is null)
            Assert.Equal(FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired, observation.Kind);
        else
            Assert.Equal(scenario.Goal.Tasks.Single(task => task.RequiredRole == target).Id, observation.TargetTaskId);
    }

    private sealed class Scenario : IDisposable
    {
        internal Fixture Author { get; } = new();
        internal Goal Goal => Author.Goal;
        internal TaskSpec Developer { get; }
        internal ConductorDriver Driver { get; }
        internal IEnumerable<ProgressEvent> Retries => Goal.Timeline.Where(entry =>
            entry.Kind == ProgressKind.TaskRetried && entry.TaskId == Developer.Id);
        internal int Round => ReviewRetryCapReceipt.Create(Goal, 5).Round;
        private readonly TaskSpec _reviewer;

        internal Scenario(string file = Fixture.Source, FindingCategory category = FindingCategory.SpecDefect,
            bool multiple = false)
        {
            var kernel = Author.Kernel;
            Developer = Goal.Tasks.Single();
            var tester = kernel.AddTask(Goal.Id, AgentRole.Tester, "Test the input.", DefaultAgents());
            _reviewer = kernel.AddTask(Goal.Id, AgentRole.Reviewer, "Review the input.", DefaultAgents());
            PassVerification(kernel, Goal, Developer, hasCommittedChanges: true);
            PassVerification(kernel, Goal, tester);
            Driver = MakeDriver(
                getLandingFileScopes: _ => [InScope],
                getPreReviewEvidenceContext: _ => NoPreReviewContext("0123456789abcdef0123456789abcdef01234567"),
                retryTaskWithCause: (id, task, message, kind, cause) =>
                    kernel.RetryTaskAutomatically(id, task, message, cause, retryRoundKind: kind));
            Driver._conductorTickKernel = kernel;
            Review(file, category, multiple);
        }

        internal void Review(string file, FindingCategory category, bool multiple = false)
        {
            var finding = new ReviewFinding(StableId, ReviewFindingState.Open, new(file, "Fixture:2"),
                "Update the input handling.", Category: category,
                EvidenceRequest: category == FindingCategory.TestEvidence
                    ? new FindingEvidenceRequest([new("Infrastructure.Tests", "InputTests")]) : null);
            FailReviewerNeedsWork(Author.Kernel, Goal, _reviewer, finding.Description,
                findings: multiple ? [finding, finding with { StableId = "second-input", Location = new(Fixture.Second, "Run:2") }] : [finding]);
        }

        internal FailedGoalFindingObservation Observe()
        {
            Assert.True(Driver.TryObserveVerifyingFindingRecovery(Goal, ConductorAutonomyPolicy.Permissive,
                [InScope], out var observation));
            return observation;
        }

        internal async Task Grant(string file)
        {
            var request = Assert.Single(Author.Kernel.HumanInputRequests, item => !item.IsCompleted);
            Assert.Contains(file, request.Question);
            Assert.Equal(WorkTaskStatus.WaitingForHuman, Developer.Status);
            Assert.Empty(Retries);
            await Author.RunAuthor("scope-add: Update the input handling.");
            var intent = Assert.Single(await Author.Pending(), item => item.Status == OperatorIntentStatus.Pending);
            Assert.Equal(OperatorIntentStatus.Applied, (await Author.Apply(intent)).Status);
            Assert.Contains(Fixture.ScopePrefix + file, Goal.AuthoritativeBrief.Text);
            Assert.True(request.IsCompleted);
        }

        public void Dispose() => Author.Dispose();
    }
}
