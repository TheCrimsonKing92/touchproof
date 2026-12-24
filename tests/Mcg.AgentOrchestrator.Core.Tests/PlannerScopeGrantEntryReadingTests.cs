using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

public sealed class PlannerScopeGrantEntryReadingTests
{
    private const string IncidentScope = """
        ## Scope

        - `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalWorktreeTestBase.cs` (new)
        - `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalWorktreeTests.cs`
        - `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/FocusedEvidenceSiblingFamilyPrefilterTests.cs`
        - `src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceSiblingClassResolver.cs` (read-only reference; stays unchanged)
        """;

    [Xunit.Fact]
    public void F140f335_reads_only_the_two_listed_files()
    {
        const string line = """
            PLANNER_BRIEF_AMENDMENT: {"criterion_index":1,"kind":"scope_grant","defect":"Extracting the base breaks two committed tests outside Scope: a redirected-stream allow-list keyed on GoalWorktreeTests.cs for RunInvokeRepoGit and RunGitOutput, which move with the base, and two real-repository expansion-bound facts that require GoalWorktreeReducedFixtureTests to have more than 16 cross-file siblings.","evidence":"tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RedirectedStreamDrainSourceGuardTests.cs:16","proposed_text":"Add to Scope: tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RedirectedStreamDrainSourceGuardTests.cs (rename the two GoalWorktreeTests.cs allow-list entries to GoalWorktreeTestBase.cs in place, count unchanged) and tests/Mcg.AgentOrchestrator.Infrastructure.Tests/FocusedEvidenceSiblingExpansionBoundTests.cs (re-pin Decide_IncidentReplay_BoundsConcreteChangesAndPreservesAbstractChanges and Normalize_IncidentReplay_KeepsFourUnlessAbstractLayerChanged to the post-extraction outcome with no cross-file family)."}
            """;
        var lookups = new List<string>();
        var result = AgentOutputDirectives.ParseHumanInputRequest(line, AgentRole.Planner, name =>
        {
            lookups.Add(name);
            return name == "GoalWorktreeTests.cs" ? ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalWorktreeTests.cs"] : [];
        }, IncidentScope);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var text = Xunit.Assert.Single(result.Directives).AmendmentProposedText;
        using var document = JsonDocument.Parse(line["PLANNER_BRIEF_AMENDMENT: ".Length..]);
        Xunit.Assert.Equal(document.RootElement.GetProperty("proposed_text").GetString(), text);
        Xunit.Assert.Equal(new[]
        {
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RedirectedStreamDrainSourceGuardTests.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/FocusedEvidenceSiblingExpansionBoundTests.cs"
        }, Entries(text));
        Xunit.Assert.Empty(lookups);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Also add `tests/X.cs` to Scope.", "tests/X.cs")]
    [Xunit.InlineData("Also add to Scope: tests/X.cs (see Other.cs)", "tests/X.cs")]
    [Xunit.InlineData("- scope-notes.md", "scope-notes.md")]
    [Xunit.InlineData("add-ons/X.cs", "add-ons/X.cs")]
    [Xunit.InlineData("Scope - tests/X.cs", "tests/X.cs")]
    public void Grant_prefix_preserves_the_first_path(string proposal, string expected)
    {
        Xunit.Assert.Equal(expected, Xunit.Assert.Single(Entries(proposal)));
    }

    [Xunit.Theory]
    [Xunit.InlineData("(keeps NewRoot.md in sync)")]
    [Xunit.InlineData("for NewRoot.md and Other.cs")]
    [Xunit.InlineData("because NewRoot.md, Other.cs")]
    [Xunit.InlineData("— mirrors NewRoot.md")]
    public void Explanation_skips_declared_new_file(string explanation)
    {
        var result = Parse($"Add to Scope: tests/Unit/Focused.cs {explanation}.", "## Scope\n- `NewRoot.md` (new)");
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        Xunit.Assert.Equal("tests/Unit/Focused.cs", Xunit.Assert.Single(Entries(result.Directive!.AmendmentProposedText)));
    }

    [Xunit.Theory]
    [Xunit.InlineData("`NewRoot.md` (new)")]
    [Xunit.InlineData("./NewRoot.md (new)")]
    [Xunit.InlineData("NewRoot.md")]
    public void Declaration_resolves_before_lookup(string declaration)
    {
        const string proposal = "Add NewRoot.md and tests/Unit/Focused.cs to Scope.";
        var brief = $"## Scope\n- {declaration}\n## Other\n- Unrelated.md";
        var result = Parse(proposal, brief);
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        Xunit.Assert.Equal("Add ./NewRoot.md and tests/Unit/Focused.cs to Scope.", result.Directive!.AmendmentProposedText);
        Xunit.Assert.True(Parse(proposal).IsMalformed);
        Xunit.Assert.True(Parse(proposal, "## Scope\n- src/NewRoot.md").IsMalformed);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Add to Scope: tests/Known.cs and Missing.cs (needed for replay).", "Missing.cs (needed for replay).")]
    [Xunit.InlineData("Scope adds:\n- tests/Known.cs\n- Missing.cs - mirrors Other.cs", "Missing.cs - mirrors Other.cs")]
    public void Diagnostic_pairs_entry_with_its_item(string proposal, string item)
    {
        var result = Parse(proposal);
        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.Contains("Missing.cs: no tracked paths matched", result.Diagnostic);
        Xunit.Assert.Contains(item, result.Diagnostic);
        Xunit.Assert.DoesNotContain("tests/Known.cs", result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Add to Scope: `src/A/One.cs`, src/A/Two.cs (split from One.cs), `tests/B/Three.cs`, tests/B/Four.cs, ./Five.md, and tests/C/Six.cs.")]
    [Xunit.InlineData("Add these files to Scope:\n- src/A/One.cs\n- src/A/Two.cs\n- tests/B/Three.cs\n- tests/B/Four.cs - mirrors Three.cs\n- ./Five.md\n- tests/C/Six.cs")]
    public void Six_entries_keep_list_order(string proposal)
    {
        Xunit.Assert.Equal(new[] { "src/A/One.cs", "src/A/Two.cs", "tests/B/Three.cs", "tests/B/Four.cs", "./Five.md", "tests/C/Six.cs" },
            Entries(proposal));
    }

    [Xunit.Fact]
    public void A_declared_root_file_needs_no_index_and_an_explicit_root_path_stays_unambiguous()
    {
        var declared = AgentOutputDirectives.ParseHumanInputRequest(
            Line("Add NewRoot.md"), AgentRole.Planner, briefText: "## Scope\n- NewRoot.md (new)");
        Xunit.Assert.False(declared.IsMalformed, declared.Diagnostic);
        Xunit.Assert.Equal("Add ./NewRoot.md", declared.Directive!.AmendmentProposedText);
        var explicitPath = Parse("Add ./NewRoot.md", paths: ["NewRoot.md", "src/NewRoot.md"]);
        Xunit.Assert.False(explicitPath.IsMalformed, explicitPath.Diagnostic);
        Xunit.Assert.Equal("./NewRoot.md", Xunit.Assert.Single(Entries(explicitPath.Directive!.AmendmentProposedText)));
    }

    [Xunit.Fact]
    public void Root_spellings_share_identity_and_only_entries_are_rewritten()
    {
        var result = Parse("Add README.md (see README.md) and ./README.md", paths: ["README.md"]);
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var proposal = result.Directive!.AmendmentProposedText;
        Xunit.Assert.Equal("Add ./README.md (see README.md) and ./README.md", proposal);
        Xunit.Assert.Equal("README.md", Xunit.Assert.Single(PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(
            new(1, 0, proposal, PlannerBriefAmendmentKind.ScopeGrant))!));
    }

    private static IEnumerable<string> Entries(string? proposal) =>
        PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(new(1, 0, proposal, PlannerBriefAmendmentKind.ScopeGrant))!;

    private static HumanInputDirectiveParseResult Parse(string proposal, string? brief = null, string[]? paths = null) =>
        AgentOutputDirectives.ParseHumanInputRequest(Line(proposal), AgentRole.Planner, _ => paths ?? [], brief);

    private static string Line(string proposal) =>
        "PLANNER_BRIEF_AMENDMENT: " + JsonSerializer.Serialize(new
        {
            criterion_index = 1, kind = "scope_grant", defect = "Needs tests", evidence = "tests/Known.cs:1",
            proposed_text = proposal
        });
}
