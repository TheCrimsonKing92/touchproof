using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each validation uses a separate checkout and a stubbed index.
public sealed class PlannerOutputContractShortenedCitationTests : WorkerDispatchTestSupport
{
    private const string Ratchet = "Workspaces/SourceSizeRatchet.cs";
    private const string Answers = "src/Mcg.AgentOrchestrator.App/Orchestration/OperatorIntentCoordinator.Answers.cs";
    private const string Evidence = "ConductorDriverTestsFindingEvidence.cs";
    private const string Tests = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";

    [Xunit.Theory]
    [Xunit.InlineData(Ratchet, "src/Mcg.AgentOrchestrator.Infrastructure/" + Ratchet)]
    [Xunit.InlineData("ReadModels/EpicPlanStatusReader.cs", "src/Mcg.AgentOrchestrator.App/ReadModels/EpicPlanStatusReader.cs")]
    [Xunit.InlineData("Answers.cs", Answers)]
    public void AcceptsUniquePrefixCitation(string citation, string tracked)
    {
        Xunit.Assert.True(Validate(citation, [tracked], false, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void AcceptsTrackedOnlyNewFilesReference()
    {
        Xunit.Assert.True(Validate(Evidence, [Tests + Evidence], true, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void AcceptsExactTrackedPrefixDespiteAnotherTail()
    {
        Xunit.Assert.True(Validate(Ratchet, [Ratchet, "src/" + Ratchet], false, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void AmbiguousPrefixListsBothTails()
    {
        const string alpha = "src/Alpha/" + Ratchet;
        const string beta = "src/Beta/" + Ratchet;
        Xunit.Assert.False(Validate(Ratchet, [beta, alpha], false, out var diagnostic));
        Xunit.Assert.Contains($"Unmarked new-file citations before the first required section: '{Ratchet}' (Did you mean: {alpha}, {beta}?)",
            diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void AmbiguousNewFilesNameListsBothPaths()
    {
        const string first = Tests + Evidence;
        const string second = Tests + "FindingEvidence/" + Evidence;
        Xunit.Assert.False(Validate(Evidence, [second, first], true, out var diagnostic));
        Xunit.Assert.Contains($"The new files section cites missing path '{Evidence}' without (new file). Did you mean: {first}, {second}?",
            diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void RejectsUnmatchedPathWithoutChoices(bool newFiles)
    {
        const string path = "src/Workers/NoSuchTrackedCitation.cs";
        Xunit.Assert.False(Validate(path, [Answers], newFiles, out var diagnostic));
        Xunit.Assert.Contains(newFiles ? "The new files section cites missing path" : "Unmarked new-file citations", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains(path, diagnostic, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("Did you mean", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(Ratchet, "src/MyWorkspaces/SourceSizeRatchet.cs")]
    [Xunit.InlineData(Ratchet, "src/Workspaces/SourceSizeRatchet.cs.txt")]
    [Xunit.InlineData("Orchestration/Answers.cs", Answers)]
    [Xunit.InlineData("Answers.cs", "src/AppliedOwnerAnswers.cs")]
    public void RequiresCompleteSegmentsOrBareDotSuffix(string citation, string tracked)
    {
        Xunit.Assert.False(Validate(citation, [tracked], false, out var diagnostic));
        Xunit.Assert.Contains($"Unmarked new-file citations before the first required section: '{citation}'", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ExactMatchAndTailsShareFiveSortedChoices()
    {
        var matches = PlannerTrackedPathReference.Resolve(
            ["z/A.cs", "d/A.cs", "c/A.cs", "b/A.cs", "a.cs", "A.cs", @"e\A.cs"], "A.cs");
        Xunit.Assert.Equal("Did you mean: A.cs, b/A.cs, c/A.cs, d/A.cs, e/A.cs?",
            PlannerTrackedPathReference.DescribeChoices(matches));
    }

    private static bool Validate(string citation, string[] tracked, bool newFiles, out string diagnostic)
    {
        var root = CreateTempDirectory();
        File.WriteAllText(Path.Combine(root, "seed.txt"), "Seed");
        var plan = PlannerContractPlanFixture();
        if (newFiles)
        {
            var body = $"- `tests/Added.cs` (new file)\n- `{citation}`";
            plan = plan.Replace("No files are created.", body, StringComparison.Ordinal);
            Xunit.Assert.Contains(body, plan, StringComparison.Ordinal);
        }
        else
            plan = $"## Prior goal evidence\nInspect `{citation}`.\n\n" + plan;

        var index = string.Join('\0', tracked) + "\0";
        return PlannerOutputContract.TryValidatePlan(plan, root, out _, out diagnostic,
            ["Check the paths."], readTrackedIndex: () => new GitCli.GitResult(0, index, string.Empty));
    }
}
