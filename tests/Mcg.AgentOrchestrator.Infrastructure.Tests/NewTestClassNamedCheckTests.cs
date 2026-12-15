using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class NewTestClassNamedCheckTests
{
    private const string CheckName = "new-test-class-named";
    private const string NamedTest = "`ReceiptTests` in `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ReceiptTests.cs`";

    [Fact]
    public void Unnamed_test_class_fails_with_criterion_number()
    {
        var checks = Run(WithCriterion("A new test class proves the receipt."));

        var failed = Assert.Single(checks.Where(check => !check.Passed));
        Assert.Equal(CheckName, failed.Name);
        Assert.Contains("criterion 3", failed.Detail);
        Assert.Contains("Name each new test class as Class plus path in the same item", failed.Detail);
    }

    [Theory]
    [InlineData(NamedTest)]
    [InlineData("ReceiptTests (tests/Project.Tests/ReceiptTests.cs)")]
    public void Criterion_with_class_and_path_passes(string declaration)
    {
        var check = FindCheck(WithCriterion($"A new test class {declaration} proves the receipt."));

        Assert.True(check.Passed, check.Detail);
    }

    [Fact]
    public void Draft_without_new_test_request_passes()
    {
        var check = FindCheck(CliAuthorDraftCommandTests.ValidMarkdown);

        Assert.True(check.Passed, check.Detail);
    }

    [Theory]
    [InlineData("A draft with no new test class request passes the check.")]
    [InlineData("Add no new test file.")]
    [InlineData("Commit zero new test classes.")]
    [InlineData("Commit 0 new test classes.")]
    [InlineData("Name each new test class as Class plus path.")]
    [InlineData("Name every new test class as Class plus path.")]
    [InlineData("List any new test class by name and path.")]
    [InlineData("The fixture mentions \"a new test class\" without naming it.")]
    [InlineData("The fixture mentions “a new test class” without naming it.")]
    public void Criterion_that_only_mentions_test_class_work_passes(string criterion)
    {
        var check = FindCheck(WithCriterion(criterion));

        Assert.True(check.Passed, check.Detail);
    }

    [Fact]
    public void Prompt_instructs_author_to_name_class_and_path()
    {
        var item = new BacklogItem("item", "Draft title", "Draft body", BacklogItemStatus.Open,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var prompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha);
        var instruction = Assert.Single(prompt.ReplaceLineEndings("\n").Split('\n'),
            line => line.Contains("When a brief adds a new test class", StringComparison.Ordinal));

        Assert.Contains("name each new test class as Class plus path in the brief text", instruction);
        Assert.Contains("class identifier and repository-relative file under tests/ in the same numbered item",
            instruction);
    }

    [Theory]
    [InlineData("A new test class `ReceiptTests` proves the receipt.")]
    [InlineData("A new test class in `tests/Project.Tests/ReceiptTests.cs` proves the receipt.")]
    [InlineData("A new test class ReceiptTests in `src/Project/ReceiptTests.cs` proves the receipt.")]
    [InlineData("A new test class ReceiptTests in `tests/../Project/ReceiptTests.cs` proves the receipt.")]
    [InlineData("Add a new test class for VerifyAsync() in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for `VerifyAsync()` in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for `VerifyAsync`() in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for VerifyAsync<int>() in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for VerifyAsync <int>() in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for VerifyAsync <ReceiptTests>() in tests/Project.Tests/ReceiptTests.cs.")]
    [InlineData("Add a new test class for `VerifyAsync<WrapperType<ReceiptType>>()` in tests/Project.Tests/ReceiptTests.cs.")]
    public void Class_and_test_path_are_both_required(string criterion)
    {
        var check = FindCheck(WithCriterion(criterion));

        Assert.False(check.Passed);
        Assert.Contains("criterion 3", check.Detail);
    }

    [Theory]
    [InlineData("Add two new test classes for success and failure.")]
    [InlineData("Add two new test files for success and failure.")]
    [InlineData("Provide two committed test classes for success and failure.")]
    [InlineData("Add two new test classes, ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and a second class for failures.")]
    [InlineData("Add two new test classes, ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and a second class that exercises FailedReceipt in tests/Project.Tests/ReceiptFailureTests.cs.")]
    [InlineData("Add new test files for ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and ReceiptFailureTests.")]
    [InlineData("Add two committed test classes in tests/Project.Tests/ReceiptSuccessTests.cs and tests/Project.Tests/ReceiptFailureTests.cs, naming only ReceiptSuccessTests.")]
    [InlineData("Add 3 new test classes, ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and ReceiptFailureTests in tests/Project.Tests/ReceiptFailureTests.cs.")]
    [InlineData("Add three new test files, ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and ReceiptFailureTests in tests/Project.Tests/ReceiptFailureTests.cs.")]
    [InlineData("Add a new test class ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs and add a new test class for failures.")]
    [InlineData("Add a new test class ReceiptTests in a new test file tests/Project.Tests/ReceiptTests.cs and add a new test file for failures.")]
    public void Incomplete_requests_for_multiple_classes_fail_with_build_item_number(string request)
    {
        var markdown = CliAuthorDraftCommandTests.ValidMarkdown.Replace(
            "Implement the requested slice.", $"1. {request}", StringComparison.Ordinal);

        var check = FindCheck(markdown);

        Assert.False(check.Passed);
        Assert.Contains("build item 1", check.Detail);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("its own")]
    [InlineData("the project's own")]
    public void Build_item_describing_the_file_of_a_named_class_passes(string fileDeterminer)
    {
        var markdown = CliAuthorDraftCommandTests.ValidMarkdown.Replace(
            "Implement the requested slice.",
            $"1. Add a new test class ReceiptTests in {fileDeterminer} new test file tests/Project.Tests/ReceiptTests.cs.",
            StringComparison.Ordinal);

        var check = FindCheck(markdown);

        Assert.True(check.Passed, check.Detail);
    }

    [Fact]
    public void Named_committed_test_class_with_a_quoted_fixture_passes()
    {
        var check = FindCheck(WithCriterion(
            "A committed test class `NewTestClassNamedCheckTests` in its own new test file " +
            "`tests/Mcg.AgentOrchestrator.Infrastructure.Tests/NewTestClassNamedCheckTests.cs` builds a draft " +
            "whose acceptance criterion asks for \"a new test class\" without naming it."));

        Assert.True(check.Passed, check.Detail);
    }

    [Theory]
    [InlineData("new test classes")]
    [InlineData("two new test files")]
    [InlineData("2 committed test classes")]
    public void Plural_request_with_each_class_and_path_passes(string request)
    {
        var check = FindCheck(WithCriterion($"Add {request}, " +
            "`ReceiptSuccessTests` in `tests/Project.Tests/ReceiptSuccessTests.cs` and " +
            "ReceiptFailureTests (tests/Project.Tests/ReceiptFailureTests.cs)."));

        Assert.True(check.Passed, check.Detail);
    }

    [Theory]
    [InlineData("and add a new test class ReceiptFailureTests in tests/Project.Tests/ReceiptFailureTests.cs.")]
    [InlineData("and use the same new test class for failures.")]
    public void Repeated_mentions_with_all_requested_classes_named_pass(string continuation)
    {
        var check = FindCheck(WithCriterion(
            $"Add a new test class ReceiptSuccessTests in tests/Project.Tests/ReceiptSuccessTests.cs {continuation}"));

        Assert.True(check.Passed, check.Detail);
    }

    [Fact]
    public void Detail_lists_each_offending_item_in_its_section()
    {
        var markdown = WithCriterion("A committed test class proves the receipt.")
            .Replace("Implement the requested slice.", "2) Add a new test file.", StringComparison.Ordinal);

        var check = FindCheck(markdown);

        Assert.False(check.Passed);
        Assert.Contains("build item 2, criterion 3", check.Detail);
    }

    [Fact]
    public void Wrapped_declarations_pass_and_back_references_are_ignored()
    {
        var markdown = WithCriterion("The same committed test class verifies the receipt.")
            .Replace("Implement the requested slice.",
                "1. Add a new test file for ReceiptTests\r\n   at tests/Project.Tests/ReceiptTests.cs.",
                StringComparison.Ordinal)
            .ReplaceLineEndings("\r\n");

        var check = FindCheck(markdown);

        Assert.True(check.Passed, check.Detail);
    }

    [Fact]
    public void Fenced_items_and_items_in_other_sections_are_ignored()
    {
        var markdown = CliAuthorDraftCommandTests.ValidMarkdown
            .Replace("Implement the requested slice.", "```markdown\n1. Add a new test class.\n```",
                StringComparison.Ordinal)
            .Replace("Drafting only.", "1. Add a new test file.", StringComparison.Ordinal);

        var check = FindCheck(markdown);

        Assert.True(check.Passed, check.Detail);
    }

    private static string WithCriterion(string criterion) => CliAuthorDraftCommandTests.ValidMarkdown.Replace(
        "The reviewer checks scope. Reviewer owns; Reviewer executes.",
        $"{criterion} Developer owns; Acceptance executes.", StringComparison.Ordinal);

    private static AuthorBriefDraftCheck FindCheck(string markdown) =>
        Assert.Single(Run(markdown), check => check.Name == CheckName);

    private static IReadOnlyList<AuthorBriefDraftCheck> Run(string markdown) =>
        AuthorBriefDraftChecks.Run(markdown, CliAuthorDraftCommandTests.Fixture.MainSha,
            new CliAuthorDraftCommandTests.FakeRepository());
}
