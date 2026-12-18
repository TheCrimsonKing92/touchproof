using Mcg.AgentOrchestrator.App.Cli;

public sealed class CliArgumentNormalizationTests
{
    [Xunit.Fact]
    public void TextFileCommands_SpacedPath_RemainsOneArgument()
    {
        const string path = @"C:\operator records\ruling.md";

        Xunit.Assert.Equal(
            ["note", "abc123ef", "1", "--text-file", path, "--gate-deliverable", "console"],
            CliArgumentParser.NormalizeArgs(
                ["note", "abc123ef", "1", "--text-file", path, "--gate-deliverable", "console"]));
        Xunit.Assert.Equal(
            ["answer", "deadbeef", "--text-file", path, "--gate-deliverable", "console"],
            CliArgumentParser.NormalizeArgs(
                ["answer", "deadbeef", "--text-file", path, "--gate-deliverable", "console"]));
        Xunit.Assert.Equal(
            ["supersede", "abc123ef", "deadbeef", "--text-file", path],
            CliArgumentParser.NormalizeArgs(
                ["supersede", "abc123ef", "deadbeef", "--text-file", path]));
        Xunit.Assert.Equal(
            ["gate-satisfied", "deadbeef", "console", "--text-file", path],
            CliArgumentParser.NormalizeArgs(
                ["gate-satisfied", "deadbeef", "console", "--text-file", path]));
        Xunit.Assert.Equal(
            ["progress", "abc123ef", "1", "running", "--text-file", path],
            CliArgumentParser.NormalizeArgs(
                ["progress", "abc123ef", "1", "running", "--text-file", path]));
    }

    [Xunit.Theory]
    [Xunit.InlineData("progress", "failed")]
    [Xunit.InlineData("retry", null)]
    [Xunit.InlineData("verify-manual", "passed")]
    public void GoalScopedMutations_TrailingGoalWithTextFile_IsCanonicalized(
        string command,
        string? status)
    {
        const string path = @"C:\operator records\ruling.md";
        var input = status is null
            ? new[] { command, "1", "--goal", "38d0e2e9", "--text-file", path }
            : new[] { command, "1", status, "--goal", "38d0e2e9", "--text-file", path };
        var expected = status is null
            ? new[] { command, "--goal", "38d0e2e9", "1", "--text-file", path }
            : new[] { command, "--goal", "38d0e2e9", "1", status, "--text-file", path };

        Xunit.Assert.Equal(expected, CliArgumentParser.NormalizeArgs(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData(
        new[] { "progress", "1", "failed", "operator note", "--goal", "38d0e2e9" },
        new[] { "progress", "--goal", "38d0e2e9", "1", "failed", "operator note" })]
    [Xunit.InlineData(
        new[] { "retry", "1", "operator note", "--goal", "38d0e2e9" },
        new[] { "retry", "--goal", "38d0e2e9", "1", "operator note" })]
    [Xunit.InlineData(
        new[] { "verify-manual", "1", "passed", "operator note", "--goal", "38d0e2e9" },
        new[] { "verify-manual", "--goal", "38d0e2e9", "1", "passed", "operator note" })]
    public void GoalScopedMutations_TrailingGoalWithInlineText_IsCanonicalized(
        string[] input,
        string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.NormalizeArgs(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData("progress 1 failed operator note --goal 38d0e2e9", new[] { "progress", "--goal", "38d0e2e9", "1", "failed", "operator note" })]
    [Xunit.InlineData("retry 1 operator note --goal 38d0e2e9", new[] { "retry", "--goal", "38d0e2e9", "1", "operator note" })]
    [Xunit.InlineData("verify-manual 1 passed operator note --goal 38d0e2e9", new[] { "verify-manual", "--goal", "38d0e2e9", "1", "passed", "operator note" })]
    [Xunit.InlineData("note 1 operator note --goal 38d0e2e9", new[] { "note", "--goal", "38d0e2e9", "1", "operator note" })]
    public void InteractiveGoalScopedMutations_FreeTextBeforeTrailingGoal_IsCanonicalized(
        string input,
        string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.SplitCommand(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData("ask-goal --goal \"\" abc20000 Which release?",
        new[] { "ask-goal", "--goal", "", "abc20000", "Which", "release?" })]
    [Xunit.InlineData("ask-goal Which release? --goal \"\"",
        new[] { "ask-goal", "Which", "release?", "--goal", "" })]
    [Xunit.InlineData("ask-goal \"\" \"\"", new[] { "ask-goal", "", "" })]
    [Xunit.InlineData("ask-goal \"\"suffix prefix\"\"", new[] { "ask-goal", "suffix", "prefix" })]
    [Xunit.InlineData("ask-goal   Which   release?", new[] { "ask-goal", "Which", "release?" })]
    public void SplitCommand_QuotedEmptyArguments_PreserveTokenBoundaries(string input, string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.SplitCommand(input));
    }

    [Xunit.Fact]
    public void OneShotNote_FreeTextBeforeTrailingGoal_IsCanonicalized()
    {
        Xunit.Assert.Equal(
            ["note", "--goal", "38d0e2e9", "1", "operator note"],
            CliArgumentParser.NormalizeArgs(["note", "1", "operator", "note", "--goal", "38d0e2e9"]));
    }

    [Xunit.Theory]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Review again", "--reopen" },
        new[] { "answer", "deadbeef", "Review again", "--reopen" })]
    [Xunit.InlineData(new[] { "answer", "--REOPEN", "deadbeef", "Review", "again", "--gate-deliverable", "contract" },
        new[] { "answer", "deadbeef", "Review again", "--gate-deliverable", "contract", "--reopen" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Document --reopen" },
        new[] { "answer", "deadbeef", "Document --reopen" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "--text-file", @"C:\operator records\ruling.md", "--reopen" },
        new[] { "answer", "deadbeef", "--text-file", @"C:\operator records\ruling.md", "--reopen" })]
    public void NormalizeArgs_Answer_ReopenKeepsItsArgumentBoundary(string[] input, string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.NormalizeArgs(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData("answer deadbeef Review again --reopen",
        new[] { "answer", "deadbeef", "Review again", "--reopen" })]
    [Xunit.InlineData("answer deadbeef Review --reopen again --gate-deliverable contract",
        new[] { "answer", "deadbeef", "Review again", "--gate-deliverable", "contract", "--reopen" })]
    [Xunit.InlineData("answer deadbeef \"Document --reopen here\"",
        new[] { "answer", "deadbeef", "\"Document --reopen here\"" })]
    [Xunit.InlineData("answer deadbeef Document --reopened",
        new[] { "answer", "deadbeef", "Document --reopened" })]
    public void SplitCommand_Answer_SeparatesOnlyStandaloneUnquotedReopen(string input, string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.SplitCommand(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData("answer deadbeef Use design A --route-developer",
        new[] { "answer", "deadbeef", "Use design A", "--route-developer" })]
    [Xunit.InlineData("answer deadbeef Use --ROUTE-DEVELOPER design A --gate-deliverable contract",
        new[] { "answer", "deadbeef", "Use design A", "--gate-deliverable", "contract", "--route-developer" })]
    [Xunit.InlineData("answer deadbeef \"Document --route-developer here\"",
        new[] { "answer", "deadbeef", "\"Document --route-developer here\"" })]
    [Xunit.InlineData("answer deadbeef Document --route-developers",
        new[] { "answer", "deadbeef", "Document --route-developers" })]
    public void SplitCommand_Answer_SeparatesOnlyStandaloneUnquotedRouteDeveloper(string input, string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.SplitCommand(input));
    }

    [Xunit.Theory]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Use", "design A", "--route-developer" },
        new[] { "answer", "deadbeef", "Use design A", "--route-developer" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Use", "design A" },
        new[] { "answer", "deadbeef", "Use design A" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Use", "design A", "--reopen" },
        new[] { "answer", "deadbeef", "Use design A", "--reopen" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Document --route-developer here" },
        new[] { "answer", "deadbeef", "Document --route-developer here" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "Record this", "--gate-deliverable", "--route-developer" },
        new[] { "answer", "deadbeef", "Record this", "--gate-deliverable", "--route-developer" })]
    [Xunit.InlineData(new[] { "answer", "deadbeef", "--text-file", @"C:\operator records\ruling.md", "--route-developer" },
        new[] { "answer", "deadbeef", "--text-file", @"C:\operator records\ruling.md", "--route-developer" })]
    public void NormalizeArgs_Answer_SeparatesRouteDeveloperFromAnswerText(string[] input, string[] expected)
    {
        Xunit.Assert.Equal(expected, CliArgumentParser.NormalizeArgs(input));
    }

    [Xunit.Fact]
    public void GoalReplace_ExternalArgv_PreservesPredecessorAndFlags()
    {
        string[] args =
        [
            "goal-replace", "11111111111111111111111111111111",
            "--brief-file", @"C:\operator records\brief.md",
            "--reason-file", @"C:\operator records\reason.md",
            "--request-id", "22222222-2222-2222-2222-222222222222",
            "--disposition", "zero-work-correction",
            "--confirm-goal-replace",
            "--pipeline", "five-role"
        ];

        Xunit.Assert.Equal(args, CliArgumentParser.NormalizeArgs(args));
    }

    [Xunit.Theory]
    [Xunit.InlineData(new[] { "progress", "1", "failed", "--goal" }, "--goal requires")]
    [Xunit.InlineData(new[] { "progress", "--goal", "abc12345", "1", "failed", "note", "--goal", "def67890" }, "only once")]
    [Xunit.InlineData(new[] { "progress", "--goal=abc12345", "1", "failed", "note" }, "not supported")]
    public void GoalScopedMutations_MalformedGoalOption_FailsClosed(string[] args, string expected)
    {
        var exception = Xunit.Assert.Throws<ArgumentException>(() => CliArgumentParser.NormalizeArgs(args));

        Xunit.Assert.Contains(expected, exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
