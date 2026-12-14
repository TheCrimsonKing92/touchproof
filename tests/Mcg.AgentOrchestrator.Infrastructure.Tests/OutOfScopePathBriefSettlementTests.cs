using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class OutOfScopePathBriefSettlementTests
{
    private const string ProposedAnswer = "No Scope change is needed.";
    private const string CriterionCitation = "- The result from `src/Other.cs` is returned.";
    private const string BuildDirectoryCitation = "- Update the scoped files in `src/`.";

    [Theory]
    [InlineData("- `src/Service.cs`\n- `src/Other.cs`", null)]
    [InlineData("- `src/**/*.cs`", null)]
    [InlineData("- `src/Service.cs`", "Does src need a Scope entry?")]
    [InlineData("- `src/Service.cs`", "Does the root directory `src` need a Scope entry?")]
    [InlineData("- `src/Service.cs`", "Which path needs Scope coverage, the root directory src?")]
    public void DirectoryContainingScopeEntriesSettlesFromBuildLine(string scope, string? question)
    {
        var brief = $"## What to build\n{BuildDirectoryCitation}\n\n## Scope\n{scope}";

        var route = Decide(question ?? QuestionFor("src"), brief);

        AssertGrounded(route, BuildDirectoryCitation);
    }

    [Theory]
    [InlineData("Repository path 'src/Other.cs' is outside every Scope entry. Which Scope entry should cover it, or what in-scope path should replace it?")]
    [InlineData("Does `src/Other.cs` need a Scope entry?")]
    [InlineData("Does the directory contain `src/Other.cs`?")]
    public void CriterionOnlyFileSettlesFromFirstQualifyingBriefLine(string question)
    {
        var brief = $"## What to build\n- Update `src/Service.cs`.\n\n## Acceptance criteria\n- Check `src/Other.cs`.\n{CriterionCitation}\n" +
            "- The output from `src/Other.cs` has a stable format.\n\n## Scope\n- `src/Service.cs`";

        var route = Decide(question, brief);

        AssertGrounded(route, CriterionCitation);
    }

    [Fact]
    public void FileNamedInBuildAndOutsideScopeStillEscalates()
    {
        var brief = "## What to build\n- Update the result in `src/Other.cs`.\n\n" +
            $"## Acceptance criteria\n{CriterionCitation}\n\n## Scope\n- `src/Service.cs`";

        var route = Decide(QuestionFor("src/Other.cs"), brief);

        AssertUnsettled(route);
    }

    [Theory]
    [InlineData("## Notes\n- `src/Other.cs` (new).", CriterionCitation)]
    [InlineData("## Notes\n- `src/Other.cs` is a new file.", CriterionCitation)]
    [InlineData("## Scope\n- `src/Other.cs`", CriterionCitation)]
    [InlineData("## Scope\n- `src/Service.cs`", "- Check `src/Other.cs`.")]
    public void NewScopedOrUncitableReferenceStillEscalates(string otherSection, string criterion)
    {
        var route = Decide(QuestionFor("src/Other.cs"), $"## Acceptance criteria\n{criterion}\n\n{otherSection}");

        AssertUnsettled(route);
    }

    [Fact]
    public void CompetingTargetsStillEscalate()
    {
        var brief = $"## Acceptance criteria\n{CriterionCitation}\n\n## Scope\n- `src/Service.cs`";

        var route = Decide("Which path needs Scope coverage, `src/Other.cs` or src/Service.cs?", brief);

        AssertUnsettled(route);
    }

    [Theory]
    [InlineData("`src`")]
    [InlineData("src")]
    public void RootDirectoryCompetingWithFileTargetStillEscalates(string directory)
    {
        var brief = $"## What to build\n{BuildDirectoryCitation}\n\n" +
            $"## Acceptance criteria\n{CriterionCitation}\n\n## Scope\n- `src/Service.cs`";

        var route = Decide($"Which path needs Scope coverage, {directory} or `src/Other.cs`?", brief);

        AssertUnsettled(route);
    }

    [Theory]
    [InlineData("the `docs` directory", "")]
    [InlineData("the `docs` directory", "\n\n## Notes\n- The repository directory is `docs`.")]
    [InlineData("the docs directory", "")]
    [InlineData("the directory `docs`", "")]
    [InlineData("the directory docs", "")]
    [InlineData("the root directory docs", "")]
    [InlineData("the 'docs' directory", "")]
    [InlineData("the `docs` root directory", "")]
    [InlineData("the docs root folder", "")]
    public void NamedRootDirectoryWithoutBriefEntriesStillCompetes(string directory, string notes)
    {
        var brief = $"## What to build\n{BuildDirectoryCitation}\n\n" +
            $"## Acceptance criteria\n{CriterionCitation}\n\n## Scope\n- `src/Service.cs`{notes}";

        var route = Decide($"Which path needs Scope coverage, {directory} or `src/Other.cs`?", brief);

        AssertUnsettled(route);
    }

    [Theory]
    [InlineData("Should the directory docs get a Scope entry instead of `src/Other.cs`?")]
    [InlineData("Should the directory docs get its own Scope entry instead of `src/Other.cs`?")]
    [InlineData("Should the folder docs be listed in Scope rather than `src/Other.cs`?")]
    public void BareRootDirectoryBeforeScopePredicateStillCompetes(string question)
    {
        var brief = $"## Acceptance criteria\n{CriterionCitation}\n\n## Scope\n- `src/Service.cs`";

        var route = Decide(question, brief);

        AssertUnsettled(route);
    }

    [Fact]
    public void DirectoryThatOnlySharesScopePrefixStillEscalates()
    {
        const string brief = "## What to build\n- Update the files in `src/foo/`.\n\n## Scope\n- `src/foobar/*.cs`";

        var route = Decide(QuestionFor("src/foo"), brief);

        AssertUnsettled(route);
    }

    private static string QuestionFor(string path) =>
        $"Repository path '{path}' is outside every Scope entry. Which Scope entry should cover it, or what in-scope path should replace it?";

    private static ConductorAuthorAnswerRoute Decide(string question, string brief) =>
        ConductorAuthorAnswerRouting.Decide(
            new(OperatorAnswerTargetKind.Clarification, "item", "goal", question, "OutOfScopePath"),
            ProposedAnswer, evidenceReferences: null, brief: brief);

    private static void AssertGrounded(ConductorAuthorAnswerRoute route, string citation)
    {
        Assert.Null(route.EscalationReason);
        Assert.NotNull(route.GroundedCitations);
        Assert.Equal(citation, Assert.Single(route.GroundedCitations));
        Assert.Contains(citation, route.SubmittedText, StringComparison.Ordinal);
    }

    private static void AssertUnsettled(ConductorAuthorAnswerRoute route)
    {
        Assert.Equal("missing-evidence", route.EscalationReason);
        Assert.Equal(ProposedAnswer, route.SubmittedText);
        Assert.Null(route.GroundedCitations);
    }
}
