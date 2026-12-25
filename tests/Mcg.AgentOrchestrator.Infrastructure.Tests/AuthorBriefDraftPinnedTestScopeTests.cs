using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AuthorBriefDraftPinnedTestScopeTests
{
    [Fact]
    public void RenderScopesPinnedTestsImmediatelyAfterNewTestClassRule()
    {
        var item = new BacklogItem("item", "Draft title", "Draft body", BacklogItemStatus.Open,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var prompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha);
        var lines = prompt.ReplaceLineEndings("\n").Split('\n');
        var anchor = Assert.Single(lines, line =>
            line.Contains("When a brief adds a new test class", StringComparison.Ordinal));
        var instruction = Assert.Single(lines, line =>
            line.Contains("When the goal changes an emitted string", StringComparison.Ordinal));

        Assert.Equal(Array.IndexOf(lines, anchor) + 1, Array.IndexOf(lines, instruction));
        Assert.Contains("fixture literal, filter, estimate, lane membership or recorded constant", instruction);
        Assert.Contains("look up the old value at main HEAD and find every test file that asserts it", instruction);
        Assert.Contains("Cite each file by full repository-relative path with the assertion that pins the old value", instruction);
        Assert.Contains("put those exact paths in Scope", instruction);
        Assert.Contains("In each such Scope entry, state that every assertion not pinned to the old value stays unchanged", instruction);
        Assert.Contains("only the relevant literal, fixture input or membership entry may change", instruction);
        Assert.Contains("When a pinned classification changes, cite the reason in What to build", instruction);
    }
}
