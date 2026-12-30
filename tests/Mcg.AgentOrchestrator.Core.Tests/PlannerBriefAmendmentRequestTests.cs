using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

public sealed class PlannerBriefAmendmentRequestTests
{
    private const string Prefix = "PLANNER_BRIEF_AMENDMENT: ";
    private const string GrantBrief = """
        ## Acceptance Criteria
        - Preserve existing coverage.
        - Exercise both inputs.
        - Verify the result.
        - Assert two launches in every case.

        ## Scope
        - `tests/Example.Tests/AttributesChangeTests.cs`
        - `src/Example/Relauncher.cs`
        """;
    private const string DeclaredGrant = "Add `tests/Example.Tests/AttributesChangeTests.cs` to Scope.";
    private const string Rewrite = "The shared helper AssertAttributesChangeRelaunches takes an expectedDiffLaunches " +
        "parameter and its three callers pass 2, 2 and 1. Developer owns; Acceptance executes. TEST-VERIFIABLE.";

    private static HumanInputDirective ParseGrant(string proposed, string? fallback = null)
    {
        var payload = ValidPayload();
        payload["criterion_index"] = 4;
        payload["kind"] = "scope_grant";
        payload["proposed_text"] = proposed;
        if (fallback is null)
            payload.Remove("fallback_text");
        else
            payload["fallback_text"] = fallback;

        var result = AgentOutputDirectives.ParseHumanInputRequest(
            Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner, null, GrantBrief);
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        return Xunit.Assert.Single(result.Directives);
    }

    [Xunit.Fact]
    public void Parse_declared_only_scope_grant_with_fallback_criterion_rewrite_becomes_criterion_replacement()
    {
        var directive = ParseGrant(DeclaredGrant, Rewrite);

        Xunit.Assert.Equal(HumanWaitKind.PlannerBriefAmendment, directive.Kind);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(4, directive.AmendmentCriterionIndex);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
        Xunit.Assert.Contains("Converted from a scope grant", directive.Question);
        Xunit.Assert.Contains("every listed path was already in Scope", directive.Question);
    }

    [Xunit.Fact]
    public void Parse_declared_only_scope_grant_with_proposed_criterion_rewrite_becomes_criterion_replacement()
    {
        var directive = ParseGrant(DeclaredGrant + "\n" + Rewrite);

        Xunit.Assert.Equal(HumanWaitKind.PlannerBriefAmendment, directive.Kind);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(4, directive.AmendmentCriterionIndex);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_scope_grant_with_an_undeclared_path_and_a_fallback_rewrite_stays_a_scope_grant()
    {
        const string proposed = "Add `tests/Example.Tests/AttributesChangeTests.cs` and `src/New.cs` to Scope.";
        var directive = ParseGrant(proposed, Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, directive.AmendmentKind);
        Xunit.Assert.Equal(proposed, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_declared_only_scope_grant_without_rewrite_stays_a_scope_grant_and_meets_the_refusal()
    {
        var directive = ParseGrant(DeclaredGrant);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, directive.AmendmentKind);
        Xunit.Assert.Equal(DeclaredGrant, directive.AmendmentProposedText);
        var refusal = PlannerScopeGrantRecordCheck.Classify(GrantBrief,
            new PlannerBriefAmendmentPayload(4, 0, directive.AmendmentProposedText, directive.AmendmentKind));
        Xunit.Assert.Contains("already declared in Scope", refusal?.Text);
    }

    [Xunit.Theory]
    [Xunit.InlineData("This file is needed because the helper uses a shared fixture.")]
    [Xunit.InlineData("Developer owns; Acceptance executes.")]
    [Xunit.InlineData("## Acceptance Criteria")]
    [Xunit.InlineData("Needed for input/output coverage.")]
    [Xunit.InlineData("`tests/Example.Tests/AttributesChangeTests.cs`")]
    public void Parse_declared_grant_with_only_metadata_or_context_keeps_scope_grant(string context)
    {
        var directive = ParseGrant(DeclaredGrant, context);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, directive.AmendmentKind);
        Xunit.Assert.Equal(DeclaredGrant, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_declared_grant_with_proposed_scope_explanation_uses_fallback_rewrite()
    {
        var directive = ParseGrant(DeclaredGrant + "\nThis file is needed because the helper uses a shared fixture.", Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Parse_declared_grant_recognizes_behavior_without_ownership_and_prefers_proposed_text(bool proposed)
    {
        const string behavior = "The shared helper must accept expectedDiffLaunches and assert that launch count.";
        var directive = proposed
            ? ParseGrant(DeclaredGrant + "\n" + behavior, Rewrite)
            : ParseGrant(DeclaredGrant, behavior);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(behavior, directive.AmendmentProposedText);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Add to Scope:")]
    [Xunit.InlineData("Add these files to Scope:")]
    public void Parse_bulleted_grant_removes_the_heading_and_list(string heading)
    {
        var directive = ParseGrant(heading + "\n- `tests/Example.Tests/AttributesChangeTests.cs`\n" +
            "- `src/Example/Relauncher.cs`\n\n" + Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Theory]
    [Xunit.InlineData(". The helper in this file uses a shared fixture.")]
    [Xunit.InlineData("; the helper uses a shared fixture.")]
    [Xunit.InlineData(", as the helper uses a shared fixture.")]
    public void Parse_scope_reason_preserves_the_grant_or_defers_to_the_fallback(string reason)
    {
        var proposal = DeclaredGrant.TrimEnd('.') + reason;
        var grant = ParseGrant(proposal);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, grant.AmendmentKind);
        Xunit.Assert.Equal(proposal, grant.AmendmentProposedText);

        var replacement = ParseGrant(proposal, Rewrite);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, replacement.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, replacement.AmendmentProposedText);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Add `tests/Example.Tests/AttributesChangeTests.cs` (shared helper) to Scope.")]
    [Xunit.InlineData("Add to Scope:\n- `tests/Example.Tests/AttributesChangeTests.cs` (new)\n- `src/Example/Relauncher.cs` (new)")]
    [Xunit.InlineData("Add `src/Example/Relauncher.cs` (helper (shared)) to the Scope.")]
    public void Parse_declared_grant_removes_entry_notes_from_the_rewrite(string list)
    {
        var directive = ParseGrant(list + "\n" + Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- `tests/Example.Tests/AttributesChangeTests.cs` - shared helper")]
    [Xunit.InlineData("Add `tests/Example.Tests/AttributesChangeTests.cs` to Scope because the helper is shared.")]
    [Xunit.InlineData("Add `tests/Example.Tests/AttributesChangeTests.cs` to Scope for criterion 4.")]
    public void Parse_declared_grant_discards_the_grant_line_reason_before_the_rewrite(string grant)
    {
        var directive = ParseGrant(grant + "\n" + Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_declared_grant_preserves_a_rewrite_on_the_grant_line()
    {
        var directive = ParseGrant(DeclaredGrant + " " + Rewrite);

        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_bare_grant_resolving_to_a_declared_path_converts_the_rewrite()
    {
        var payload = ValidPayload();
        payload["criterion_index"] = 4;
        payload["kind"] = "scope_grant";
        payload["proposed_text"] = "Add `AttributesChangeTests.cs` to Scope.";
        payload["fallback_text"] = Rewrite;
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload),
            AgentRole.Planner, _ => ["tests/Example.Tests/AttributesChangeTests.cs"], GrantBrief);

        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, directive.AmendmentKind);
        Xunit.Assert.Equal(Rewrite, directive.AmendmentProposedText);
    }

    [Xunit.Fact]
    public void Parse_converted_grant_keeps_the_path_resolution_in_the_question()
    {
        var payload = ValidPayload();
        payload["criterion_index"] = 4;
        payload["kind"] = "scope_grant";
        payload["proposed_text"] = "Add `Relauncher.cs` to Scope.";
        payload["fallback_text"] = Rewrite;
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload),
            AgentRole.Planner, _ => ["src/Example/Relauncher.cs"], GrantBrief);

        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Contains("Scope entry Relauncher.cs resolved to src/Example/Relauncher.cs", directive.Question);
        Xunit.Assert.Contains("Converted from a scope grant", directive.Question);
    }

    private const string QuotedDirectoryProposal = "Add `src/Existing.cs` and `{0}` to Scope.";
    private const string BareDirectoryProposal = "Add `src/Existing.cs` and {0} to Scope.";
    private const string Evidence = """
        PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"parser-tests","availability":"post-implementation","owner":"acceptance-gate","needed":"passing parser tests","reason":"implementation must exist first","tests":["PlannerBriefAmendmentRequestTests"]}
        """;

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Parse_valid_amendment_returns_only_one_typed_amendment(bool withEvidence)
    {
        var output = Amendment();
        if (withEvidence)
            output += "\n" + Evidence + "\n" + Evidence.Replace("parser-tests", "replay-tests");

        var result = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Same(directive, result.Directive);
        Xunit.Assert.Equal(HumanWaitKind.PlannerBriefAmendment, directive.Kind);
        Xunit.Assert.Equal(1, directive.AmendmentCriterionIndex);
        Xunit.Assert.Null(directive.PlannerEvidence);
        Xunit.Assert.Equal(0, result.EvidenceLineCount);
        Xunit.Assert.Contains("criterion 1", directive.Question);
        Xunit.Assert.Contains("Defect: Existing regression contradicts the criterion.", directive.Question);
        Xunit.Assert.Contains("Evidence: tests/ExistingTests.cs:12", directive.Question);
        Xunit.Assert.Contains("Proposed text: Preserve the existing behavior.", directive.Question);
        Xunit.Assert.Contains("Fallback: Narrow the criterion.", directive.Question);
        Xunit.Assert.False(string.IsNullOrWhiteSpace(directive.BlockerFingerprint));
    }

    [Xunit.Theory]
    [Xunit.InlineData("scope_grant", "Add `BareTests.cs` and OtherTests.cs to Scope.", true)]
    [Xunit.InlineData("criterion_replacement", "Criterion 1 unchanged. Scope adds `BareTests.cs` and OtherTests.cs.", true)]
    [Xunit.InlineData("scope_grant", "Add `tests/BareTests.cs` to Scope.", false)]
    [Xunit.InlineData("scope_grant", "Add `./BareTests.cs` to Scope.", false)]
    [Xunit.InlineData("scope_grant", @"Add tests\BareTests.cs to Scope.", false)]
    public void Parse_scope_only_amendment_requires_full_paths(string kind, string proposal, bool malformed)
    {
        var payload = ValidPayload();
        payload["kind"] = kind;
        payload["proposed_text"] = proposal;

        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner);

        Xunit.Assert.Equal(malformed, result.IsMalformed);
        if (malformed)
        {
            Xunit.Assert.Equal("Malformed PLANNER_BRIEF_AMENDMENT: proposed_text lists Scope entries without a directory " +
                "(BareTests.cs, OtherTests.cs); restate each as a full repository-relative path or prefix a root-level file with ./.",
                result.Diagnostic);
            Xunit.Assert.Null(result.Directive);
            Xunit.Assert.Empty(result.Directives);
        }
        else
        {
            var directive = Xunit.Assert.Single(result.Directives);
            Xunit.Assert.Equal(proposal, directive.AmendmentProposedText);
            Xunit.Assert.DoesNotContain(" resolved to ", directive.Question);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("scope_grant", "Add OtherTests.cs and `OtherTests.cs` to Scope.",
        "Add tests/Unit/OtherTests.cs and `tests/Unit/OtherTests.cs` to Scope.")]
    [Xunit.InlineData("criterion_replacement", "Criterion 1 unchanged. Scope adds `OtherTests.cs`.",
        "Criterion 1 unchanged. Scope adds `tests/Unit/OtherTests.cs`.")]
    public void Parse_bare_scope_entry_with_one_tracked_match_resolves_to_full_path(
        string kind, string proposal, string rewritten)
    {
        const string path = "tests/Unit/OtherTests.cs";
        var payload = ValidPayload();
        payload["kind"] = kind;
        payload["proposed_text"] = proposal;
        var names = new List<string>();
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner,
            filename =>
            {
                names.Add(filename);
                return [path];
            });

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Equal(rewritten, directive.AmendmentProposedText);
        Xunit.Assert.Equal("OtherTests.cs", Xunit.Assert.Single(names));
        var questionLines = directive.Question.Split(Environment.NewLine);
        Xunit.Assert.Contains($"Proposed text: {rewritten}", questionLines);
        Xunit.Assert.Equal("Scope entry OtherTests.cs resolved to " + path,
            Xunit.Assert.Single(questionLines, line => line.StartsWith("Scope entry ", StringComparison.Ordinal)));
    }

    [Xunit.Theory]
    [Xunit.InlineData("scope_grant", "Add tests/OtherTests.cs for View.FocusDecisions and Scene.CreateAsync.",
        PlannerBriefAmendmentKind.ScopeGrant)]
    [Xunit.InlineData("criterion_replacement", "Criterion 1 unchanged. Scope adds View.FocusDecisions, Scene.CreateAsync, and tests/OtherTests.cs.",
        PlannerBriefAmendmentKind.CriterionReplacement)]
    public void Parse_code_symbols_in_prose_are_not_scope_entries(
        string kind, string proposal, PlannerBriefAmendmentKind amendmentKind)
    {
        var payload = ValidPayload();
        payload["kind"] = kind;
        payload["proposed_text"] = proposal;
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Equal(proposal, directive.AmendmentProposedText);
        var entries = PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(new(1, 0, directive.AmendmentProposedText, amendmentKind));
        Xunit.Assert.NotNull(entries);
        Xunit.Assert.Equal("tests/OtherTests.cs", Xunit.Assert.Single(entries));
    }

    [Xunit.Theory]
    [Xunit.InlineData("MissingTests.cs", "no tracked paths matched", new string[0])]
    [Xunit.InlineData("OtherTests.cs", "matches tests/OtherTests.cs, tests/Unit/OtherTests.cs",
        new[] { "tests/Unit/OtherTests.cs", "tests/OtherTests.cs" })]
    [Xunit.InlineData("UnavailableTests.cs", "tracked-file listing unavailable", null)]
    public void Parse_bare_scope_entry_with_zero_or_several_tracked_matches_stays_malformed(
        string filename, string diagnostic, string[]? paths)
    {
        var payload = ValidPayload();
        payload["kind"] = "scope_grant";
        payload["proposed_text"] = $"Add {filename} to Scope.";

        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner,
            entry =>
            {
                Xunit.Assert.Equal(filename, entry);
                return paths;
            });

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.Contains($"{filename}: {diagnostic}", result.Diagnostic);
        Xunit.Assert.Null(result.Directive);
        Xunit.Assert.Empty(result.Directives);
    }

    public static IEnumerable<object?[]> InvalidFields()
    {
        foreach (var field in new[] { "criterion_index", "defect", "evidence", "proposed_text" })
            foreach (var value in new[] { null, "null", "\"\"", "\"   \"", "true", "{}", "[]" })
                yield return [field, value];
        foreach (var value in new[] { "0", "-1", "\"1\"", "1.5", "2147483648" })
            yield return ["criterion_index", value];
        foreach (var field in new[] { "defect", "evidence", "proposed_text", "fallback_text" })
            yield return [field, "42"];
        foreach (var value in new[] { "\"File.cs\"", "\"File.cs:0\"", "\"File.cs:-1\"", "\":12\"", "\" :12\"", "\"File.cs:line\"" })
            yield return ["evidence", value];
    }

    [Xunit.Theory]
    [Xunit.MemberData(nameof(InvalidFields))]
    public void Parse_invalid_field_returns_a_named_malformed_diagnostic(string field, string? json)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment(field, json), AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.StartsWith("Malformed PLANNER_BRIEF_AMENDMENT:", result.Diagnostic);
        Xunit.Assert.Contains(field, result.Diagnostic);
        Xunit.Assert.Null(result.Directive);
        Xunit.Assert.Empty(result.Directives);
    }

    [Xunit.Theory]
    [Xunit.InlineData(null)]
    [Xunit.InlineData("null")]
    [Xunit.InlineData("\"\"")]
    [Xunit.InlineData("\"   \"")]
    public void Parse_optional_fallback_accepts_absence_and_reports_it(string? json)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment("fallback_text", json), AgentRole.Planner);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        Xunit.Assert.Contains("Fallback: No fallback supplied.", Xunit.Assert.Single(result.Directives).Question);
    }

    [Xunit.Fact]
    public void Parse_windows_path_and_unknown_properties_preserves_only_named_fields()
    {
        var payload = ValidPayload();
        payload["evidence"] = @"C:\repo\File.cs:12";
        payload["goal_id"] = "untrusted-goal";
        payload["task_id"] = "untrusted-task";
        payload["brief_version"] = 99;
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + JsonSerializer.Serialize(payload), AgentRole.Planner);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        var directive = Xunit.Assert.Single(result.Directives);
        Xunit.Assert.Contains(@"Evidence: C:\repo\File.cs:12", directive.Question);
        Xunit.Assert.DoesNotContain("untrusted", directive.Question);
        Xunit.Assert.Equal(ParseDirective(Amendment()).BlockerFingerprint, directive.BlockerFingerprint);
    }

    [Xunit.Theory]
    [Xunit.InlineData("[]")]
    [Xunit.InlineData("null")]
    [Xunit.InlineData("true")]
    [Xunit.InlineData("not-json")]
    [Xunit.InlineData("{} trailing text")]
    public void Parse_invalid_payload_is_malformed(string payload)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Prefix + payload, AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.StartsWith("Malformed PLANNER_BRIEF_AMENDMENT:", result.Diagnostic);
    }

    [Xunit.Fact]
    public void Parse_duplicate_amendments_and_conflicting_questions_are_malformed()
    {
        var multiple = AgentOutputDirectives.ParseHumanInputRequest(Amendment() + "\n" + Amendment(), AgentRole.Planner);
        var conflict = AgentOutputDirectives.ParseHumanInputRequest(Amendment() + "\nHUMAN_INPUT: Another question?", AgentRole.Planner);
        var ambiguity = AgentOutputDirectives.ParseHumanInputRequest(
            Amendment() + "\nHUMAN_INPUT: Another question?\n" + Evidence, AgentRole.Planner);

        Xunit.Assert.True(multiple.IsMalformed);
        Xunit.Assert.Contains("criterion_index 1", multiple.Diagnostic);
        Xunit.Assert.Empty(multiple.Directives);
        Xunit.Assert.True(conflict.IsMalformed);
        Xunit.Assert.Contains("conflicts", conflict.Diagnostic);
        Xunit.Assert.Equal("Malformed PLANNER_EVIDENCE_REQUEST: substantive HUMAN_INPUT and Planner evidence are ambiguous; use evidence lines for every requirement.", ambiguity.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Parse_distinct_amendments_preserves_source_order(bool withEvidence)
    {
        var output = Amendment() + "\n" + Amendment("criterion_index", "2");
        if (withEvidence) output += "\n" + Evidence;
        var result = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        Xunit.Assert.Null(result.Directive);
        Xunit.Assert.Equal(2, result.Directives.Count);
        Xunit.Assert.Contains("criterion 1", result.Directives[0].Question);
        Xunit.Assert.Contains("criterion 2", result.Directives[1].Question);
        Xunit.Assert.NotEqual(result.Directives[0].QuestionFingerprint, result.Directives[1].QuestionFingerprint);
        Xunit.Assert.Equal(0, result.EvidenceLineCount);
        var reversed = AgentOutputDirectives.ParseHumanInputRequest(
            Amendment("criterion_index", "2") + "\n" + Amendment(), AgentRole.Planner);
        Xunit.Assert.Equal(result.Directives.Reverse(), reversed.Directives);
    }

    [Xunit.Fact]
    public void Parse_nonadjacent_duplicates_names_first_repeated_index()
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(string.Join("\n",
            Amendment("criterion_index", "2"), Amendment(),
            Amendment("criterion_index", "2"), Amendment()), AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.Contains("criterion_index 2", result.Diagnostic);
        Xunit.Assert.Null(result.Directive);
        Xunit.Assert.Empty(result.Directives);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Parse_invalid_line_rejects_entire_batch(bool invalidFirst)
    {
        var invalid = Amendment("criterion_index", "0");
        var result = AgentOutputDirectives.ParseHumanInputRequest(invalidFirst
            ? invalid + "\n" + Amendment() : Amendment() + "\n" + invalid, AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.Equal("Malformed PLANNER_BRIEF_AMENDMENT: criterion_index must be a positive 1-based integer.", result.Diagnostic);
        Xunit.Assert.Empty(result.Directives);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Parse_plural_amendments_rejects_substantive_human_input(bool withEvidence)
    {
        var output = Amendment() + "\n" + Amendment("criterion_index", "2") +
            "\nHUMAN_INPUT: Another question?";
        if (withEvidence) output += "\n" + Evidence;

        var result = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.Empty(result.Directives);
        Xunit.Assert.Contains(withEvidence ? "ambiguous" : "conflicts", result.Diagnostic);
    }

    [Xunit.Fact]
    public void Parse_single_amendment_preserves_fixed_question_and_fingerprint()
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment(), AgentRole.Planner);
        var directive = Xunit.Assert.Single(result.Directives);

        Xunit.Assert.Equal(string.Join(Environment.NewLine,
            "Planner brief amendment requested for criterion 1.",
            "Defect: Existing regression contradicts the criterion.",
            "Evidence: tests/ExistingTests.cs:12",
            "Proposed text: Preserve the existing behavior.",
            "Fallback: Narrow the criterion.",
            "What is the ruling on this criterion amendment?"), directive.Question);
        const string fingerprint = "1497d45de3bb529ccacf7fa5fbff408f5b76b455cfe4f0a53bef162c1946df5d";
        Xunit.Assert.Equal(fingerprint, directive.QuestionFingerprint);
        Xunit.Assert.Equal(fingerprint, directive.BlockerFingerprint);
        Xunit.Assert.Same(directive, result.Directive);
        Xunit.Assert.Equal(HumanWaitKind.PlannerBriefAmendment, directive.Kind);
        Xunit.Assert.Equal(1, directive.AmendmentCriterionIndex);
        Xunit.Assert.Equal(0, result.EvidenceLineCount);
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("tests/OwnerConsole", QuotedDirectoryProposal)]
    [Xunit.InlineData("tests/OwnerConsole.Tests/", QuotedDirectoryProposal)]
    [Xunit.InlineData(@"tests\OwnerConsole.Tests\", QuotedDirectoryProposal)]
    [Xunit.InlineData("tests/OwnerConsole.", QuotedDirectoryProposal)]
    [Xunit.InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/", BareDirectoryProposal)]
    [Xunit.InlineData(@"tests\OwnerConsole.Tests\", BareDirectoryProposal)]
    [Xunit.InlineData("tests/OwnerConsole.Tests/Fixtures", BareDirectoryProposal)]
    [Xunit.InlineData("tests/OwnerConsole.Tests.", BareDirectoryProposal)]
    [Xunit.InlineData("tests/OwnerConsole.Tests/", "Add these files to Scope: {0} and `tests/New.cs`")]
    public void Dispatch_batch_rejects_directory_before_recording_any_amendment(string directory, string proposalFormat)
    {
        var (kernel, _, planner) = RecordDispatchBatch(string.Format(CultureInfo.InvariantCulture, proposalFormat, directory));

        var reason = Xunit.Assert.IsType<string>(planner.LastVerification?.OrchestratorFailureReason);
        Xunit.Assert.StartsWith("Planner,", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains(directory, reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("List each file as a repository-relative path", reason, StringComparison.Ordinal);
        Xunit.Assert.Equal(WorkTaskStatus.Failed, planner.Status);
        Xunit.Assert.Empty(kernel.HumanInputRequests);
    }

    [Xunit.Theory]
    [Xunit.InlineData("tests/Existing.cs")]
    [Xunit.InlineData("extensions/Build+Pack.cs")]
    public void Dispatch_batch_rejects_a_grant_of_only_declared_paths_before_recording_any_amendment(string barePath)
    {
        var (kernel, _, planner) = RecordDispatchBatch($@"Add `./src\Existing.cs` and `{barePath}` to Scope.");

        var reason = Xunit.Assert.IsType<string>(planner.LastVerification?.OrchestratorFailureReason);
        Xunit.Assert.StartsWith("Planner,", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("already declared in Scope", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("src/Existing.cs", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains(barePath, reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("criterion replacement", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("lists at least one path not yet in Scope", reason, StringComparison.Ordinal);
        Xunit.Assert.Equal(WorkTaskStatus.Failed, planner.Status);
        Xunit.Assert.Empty(kernel.HumanInputRequests);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Add `src/Existing.cs` and tests/New.cs to Scope.")]
    [Xunit.InlineData("Add `tests/New.cs` to Scope for input/output coverage.")]
    [Xunit.InlineData("Add these files to Scope: tests/New.cs and `src/Existing.cs` for input/output coverage.")]
    [Xunit.InlineData("Scope adds\n- tests/New.cs.")]
    [Xunit.InlineData("Scope adds\ntests/New.cs.")]
    public void Dispatch_batch_records_both_a_scope_grant_with_a_new_file_and_a_criterion_replacement(string proposal)
    {
        var (kernel, goal, planner) = RecordDispatchBatch(proposal);

        var requests = kernel.GetPendingHumanInput(goal.Id);
        Xunit.Assert.Equal(2, requests.Count);
        Xunit.Assert.All(requests, request => Xunit.Assert.False(request.IsCompleted));
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement,
            Xunit.Assert.Single(requests, request => request.Amendment?.CriterionIndex == 1).Amendment!.Kind);
        Xunit.Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant,
            Xunit.Assert.Single(requests, request => request.Amendment?.CriterionIndex == 2).Amendment!.Kind);
        Xunit.Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Planner) RecordDispatchBatch(string proposedScope)
    {
        const string brief = """
            # Verify Planner amendment recording

            ## Acceptance Criteria
            1. Preserve behavior.
            2. Verify recording.

            ## Scope
            - `src/Existing.cs`
            - tests/Existing.cs
            - extensions/Build+Pack.cs
            Out of scope
            - `tests/New.cs`
            """;
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation", AgentRole.Planner);
        var goal = kernel.CreateGoal(brief, [planner]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var now = DateTimeOffset.UtcNow;
        var dispatch = new TaskDispatchRecord("fixture", "plan", ".", now);
        kernel.RecordTaskDispatch(goal.Id, planner.Id, dispatch);
        var grant = ValidPayload();
        grant["criterion_index"] = 2;
        grant["kind"] = "scope_grant";
        grant["proposed_text"] = proposedScope;
        var output = Amendment() + "\n" + Prefix + JsonSerializer.Serialize(grant);
        var batch = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
        Xunit.Assert.False(batch.IsMalformed, batch.Diagnostic);
        Xunit.Assert.Equal(2, batch.Directives.Count);
        var verification = new TaskVerificationRecord(dispatch.Command, dispatch.WorkingDirectory, 0, output, "", now);

        Xunit.Assert.True(PlannerAmendmentBatchRecorder.TryHandleDispatch(kernel, goal, planner, batch, verification, 1));
        return (kernel, goal, planner);
    }

    [Xunit.Fact]
    public async Task Api_round_records_each_amendment_as_an_independent_question()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation", AgentRole.Planner);
        var goal = kernel.CreateGoal("Amend independent criteria", [planner]);
        var agents = DefaultAgents();
        kernel.ActivateGoal(goal.Id, agents);
        var provider = new AmendmentProvider(Amendment() + "\n" + Amendment("criterion_index", "2"));
        var runner = new AgentTaskRunner(kernel, agents, new InMemoryModelProviderRegistry([provider]));

        await runner.RunAsync(goal.Id, planner.Id, TestContext.Current.CancellationToken);

        var pending = kernel.GetPendingBlockingHumanInput(goal.Id);
        Xunit.Assert.Equal(2, pending.Count);
        Xunit.Assert.Equal(2, pending.Select(item => item.QuestionFingerprint).Distinct().Count());
        Xunit.Assert.All(pending, item => Xunit.Assert.Equal(HumanWaitKind.PlannerBriefAmendment, item.Kind));
        Xunit.Assert.Equal(new[] { 1, 2 }, pending.Select(item => item.Amendment!.CriterionIndex).Order());
        Xunit.Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        Xunit.Assert.NotEqual(GoalStatus.Failed, goal.Status);
    }

    private sealed class AmendmentProvider(string output) : IModelProvider
    {
        public string ProviderName => "OpenAI";
        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ModelResponse(output, new ModelUsage(1, 1), "stop"));
    }

    [Xunit.Fact]
    public void Legacy_amendment_replay_keeps_unanswered_sibling_waiting()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation", AgentRole.Planner);
        var goal = kernel.CreateGoal("Replay retained amendment directives", [planner]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var output = Amendment() + "\n" + Amendment("criterion_index", "2");
        // Retained results from before typed amendments carry SpecClarification directives.
        var directives = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner).Directives
            .Select(item => item with { Kind = HumanWaitKind.SpecClarification, AmendmentCriterionIndex = null })
            .ToArray();
        Xunit.Assert.True(PlannerAmendmentBatchRecorder.Record(kernel, goal, planner, directives,
            output, workerResultPresent: true, completedRound: 1, workerResultReference: "original-round"));
        var requests = kernel.GetPendingBlockingHumanInput(goal.Id);
        Xunit.Assert.Equal(2, requests.Count);
        var answered = requests.Single(item => item.Question.Contains("criterion 2", StringComparison.Ordinal));
        var sibling = requests.Single(item => item.Id != answered.Id);
        kernel.SubmitHumanInput(answered.Id, "Keep the criterion unchanged.");

        Xunit.Assert.True(PlannerAmendmentBatchRecorder.Record(kernel, goal, planner, directives,
            output, workerResultPresent: true, completedRound: 2, workerResultReference: "replayed-round"));

        Xunit.Assert.Equal(sibling.Id, Xunit.Assert.Single(kernel.GetPendingBlockingHumanInput(goal.Id)).Id);
        Xunit.Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        Xunit.Assert.Equal(GoalStatus.WaitingForHuman, goal.Status);
        Xunit.Assert.DoesNotContain(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed);
        Xunit.Assert.Equal(2, goal.Timeline.Count(item => item.Kind == ProgressKind.HumanInputRequested));
    }

    [Xunit.Theory]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: not-json")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: none\n" + Evidence)]
    public void Parse_amendment_does_not_bypass_invalid_evidence(string evidence)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(Amendment() + "\n" + evidence, AgentRole.Planner);

        Xunit.Assert.True(result.IsMalformed);
        Xunit.Assert.StartsWith("Malformed PLANNER_EVIDENCE_REQUEST:", result.Diagnostic);
    }

    [Xunit.Fact]
    public void Parse_none_sentinels_wrapper_and_receipt_boundary_keep_existing_behavior()
    {
        var expected = ParseDirective(Amendment());
        var none = AgentOutputDirectives.ParseHumanInputRequest(
            "HUMAN_INPUT: none\n" + Amendment() + "\nPLANNER_EVIDENCE_REQUEST: none", AgentRole.Planner);
        var receipt = AgentOutputDirectives.ParseHumanInputRequest(
            "<!-- MCG_DURABLE_PLANNER_PLAN:BEGIN -->\n" + Amendment(), AgentRole.Planner);

        Xunit.Assert.Equal(expected, none.Directive);
        Xunit.Assert.Equal(expected.Question, AgentOutputDirectives.TryParseHumanInputRequest(Amendment()));
        Xunit.Assert.Equal(expected.Question, AgentOutputDirectives.TryParseHumanInputRequest(
            Amendment() + "\n" + Evidence + "\n" + Evidence.Replace("parser-tests", "replay-tests")));
        Xunit.Assert.Null(AgentOutputDirectives.TryParseHumanInputRequest(
            Evidence + "\n" + Evidence.Replace("parser-tests", "replay-tests")));
        Xunit.Assert.Null(receipt.Directive);
        Xunit.Assert.False(receipt.IsMalformed);
    }

    [Xunit.Fact]
    public void Fingerprint_uses_only_normalized_criterion_and_defect()
    {
        var original = ParseDirective(Amendment());
        var expected = original.BlockerFingerprint;
        Xunit.Assert.Equal(expected, original.QuestionFingerprint);
        foreach (var output in new[]
        {
            Amendment("evidence", "\"other.cs:99\""),
            Amendment("proposed_text", "\"Different proposal.\""),
            Amendment("fallback_text", null),
            Amendment("defect", "\" EXISTING   regression contradicts the CRITERION. \"")
        })
            Xunit.Assert.Equal(expected, ParseDirective(output).QuestionFingerprint);
        Xunit.Assert.Equal(expected, ParseDirective(Amendment("evidence", "\"other.cs:99\"")).BlockerFingerprint);
        Xunit.Assert.Equal(expected, ParseDirective(Amendment("proposed_text", "\"Different proposal.\"")).BlockerFingerprint);
        Xunit.Assert.Equal(expected, ParseDirective(Amendment("fallback_text", null)).BlockerFingerprint);
        Xunit.Assert.Equal(expected, ParseDirective(Amendment("defect", "\" EXISTING   regression contradicts the CRITERION. \"")).BlockerFingerprint);
        Xunit.Assert.NotEqual(expected, ParseDirective(Amendment("defect", "\"Different defect.\"")).BlockerFingerprint);
        Xunit.Assert.NotEqual(expected, ParseDirective(Amendment("criterion_index", "2")).BlockerFingerprint);
    }

    [Xunit.Fact]
    public void Planner_template_names_amendment_contract_and_ruling_lifecycle()
    {
        var template = AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)[0];
        foreach (var fragment in new[] { "PLANNER_BRIEF_AMENDMENT:", "criterion_index (1-based)", "defect", "evidence (path:line)",
                     "proposed_text", "optional fallback_text", "report the amendment in blockers", "re-emit evidence lines after the ruling", "only the owner question",
                     "line per criterion that needs amending", "at most one per criterion" })
            Xunit.Assert.Contains(fragment, template);
    }

    private static HumanInputDirective ParseDirective(string output)
    {
        var result = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
        Xunit.Assert.False(result.IsMalformed, result.Diagnostic);
        return Xunit.Assert.Single(result.Directives);
    }

    private static Dictionary<string, object?> ValidPayload() => new()
    {
        ["criterion_index"] = 1,
        ["defect"] = "Existing regression contradicts the criterion.",
        ["evidence"] = "tests/ExistingTests.cs:12",
        ["proposed_text"] = "Preserve the existing behavior.",
        ["fallback_text"] = "Narrow the criterion."
    };

    private static string Amendment(string? field = null, string? json = null)
    {
        var payload = ValidPayload();
        if (field is not null)
        {
            if (json is null) payload.Remove(field);
            else payload[field] = JsonSerializer.Deserialize<JsonElement>(json);
        }
        return Prefix + JsonSerializer.Serialize(payload);
    }
}
