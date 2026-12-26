using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;

public sealed class AuthorGrantPlannerRepairTests
{
    [Theory]
    [InlineData(Fixture.Source, "MissingCitation", "Request must cite a line")]
    [InlineData("../outside.cs", "InvalidOrOutsideRepository", "Path leaves or names the repository root")]
    [InlineData("tests/Example/NewTests.cs", "NewFileUncited", "No file to cite")]
    [InlineData("src/Other/Missing.cs", "MissingNotPermitted", "Expected a base-revision file")]
    public async Task Repairable_scope_defect_returns_a_typed_decline_without_an_owner_question(
        string path, string code, string detail)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var request = Propose(fixture, path);

        await fixture.RunAuthor("scope-add: Update the input handling.");

        var answer = await ApplyDecline(fixture, request);
        Assert.Contains(path, answer, StringComparison.Ordinal);
        Assert.Contains(code, answer, StringComparison.Ordinal);
        Assert.Contains(detail, answer, StringComparison.Ordinal);
        Assert.Empty(Escalations(fixture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated_defect_across_replacement_waits_escalates_once_with_both_complete_lists(bool intervening)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var first = Propose(fixture, Fixture.Source, "tests/Example/First.cs");
        await fixture.RunAuthorAskOwner("Can I add this?", "Check scope.");
        var decline = await ApplyDecline(fixture, first);
        Assert.Contains("NewFileUncited", decline, StringComparison.Ordinal);
        Assert.Contains("MissingCitation", decline, StringComparison.Ordinal);

        if (intervening)
        {
            var next = Propose(fixture, Fixture.Second);
            await fixture.RunAuthor("scope-add: Update the input handling.");
            await ApplyDecline(fixture, next);
        }

        var repeated = Propose(fixture, "src/Example/./WorkerInput.cs", "../outside.cs");
        await fixture.RunAuthor("scope-add: Update the input handling.");

        var question = OwnerQuestion(fixture);
        Assert.Contains(first.Id.Value, question, StringComparison.Ordinal);
        Assert.Contains(repeated.Id.Value, question, StringComparison.Ordinal);
        var lists = question.Split("Current attempt", StringSplitOptions.None);
        Assert.Equal(2, lists.Length);
        Assert.Contains("tests/Example/First.cs", lists[0], StringComparison.Ordinal);
        Assert.Contains("NewFileUncited", lists[0], StringComparison.Ordinal);
        Assert.Contains(Fixture.Source, lists[0], StringComparison.Ordinal);
        Assert.Contains("MissingCitation", lists[0], StringComparison.Ordinal);
        Assert.Contains($"{Fixture.Source}=missing-citation", lists[1], StringComparison.Ordinal);
        Assert.Contains("../outside.cs=invalid-or-outside-repository", lists[1], StringComparison.Ordinal);
        Assert.False(repeated.IsCompleted);
        var intents = await fixture.Pending();
        Assert.Equal(intervening ? 2 : 1, intents.Count);
        Assert.All(intents, intent => Assert.Equal(OperatorIntentStatus.Applied, intent.Status));
        Assert.Single(Escalations(fixture));
    }

    [Theory]
    [InlineData(Fixture.Denied, "denylisted (landing-policy)")]
    [InlineData(".orchestrator/state.json", "protected-metadata (Orchestrator or Git metadata)")]
    [InlineData("./README.md", "missing-citation")]
    [InlineData("src/bad*.cs", "invalid-or-outside-repository (Expected a literal repository-relative file path)")]
    public async Task Authority_defect_sends_the_entire_mixed_candidate_to_the_owner(string path, string rejection)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var request = Propose(fixture, path, Fixture.Source);

        await fixture.RunAuthor("scope-add: Update the input handling.");

        var question = OwnerQuestion(fixture);
        Assert.Contains($"{PlannerBriefAmendmentBriefEditor.NormalizeScopePath(path)}={rejection}", question, StringComparison.Ordinal);
        Assert.Contains($"{Fixture.Source}=missing-citation (Request must cite a line", question, StringComparison.Ordinal);
        Assert.False(request.IsCompleted);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
    }

    private static HumanInputRequest Propose(Fixture fixture, params string[] paths) =>
        fixture.Amendment($"Criterion 1 unchanged. Scope adds {string.Join(", ", paths.Select(path => $"`{path}`"))}",
            $"`{Fixture.Source}:9` `{Fixture.Second}:9`");

    private static async Task<string> ApplyDecline(Fixture fixture, HumanInputRequest request)
    {
        var intent = Assert.Single(await fixture.Pending(), record => record.Status == OperatorIntentStatus.Pending);
        var payload = Assert.IsType<AnswerOperatorIntentPayload>(
            JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, Fixture.Json));
        Assert.Equal(request.Id.Value, payload.TargetId);
        Assert.Equal(PlannerBriefAmendmentDisposition.Decline, payload.AmendmentDisposition);
        Assert.Null(payload.ScopeGrant);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Apply(intent)).Status);
        Assert.True(request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Decline, request.AuthoritativeAnswer?.AmendmentDisposition);
        Assert.Equal(payload.Text, request.Answer);
        Assert.NotEqual("author-owner-question", fixture.Goal.CurrentHold?.State);
        Assert.Empty(fixture.GrantDecisions());
        return payload.Text;
    }

    private static string OwnerQuestion(Fixture fixture)
    {
        Assert.Equal("author-owner-question", fixture.Goal.CurrentHold?.State);
        var hold = fixture.Goal.CurrentHold!.Blocker;
        Assert.Contains("reason=author-grant-ineligible", hold, StringComparison.Ordinal);
        return hold.Split(" recommendation=", StringSplitOptions.None)[0].Split(" question=", StringSplitOptions.None)[1];
    }

    private static IEnumerable<string> Escalations(Fixture fixture)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(Directory.GetParent(fixture.Checkout)!.FullName, fixture.Checkout);
        return File.ReadLines(workspace.ConductEventsLogPath)
            .Where(line => line.Contains("goal-escalation", StringComparison.Ordinal));
    }
}
