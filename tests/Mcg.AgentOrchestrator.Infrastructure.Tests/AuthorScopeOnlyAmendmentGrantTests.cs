using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;

public sealed class AuthorScopeOnlyAmendmentGrantTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eligible_amendment_preserves_criterion_bytes_and_audits_each_path(bool multiple)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        string[] paths = multiple ? [Fixture.Source, Fixture.Second] : [Fixture.Source];
        var proposal = $"Criterion 1 unchanged. Scope adds {string.Join(", ", paths.Select(path => $"`{path}`"))}";
        var request = fixture.Amendment(proposal, string.Join(" ", paths.Select(path => $"{path}:2")));
        var criteriaBefore = DeclaredBytes(fixture.Goal.AuthoritativeBrief.Text);
        var versionBefore = fixture.Goal.AuthoritativeBrief.Version;

        var prompt = await fixture.RunAuthor("scope-add: Update the input handling.");
        Assert.Contains(ConductorAuthorPrompt.PlannerAmendmentScopeGrant, prompt, StringComparison.Ordinal);
        var intent = Assert.Single(await fixture.Pending());
        var claimed = await fixture.Apply(intent, complete: false);
        Assert.Equal(OperatorIntentStatus.Claimed, claimed.Status);
        var applied = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains("recovered durable", applied.Outcome, StringComparison.Ordinal);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, request.AuthoritativeAnswer?.AmendmentDisposition);
        Assert.Single(request.AnswerHistory);
        Assert.Equal(versionBefore + 1, fixture.Goal.AuthoritativeBrief.Version);
        Assert.Equal(criteriaBefore, DeclaredBytes(fixture.Goal.AuthoritativeBrief.Text));
        var decisions = fixture.GrantDecisions();
        Assert.Equal(paths.Length, decisions.Length);
        foreach (var path in paths)
        {
            Assert.Contains($"{Fixture.ScopePrefix}{path}", fixture.Goal.AuthoritativeBrief.Text, StringComparison.Ordinal);
            var decision = Assert.Single(decisions, candidate => candidate.Facts.Contains(new("path", path)));
            Assert.Contains(new PolicyDecisionFact("origin", "author"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("purpose", "Update the input handling."), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("requestId", request.Id.Value), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("citation", $"{path}:2"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("placement", "exists-at-base"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("metadata", "clear"), decision.Facts);
        }
    }

    private static byte[] DeclaredBytes(string text)
    {
        var start = text.IndexOf("## Acceptance Criteria", StringComparison.Ordinal);
        var end = text.IndexOf("## Scope", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text[start..end]);
    }
}
