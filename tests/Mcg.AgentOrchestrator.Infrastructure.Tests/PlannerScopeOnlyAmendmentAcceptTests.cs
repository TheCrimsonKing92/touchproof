using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

public sealed class PlannerScopeOnlyAmendmentAcceptTests : CliCommandTestBase
{
    private const string GrantedPath = "tests/ScopedAnswer.cs";
    private const string OtherPath = "tests/Other.cs";
    private const string Purpose = "Cover the scoped answer";
    private const string Brief = """
        # Verify Planner amendment answers

        ## Acceptance Criteria

        1. Verify that a Planner amendment answer flows through the operator command, records the authoritative disposition, preserves the declared acceptance criteria exactly as they were written, and makes the granted checkout file available to the worker.
           Preserve this continuation line too.
        2. Verify the focused behavior.

        ## Scope

        - `src/Existing.cs` — Existing implementation
        """;

    [Theory]
    [InlineData("Criterion 1 is unchanged, and Scope also adds `tests/ScopedAnswer.cs`.", "none", false)]
    [InlineData("Criterion 1 unchanged, and Scope also adds `tests/ScopedAnswer.cs` and `tests/Other.cs`.", OtherPath, false)]
    [InlineData("CRITERION #1: remains unchanged. Scope adds .\\tests\\ScopedAnswer.cs.", "none", true)]
    public async Task Accept_with_listed_grant_adds_only_that_file_and_preserves_criteria(
        string proposal, string remaining, bool held)
    {
        using var fixture = new AmendmentFixture(objective: Brief.ReplaceLineEndings("\r\n"), proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;
        if (held)
        {
            fixture.Kernel.SubmitHumanInput(fixture.Request.Id, "Resolve the amendment in the brief.");
            Assert.Equal(fixture.Request.Id, fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(fixture.Goal.Id)?.RequestId);
        }

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        Assert.Single(revised.Text.Split("\r\n"), line => line == $"- `{GrantedPath}` — {Purpose}");
        Assert.DoesNotContain(OtherPath, revised.Text, StringComparison.Ordinal);
        Assert.Equal(AcceptanceCriteriaParser.ParseDeclared(original.Text).ToArray(),
            AcceptanceCriteriaParser.ParseDeclared(revised.Text).ToArray());
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(revised.Text));
        Assert.Equal($"Scope grant from human-input request {fixture.Request.Id.Value} for {Purpose}; " +
            $"amendment Scope additions granted: {GrantedPath}; remaining: {remaining}", revised.Reason);
    }

    [Theory]
    [InlineData("Keep it brief.")]
    [InlineData("Scope also adds `tests/ScopedAnswer.cs`.")]
    [InlineData("Criterion 2 is unchanged and Scope adds `tests/ScopedAnswer.cs`.")]
    [InlineData("Criterion 1 is not unchanged, and Scope adds `tests/ScopedAnswer.cs`.")]
    [InlineData("Criterion 1 is unchanged, and Scope adds `tests/ScopedAnswer.cs`. Replace criterion 1.")]
    public async Task Accept_with_short_criterion_edit_still_rejects_as_incomplete(string proposal)
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("The proposed text is incomplete", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task Accept_with_unlisted_grant_rejects_and_identifies_both_paths()
    {
        using var fixture = new AmendmentFixture(objective: Brief,
            proposedText: $"Criterion 1 is unchanged, and Scope adds `{OtherPath}`.");
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains($"The scope grant `{GrantedPath}` is not a Scope addition listed by the amendment (listed: {OtherPath}).",
            answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    private async Task<OperatorIntentRecord> AcceptWithGrant(AmendmentFixture fixture)
    {
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var path = Path.Combine(workspace.ExecutionDirectory, GrantedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            ["Apply the scoped answer.", "--amendment", "accept", "--grant-file", GrantedPath, "--grant-purpose", Purpose]);
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        return Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(pending.Id));
    }

    private static byte[] DeclaredCriteriaBytes(string text)
    {
        var start = text.IndexOf("## Acceptance Criteria", StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected a declared Acceptance Criteria section.");
        var end = text.IndexOf("## Scope", start, StringComparison.Ordinal);
        Assert.True(end > start, "Expected the Scope section after the declared Acceptance Criteria.");
        return Encoding.UTF8.GetBytes(text[start..end]);
    }
}
