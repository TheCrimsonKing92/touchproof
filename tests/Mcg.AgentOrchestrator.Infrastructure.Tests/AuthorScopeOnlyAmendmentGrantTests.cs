using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;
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
            Assert.Contains(new PolicyDecisionFact("citationSource", "requester"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("placement", "exists-at-base"), decision.Facts);
            Assert.Contains(new PolicyDecisionFact("metadata", "clear"), decision.Facts);
            Assert.DoesNotContain(decision.Facts, fact => fact.Name is "criterionIndex" or "criterionBefore" or "criterionAfter");
        }
    }

    [Fact]
    public async Task Uncited_amendment_records_author_supplied_citation()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`", "No citation supplied for `first`.");
        await fixture.RunAuthor("scope-add: Update the input handling.");
        await fixture.Apply(Assert.Single(await fixture.Pending()));

        var decision = Assert.Single(fixture.GrantDecisions());
        Assert.Contains(new PolicyDecisionFact("citationSource", "author-supplied"), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("citation", $"{Fixture.Source}:1"), decision.Facts);
    }

    [Fact]
    public async Task Agent_cli_accept_with_listed_grant_applies_the_scope_only_amendment()
    {
        const string path = "tests/ScopedAnswer.cs";
        const string purpose = "Cover the scoped answer";
        using var fixture = new AmendmentFixture(objective: """
            ## Acceptance Criteria
            1. Preserve input behavior.

            ## Scope
            - `src/Existing.cs`
            """, proposedText: $"Criterion 1 unchanged. Scope adds `{path}`.");
        var original = fixture.Goal.AuthoritativeBrief;
        var workspace = InfrastructureTestSupport.CreateRefinedWorkspace(fixture.Root);
        var target = Path.Combine(workspace.ExecutionDirectory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "// focused test");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            ["Apply the scoped answer.", "--actor-kind", "agent", "--amendment", "accept",
                "--grant-file", path, "--grant-purpose", purpose]);
        var queued = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, queued.Status);
        Assert.Equal(OperatorActorKind.Agent, queued.ActorKind);
        Assert.Equal("cli", queued.Channel);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);

        var applied = Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(queued.Id));
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer?.AmendmentDisposition);
        Assert.Contains($"- `{path}` — {purpose}", fixture.Goal.AuthoritativeBrief.Text, StringComparison.Ordinal);
        Assert.Equal(DeclaredBytes(original.Text), DeclaredBytes(fixture.Goal.AuthoritativeBrief.Text));
    }

    private static byte[] DeclaredBytes(string text)
    {
        var start = text.IndexOf("## Acceptance Criteria", StringComparison.Ordinal);
        var end = text.IndexOf("## Scope", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text[start..end]);
    }
}
