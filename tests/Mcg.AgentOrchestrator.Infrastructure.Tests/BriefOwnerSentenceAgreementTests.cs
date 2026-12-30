using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each draft uses a fresh repository fake.
public sealed class BriefOwnerSentenceAgreementTests
{
    private const string UnknownOwner = "Conductor owns; Acceptance executes. TEST-VERIFIABLE.";

    [Theory]
    [InlineData("Developer owns; Acceptance executes. TEST-VERIFIABLE.", "developer", "acceptance", "TEST-VERIFIABLE", true, true)]
    [InlineData("Tester owns; Acceptance executes. TEST-VERIFIABLE.", "tester", "acceptance", "TEST-VERIFIABLE", true, true)]
    [InlineData("Reviewer owns; Reviewer executes. TEST-VERIFIABLE.", "reviewer", "reviewer", "TEST-VERIFIABLE", false, true)]
    [InlineData("Operator owns; Operator executes. REAL-WORLD-DEPENDENT.", "operator", "operator", "REAL-WORLD-DEPENDENT", true, true)]
    [InlineData(UnknownOwner, null, "other-role", null, true, false)]
    [InlineData("Developer owns; Merge gate executes. TEST-VERIFIABLE.", null, "other-role", null, true, false)]
    [InlineData("Developer owns; Acceptance executes. Developer owns; Acceptance executes. TEST-VERIFIABLE.",
        null, "ambiguous", null, true, false)]
    [InlineData("Conductor owns; Reviewer executes. Reviewer owns; Reviewer executes. TEST-VERIFIABLE.",
        null, "ambiguous", null, true, false)]
    [InlineData("Developer owns; Acceptance executes.", "developer", "acceptance", null, true, false)]
    [InlineData("Developer owns; Reviewer executes. Inspect the diff. TEST-VERIFIABLE.", null, "missing", null, false, false)]
    [InlineData("TEST-VERIFIABLE.", null, "missing", null, true, false)]
    [InlineData("Acceptance gate owns; GATE executes. TEST-VERIFIABLE", "acceptance gate", "gate", "TEST-VERIFIABLE", true, true)]
    [InlineData("Developer owns; Acceptance executes. test-verifiable..", null, "acceptance", null, true, false)]
    public void Criterion_forms_agree_with_draft_and_preserve_reader_results(
        string sentence, string? owner, string executorResult, string? tag, bool gateOwned, bool draftPassed)
    {
        var criterion = "The feature works. " + sentence;
        var reading = BriefOwnerSentence.Read(criterion);
        var executor = AcceptanceCriterionOwnershipMarker.ReadExecutor(criterion);
        var markdown = CliAuthorDraftCommandTests.ValidMarkdown.Replace(
            "The receipt records the result. Developer owns; Acceptance executes. TEST-VERIFIABLE.", criterion);
        var check = Assert.Single(AuthorBriefDraftChecks.Run(markdown, CliAuthorDraftCommandTests.Fixture.MainSha,
            new CliAuthorDraftCommandTests.FakeRepository()), item => item.Name == "owner-sentence");

        Assert.Equal(owner is null ? null : new BriefOwnerSentenceReading(owner, executorResult, tag), reading);
        Assert.Equal(executorResult, executor);
        Assert.Equal(gateOwned, ReviewerExecutedCriterionPresentation.ShowAsGateOwned(AgentRole.Reviewer, criterion, []));
        Assert.Equal(draftPassed, check.Passed);
        Assert.Equal(reading?.VerificationTag is not null && executor is not ("missing" or "ambiguous" or "other-role"),
            check.Passed);
        if (!draftPassed) Assert.Contains(criterion, check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Legacy_draft_pattern_accepts_unknown_owner()
    {
        const string legacyPattern =
            @"\b[A-Za-z]+(?: [A-Za-z]+)? owns;\s*[A-Za-z]+(?: [A-Za-z]+)? executes\.\s*(?:TEST-VERIFIABLE|REAL-WORLD-DEPENDENT)\.?\s*$";
        Assert.Matches(legacyPattern, "The feature works. " + UnknownOwner);
    }
}
