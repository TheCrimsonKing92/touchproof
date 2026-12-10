using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the command fixture owns its files, stores and process seam.
public sealed class AuthorBriefDraftPromptTestsHouseConventions
{
    private const string FormerTesterSentence = "The Tester's evidence_request runs them.";

    [Fact]
    public void Command_prompt_requires_numbered_criteria_and_first_slice_scope()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        Assert.Equal(0, fixture.Run(JsonSerializer.Serialize(new
        {
            kind = "draft", markdown = CliAuthorDraftCommandTests.ValidMarkdown
        })));
        var request = Assert.IsType<WorkerProcessRunRequest>(fixture.Request);
        var prompt = request.StandardInput!.ReplaceLineEndings("\n");
        Assert.DoesNotContain("Planner output format", prompt);
        Assert.DoesNotContain("place the following Planner format section", prompt);
        Assert.DoesNotContain("maps to <subject>", prompt);
        Assert.Contains("Number acceptance criteria `1.`, `2.` and so on, with no bulleted criteria and no nested bullets.", prompt);
        Assert.Contains("The last acceptance criterion is one single-sentence Reviewer criterion.", prompt);
        Assert.DoesNotContain(FormerTesterSentence, prompt);
        Assert.Contains("Keep What to build to at most four numbered items.", prompt);
        Assert.Contains("For an item without a recorded slice landing, draft only the first slice if the item needs to be split.", prompt);
        Assert.Contains("List any remaining slices in order under Scope in a line beginning `Follow-up slices:`.", prompt);
        Assert.DoesNotContain("numbered or bulleted", prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Toolchain.Dotnet)]
    public void Render_HouseStack_OmitsDeferredTestsCriterion(Toolchain? stack)
    {
        var item = new BacklogItem("item", "Draft title", "Draft body", BacklogItemStatus.Open,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var prompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha, stack);

        Assert.DoesNotContain("tests: deferred - ", prompt);
        Assert.DoesNotContain(FormerTesterSentence, prompt);
    }
}
