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
    [InlineData("Criterion 1 is unchanged. Scope adds:\n- `tests/ScopedAnswer.cs`", "none", false)]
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

    [Fact]
    public async Task Later_accept_grants_the_remaining_file_and_preserves_amendment_history()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText:
            $"Criterion 1 remains unchanged. Scope adds:\r\n\r\n- `{GrantedPath}`\r\n- `{OtherPath}`");
        var original = fixture.Goal.AuthoritativeBrief;

        Assert.Equal(OperatorIntentStatus.Applied, (await AcceptWithGrant(fixture)).Status);
        var first = fixture.Goal.AuthoritativeBrief;
        Assert.DoesNotContain(OtherPath, first.Text, StringComparison.Ordinal);
        Assert.Contains($"Scope additions granted: {GrantedPath}; remaining: {OtherPath}",
            fixture.Request.AuthoritativeAnswer!.Text, StringComparison.Ordinal);

        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(fixture.Kernel.ExportSnapshot());
        var duplicate = await AcceptWithGrant(fixture);
        Assert.Equal(OperatorIntentStatus.Rejected, duplicate.Status);
        Assert.Contains("was already granted for this amendment", duplicate.Outcome, StringComparison.Ordinal);
        Assert.Equal(first, fixture.Goal.AuthoritativeBrief);
        Assert.Single(fixture.Request.AnswerHistory);

        Assert.Equal(OperatorIntentStatus.Applied, (await AcceptWithGrant(fixture, OtherPath)).Status);
        var second = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(first.Version + 1, second.Version);
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(second.Text));
        Assert.Contains($"- `{GrantedPath}` — {Purpose}", second.Text, StringComparison.Ordinal);
        Assert.Contains($"- `{OtherPath}` — {Purpose}", second.Text, StringComparison.Ordinal);
        Assert.StartsWith($"Scope grant from human-input request {fixture.Request.Id.Value} for {Purpose}",
            second.Reason, StringComparison.Ordinal);
        Assert.Equal(2, fixture.Request.AnswerHistory.Count);
        Assert.Equal(first.Version, fixture.Request.AnswerHistory[0].BriefVersion);
        Assert.Equal(second.Version, fixture.Request.AuthoritativeAnswer!.BriefVersion);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer.AmendmentDisposition);
        Assert.Contains($"Scope additions granted: {GrantedPath}, {OtherPath}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Later_accept_rejects_if_declared_criteria_changed_after_the_first_grant()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText:
            $"Criterion 1 is unchanged. Scope adds `{GrantedPath}` and `{OtherPath}`.");
        Assert.Equal(OperatorIntentStatus.Applied, (await AcceptWithGrant(fixture)).Status);
        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, fixture.Goal.AuthoritativeBrief.Text.Replace(
            "Verify the focused behavior.", "Verify the full behavior.", StringComparison.Ordinal));
        var revised = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture, OtherPath);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("The declared acceptance criteria changed since the previous grant", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(revised, fixture.Goal.AuthoritativeBrief);
        Assert.Single(fixture.Request.AnswerHistory);
    }

    private async Task<OperatorIntentRecord> AcceptWithGrant(AmendmentFixture fixture, string grantedPath = GrantedPath)
    {
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var path = Path.Combine(workspace.ExecutionDirectory, grantedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            ["Apply the scoped answer.", "--amendment", "accept", "--grant-file", grantedPath, "--grant-purpose", Purpose]);
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value),
            intent => intent.Status == OperatorIntentStatus.Pending);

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
