using Mcg.AgentOrchestrator.App.OwnerConsole;
using static OwnerStatusPresenterRestartTests;

// Parallel-safe: each case owns its console fakes, fixed clock and answer tracker.
public sealed class OwnerAuthorQuestionAnswerPathTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AuthorOwnedDecision_SubmitsThroughExistingWorkflow(bool humanInput, bool acceptDefault)
    {
        var harness = new OwnerConsoleHarness();
        var kind = humanInput ? OwnerQuestionKind.HumanInput : OwnerQuestionKind.Clarification;
        harness.Questions.Items.Add(new("q1", Goal, kind, "Which scope applies?",
            ProposedDefault: "Keep scope", AuthorPending: true));
        var token = TestContext.Current.CancellationToken;
        var model = await Builder(harness).BuildAsync(new(Opened, null, [], 0), token);
        var decision = Assert.Single(model.Decisions);
        Assert.True(decision.AuthorPending);
        Assert.Equal(0, model.Status.LiveDecisions);
        Assert.Equal("Author has: b9e566f5 Which scope applies?", Assert.Single(model.Activity).Phrase);
        var dialogs = new Dialogs();
        using var tracker = new AnswerIntentStatusTracker(harness.Answers.ReadStatusAsync, harness.Clock);
        var workflow = new OwnerDecisionWorkflow(harness.Questions, harness.Answers, dialogs, tracker, null, harness.Clock);

        await workflow.AnswerAsync(decision, acceptDefault, null, token);

        Assert.Equal(("q1", acceptDefault ? "Keep scope" : "Use narrower scope"), Assert.Single(harness.Answers.Calls));
        Assert.Equal(acceptDefault ? 0 : 1, dialogs.Prompts);
        Assert.Equal(acceptDefault ? 1 : 0, dialogs.Confirmations);
    }

    private sealed class Dialogs : IOwnerConsoleDialogs
    {
        internal int Prompts;
        internal int Confirmations;
        public Task<string?> PromptTextAsync(string title, string text)
        {
            Prompts++;
            return Task.FromResult<string?>("Use narrower scope");
        }
        public Task<bool> ConfirmAsync(string title, string text)
        {
            Confirmations++;
            return Task.FromResult(true);
        }
        public Task ShowTextAsync(string title, string text) => Task.CompletedTask;
    }
}
