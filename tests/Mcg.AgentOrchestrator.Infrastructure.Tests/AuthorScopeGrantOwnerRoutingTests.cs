using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;

public sealed class AuthorScopeGrantOwnerRoutingTests
{
    [Theory]
    [InlineData(false, "not-scope-only")]
    [InlineData(true, "denylisted")]
    public async Task Criterion_rewrite_or_mixed_grants_leave_the_amendment_for_the_owner(bool mixed, string reason)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var before = fixture.Goal.AuthoritativeBrief;
        var proposal = mixed ? $"Criterion 1 unchanged. Scope adds `{Fixture.Source}`, `{Fixture.Denied}`"
            : "1. Existing input behavior may change.";
        var request = fixture.Amendment(proposal, $"{Fixture.Source}:1 {Fixture.Denied}:1");

        await fixture.RunAuthor("scope-add: Update the input handling.");

        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
        AssertOwnerHold(fixture, reason);
        if (mixed)
            AssertOwnerHold(fixture, $"{Fixture.Denied}=denylisted (landing-policy)");
    }

    [Fact]
    public async Task Author_accept_applies_the_proposed_criterion_and_every_scope_grant()
    {
        const string ownership = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        using var fixture = new Fixture(AgentRole.Planner,
            criterion: "Existing input behavior remains stable. " + ownership);
        var before = fixture.Goal.AuthoritativeBrief;
        var proposed = $"Existing input behavior remains stable. Allow edits to `{Fixture.Source}` and " +
            $"`{Fixture.Second}` to update the input handling. Every other assertion is kept. " + ownership;
        var request = fixture.Amendment(proposed,
            $"{Fixture.Source}:1 {Fixture.Second}:1\nFallback: Existing input behavior may change.");

        var prompt = await fixture.RunAuthor($"scope-add: Update the input handling.\n" +
            $"(a) \"`{Fixture.Source}` and `{Fixture.Second}`\" names the two added files.");

        Assert.Contains(ConductorAuthorPrompt.PlannerCriterionRewrite, prompt, StringComparison.Ordinal);
        Assert.Contains("Current criterion:\nExisting input behavior remains stable.", prompt, StringComparison.Ordinal);
        Assert.Contains($"Proposed criterion:\n{proposed}", prompt, StringComparison.Ordinal);
        var intent = Assert.Single(await fixture.Pending());
        var payload = Assert.IsType<AnswerOperatorIntentPayload>(
            JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, Fixture.Json));
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, payload.AmendmentDisposition);
        Assert.Equal(Fixture.Source, Assert.IsType<OperatorScopeGrant>(payload.ScopeGrant).Path);
        Assert.Equal(Fixture.Second, Assert.Single(payload.AdditionalScopeGrants!).Path);

        var applied = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.True(request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, request.AuthoritativeAnswer?.AmendmentDisposition);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(before.Version + 1, revised.Version);
        Assert.Equal(proposed, Assert.Single(AcceptanceCriteriaParser.ParseDeclared(revised.Text)));
        Assert.Contains($"- `{Fixture.Source}`", revised.Text, StringComparison.Ordinal);
        Assert.Contains($"- `{Fixture.Second}`", revised.Text, StringComparison.Ordinal);
        Assert.Equal(2, fixture.GrantDecisions().Length);
        var criterionBefore = Assert.Single(AcceptanceCriteriaParser.ParseDeclared(before.Text));
        Assert.NotEqual(criterionBefore, Assert.Single(AcceptanceCriteriaParser.ParseDeclared(revised.Text)));
        Assert.All(fixture.GrantDecisions(), decision =>
        {
            Assert.Contains(new PolicyDecisionFact("criterionIndex", "1"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("criterionBefore", criterionBefore), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("criterionAfter", proposed), decision.Facts);
        });
    }

    [Fact]
    public async Task Ask_owner_on_an_eligible_rewrite_holds_without_applying_it()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var before = fixture.Goal.AuthoritativeBrief;
        var request = fixture.Amendment($"Existing input behavior may change in `{Fixture.Source}`.", $"{Fixture.Source}:1");

        var prompt = await fixture.RunAuthorAskOwner("May existing input behavior change?", "The proposal changes what the criterion proves.");

        Assert.Contains(ConductorAuthorPrompt.PlannerCriterionRewrite, prompt, StringComparison.Ordinal);
        AssertOwnerHold(fixture, "author-grant-owner-requested");
        AssertOwnerHold(fixture, $"{Fixture.Source}=eligible");
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
    }

    [Fact]
    public async Task Owner_change_holds_even_when_the_author_answers_scope_add()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var before = fixture.Goal.AuthoritativeBrief;
        var request = fixture.Amendment(
            $"Existing input behavior remains stable for `{Fixture.Source}`. Operator owns; Operator executes.",
            $"{Fixture.Source}:1");

        await fixture.RunAuthor("scope-add: Update the input handling.");

        AssertOwnerHold(fixture, "criterion-owner-or-tag-changed");
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
    }

    [Fact]
    public async Task Model_evidence_does_not_authorize_a_denylisted_grant_at_application()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var before = fixture.Goal.AuthoritativeBrief;
        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Denied}`", $"{Fixture.Denied}:1");
        var intent = await fixture.Enqueue(request, "scope-add: Verified eligibility.",
            author: true, new(Fixture.Denied, "Update the input handling.", IsNew: false),
            PlannerBriefAmendmentDisposition.Accept);

        var rejected = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(fixture.GrantDecisions());
        AssertOwnerHold(fixture, $"{Fixture.Denied}=denylisted (landing-policy)");
    }

    [Fact]
    public async Task Eligible_structured_grant_preserves_the_owner_rule_for_answer_prose()
    {
        using var fixture = new Fixture();
        var request = fixture.WorkerRequest();
        var before = fixture.Goal.AuthoritativeBrief;

        await fixture.RunAuthor("scope-add: We should grant the worker unrestricted access.");

        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(await fixture.Pending());
        AssertOwnerHold(fixture, "authority-widening");
    }

    [Fact]
    public async Task Worker_ask_owner_includes_the_rejected_path_and_reason()
    {
        using var fixture = new Fixture();
        var before = fixture.Goal.AuthoritativeBrief;
        var request = fixture.WorkerRequest($"May I edit `{Fixture.Denied}:2` to update the input handling?");
        const string question = "Should this request proceed?";
        const string recommendation = "Review the input change first.";

        await fixture.RunAuthorAskOwner(question, recommendation);

        AssertOwnerHold(fixture, $"item=HumanInput:{request.Id.Value} reason=author-grant-ineligible");
        AssertOwnerHold(fixture, $"question={question} recommendation={recommendation}");
        AssertOwnerHold(fixture, $"{Fixture.Denied}=denylisted (landing-policy)");
        Assert.False(request.IsCompleted);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
    }

    [Theory]
    [InlineData(" and edit")]
    [InlineData(", and update")]
    [InlineData(" and also modify")]
    [InlineData(" and then update")]
    public async Task Worker_request_with_repeated_edit_action_escalates_the_entire_grant(string nextAction)
    {
        using var fixture = new Fixture();
        var before = fixture.Goal.AuthoritativeBrief;
        var request = fixture.WorkerRequest(
            $"May I edit `{Fixture.Source}:2`{nextAction} `{Fixture.Denied}:2` to update the input handling?");

        await fixture.RunAuthor("scope-add: Update the input handling.");

        AssertOwnerHold(fixture, $"{Fixture.Source}=eligible");
        AssertOwnerHold(fixture, $"{Fixture.Denied}=denylisted (landing-policy)");
        Assert.False(request.IsCompleted);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.Empty(await fixture.Pending());
        Assert.Empty(fixture.GrantDecisions());
    }

    [Fact]
    public async Task Changed_base_invalidates_a_grant_queued_from_an_eligible_preview()
    {
        using var fixture = new Fixture();
        var request = fixture.WorkerRequest();
        var before = fixture.Goal.AuthoritativeBrief;
        await fixture.RunAuthor("scope-add: Update the input handling.");
        var intent = Assert.Single(await fixture.Pending());
        fixture.RemoveCitedLine();

        var rejected = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
        Assert.Empty(fixture.GrantDecisions());
        AssertOwnerHold(fixture, $"{Fixture.Source}=missing-citation");
    }

    [Fact]
    public async Task Stored_operator_answer_without_grant_fields_still_applies()
    {
        using var fixture = new Fixture();
        var request = fixture.WorkerRequest();
        var before = fixture.Goal.AuthoritativeBrief;
        var intent = await fixture.Enqueue(request, "Keep the file in its current role.", author: false);

        var applied = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Equal("Keep the file in its current role.", request.Answer);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.Empty(fixture.GrantDecisions());
    }

    private static void AssertOwnerHold(Fixture fixture, string reason)
    {
        Assert.Equal("author-owner-question", fixture.Goal.CurrentHold?.State);
        Assert.Contains(reason, fixture.Goal.CurrentHold!.Blocker, StringComparison.Ordinal);
    }
}
