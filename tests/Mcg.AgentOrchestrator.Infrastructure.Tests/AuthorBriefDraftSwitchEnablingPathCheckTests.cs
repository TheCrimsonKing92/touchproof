// Parallel-safe: the draft check reads in-memory Markdown and a fake repository.
using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class AuthorBriefDraftSwitchEnablingPathCheckTests
{
    [Theory]
    [InlineData("Opt-in")]
    [InlineData("behind   a flag")]
    [InlineData("SWITCH")]
    [InlineData("opt\u2011in")]
    public void Triggers_require_a_policy_setting_or_non_test_caller(string trigger)
    {
        var draft = $"## What to build\n### Behavior\nAdd the {trigger} behavior.\n## Acceptance criteria\n";

        var failed = AuthorBriefDraftSwitchEnablingPathCheck.Run(draft);
        Assert.False(failed.Passed);
        Assert.Contains("non-test enabling caller", failed.Detail, StringComparison.Ordinal);
        Assert.True(AuthorBriefDraftSwitchEnablingPathCheck.Run(draft +
            "Use the typed conductor policy setting `EnableWidget`.").Passed);
        Assert.True(AuthorBriefDraftSwitchEnablingPathCheck.Run(draft +
            "The enabling caller is `src/App/Dispatcher.cs:42`.").Passed);
    }

    [Theory]
    [InlineData("The enabling caller is `tests/App/Dispatcher.cs:42`.")]
    [InlineData("The enabling caller is `src/App.Tests/Dispatcher.cs:42`.")]
    [InlineData("The enabling caller is `C:\\src\\Dispatcher.cs:42`.")]
    [InlineData("The enabling caller is `src/App/Dispatcher.cs:0`.")]
    [InlineData("The enabling caller is `../src/App/Dispatcher.cs:42`.")]
    [InlineData("See `src/App/Dispatcher.cs:42` for background.")]
    [InlineData("A caller is required. See `src/App/Dispatcher.cs:42` for background.")]
    [InlineData("The caller can consult `src/App/Dispatcher.cs:42` for background.")]
    [InlineData("`src/App/Reader.cs:42` reads the input file for reporting.")]
    [InlineData("`src/App/Reporter.cs:42` calls the formatter.")]
    [InlineData("`src/App/Reporter.cs:42` passes `verbose: true` to `Format` for reporting.")]
    [InlineData("`src/App/Reporter.cs:42` passes verbose: true to Format for reporting.")]
    [InlineData("`src/App/Reporter.cs:42` passes the request to enable the switch to the audit logger.")]
    [InlineData("`tests/App/Dispatcher.cs:42` passes `enabled: true` to `Dispatch` to turn on the new behavior.")]
    [InlineData("The reporter reads the input at `src/App/Reader.cs:42`.")]
    [InlineData("A typed conductor policy setting is required.")]
    [InlineData("Settings in the conductor policy are validated.")]
    [InlineData("Nothing in the conductor policy changes.")]
    [InlineData("The typed conductor policy setting is TBD.")]
    [InlineData("## Scope\nThe enabling caller is `src/App/Dispatcher.cs:42`.")]
    public void Evidence_must_name_an_enabling_path_in_a_relevant_section(string evidence)
    {
        var draft = "## What to build\r\nImplement the behavior.\r\n" +
            "## Acceptance criteria\r\n1. Add the switch.\r\n" + evidence;

        Assert.False(AuthorBriefDraftSwitchEnablingPathCheck.Run(draft).Passed);
    }

    [Fact]
    public void Only_relevant_sections_and_whole_trigger_words_count()
    {
        var draft = "## Measured premise\nAn opt-in already exists.\n" +
            "## What to build\nAdd switches.\n## Scope\nWork behind a flag.";

        Assert.True(AuthorBriefDraftSwitchEnablingPathCheck.Run(draft).Passed);
    }

    [Theory]
    [InlineData("`src/App/Dispatcher.cs:42` enables the feature.")]
    [InlineData("`src/App/Dispatcher.cs:42` passes `enabled: true` to `Dispatch` to turn on the new behavior.")]
    [InlineData("`src/App/Dispatcher.cs:42` passes enabled: true to Dispatch to turn on the new behavior.")]
    [InlineData("`src/App/Dispatcher.cs:42` passes `true` to Dispatcher.Dispatch to enable the feature.")]
    [InlineData("`src/App/Dispatcher.cs:42` passes true to Dispatcher.Dispatch to enable the feature.")]
    [InlineData("Wire in the non-test call site at src/App/Dispatcher.cs:42.")]
    [InlineData("The `.orchestrator/conductor-policy.json` setting `EnableWidget` controls it.")]
    [InlineData("The typed conductor policy setting is `EnableWidget`.")]
    [InlineData("The typed conductor policy setting is EnableWidget.")]
    [InlineData("Use enableWidget from the conductor policy.")]
    [InlineData("Use WidgetOptions.enabled in the conductor policy.")]
    [InlineData("Use the typed conductor policy setting `Enabled`.")]
    public void Enabling_paths_accept_explicit_caller_and_policy_wording(string evidence)
    {
        Assert.True(AuthorBriefDraftSwitchEnablingPathCheck.Run("## What to build\nAdd the switch.\n" + evidence).Passed);
    }

    [Fact]
    public void Draft_checks_report_switch_failure_through_the_registered_check()
    {
        var draft = CliAuthorDraftCommandTests.ValidMarkdown.Replace("Implement the requested slice.",
            "Add the switch.", StringComparison.Ordinal);

        var failed = Assert.Single(AuthorBriefDraftChecks.Run(draft, CliAuthorDraftCommandTests.Fixture.MainSha,
            new CliAuthorDraftCommandTests.FakeRepository()).Where(check => !check.Passed));

        Assert.Equal("switch-enabling-path", failed.Name);
    }
}
