using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

// Parallel-safe: each fixture owns its kernel, workspace, and intent store.
public sealed class PlannerAmendmentOwnershipWordAcceptTests : CliCommandTestBase
{
    private const string Brief = """
        # Verify Planner amendment answers

        ## Acceptance Criteria

        1. Verify that applying a Planner amendment records the proposed criterion in the authoritative brief. Developer owns; Acceptance executes. TEST-VERIFIABLE.
        2. Verify the focused behavior.

        ## Scope

        - `src/Existing.cs` — Existing implementation
        """;

    private const string InputA =
        "`DeclaredTestProjectCatalogImpactRoutingTests` asserts, for every registered project, that a changed test source file under it selects only that project's own impact check. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string InputB =
        "`GroupedAdmissionLandingHoldTests` and `StalledEvidenceWaitAttentionTests` (with its two gate-owned-wait assertions updated to the new admission behavior) pass on the candidate. Tester owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string InputC = "Keep it brief. Developer owns; Acceptance executes. TEST-VERIFIABLE.";

    [Fact]
    public Task Accept_with_own_in_body_applies_the_proposed_criterion_verbatim() =>
        AssertAppliedVerbatim(InputA);

    [Fact]
    public Task Accept_with_gate_owned_wait_in_body_applies_the_proposed_criterion_verbatim() =>
        AssertAppliedVerbatim(InputB);

    [Fact]
    public async Task Accept_with_short_body_and_owner_sentence_still_rejects_as_incomplete()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText: InputC);
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("The proposed text is incomplete", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    private async Task AssertAppliedVerbatim(string proposal)
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText: proposal);
        var originalCriteria = AcceptanceCriteriaParser.ParseDeclared(fixture.Goal.AuthoritativeBrief.Text);

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        Assert.Equal(new[] { proposal, originalCriteria[1] }, AcceptanceCriteriaParser.ParseDeclared(revised.Text).ToArray());
    }

    private async Task<OperatorIntentRecord> AcceptWithoutGrant(AmendmentFixture fixture)
    {
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            ["Apply the proposed criterion.", "--amendment", "accept"]);
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value),
            intent => intent.Status == OperatorIntentStatus.Pending);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        return Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(pending.Id));
    }
}
