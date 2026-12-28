using Mcg.AgentOrchestrator.Core;

public sealed class AgentOutputDirectivesTests
{
    [Fact]
    public void FindingMarkerRequiresTheDeliveredHostDirective()
    {
        var kernel = new AgentOrchestratorKernel();
        var reviewer = new TaskSpec(TaskId.New(), "Review the candidate", AgentRole.Reviewer);
        var markerText = "class_id:none|dispositive-misclassification";
        var goal = kernel.CreateGoal("Review a compatibility change mentioning " + markerText, [reviewer]);
        var source = kernel.BuildTaskBriefSource(goal.Id, reviewer.Id);
        var prompt = source.ProjectLegacyMarkedTextV1();
        var directive = Assert.Single(AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line => line.StartsWith("findings:", StringComparison.Ordinal));
        Assert.Contains(markerText, directive, StringComparison.Ordinal);
        Assert.Contains("Reviewer findings require class_id", directive, StringComparison.Ordinal);
        Assert.Equal(1, AgentOutputDirectives.GetFindingContractVersion(source, prompt));

        var contentWithoutDirective = prompt.Content.Replace(directive, "", StringComparison.Ordinal);
        Assert.Contains(markerText, contentWithoutDirective, StringComparison.Ordinal);
        Assert.Null(AgentOutputDirectives.GetFindingContractVersion(source, prompt with { Content = contentWithoutDirective }));

        var contentOnlySource = source with
        {
            Segments =
            [
                TaskBriefSegment.Fixed(["## Instructions", "Review the candidate"]),
                TaskBriefSegment.Fixed(["## Prior output", directive])
            ]
        };
        Assert.Null(AgentOutputDirectives.GetFindingContractVersion(contentOnlySource,
            contentOnlySource.ProjectLegacyMarkedTextV1()));
    }

    [Xunit.Fact(DisplayName = "WorkerResultTemplate_requires_structured_tests_and_blockers_tokens")]
    public void WorkerResultTemplateRequiresStructuredTestsAndBlockersTokens()
    {
        Assert.Contains("tests: <pass|fail|not-run|deferred|inconclusive - token first, then current-round evidence>", AgentOutputDirectives.WorkerResultTemplateLines);
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLines,
            line => line.Contains("premise-invalid - fact and evidence", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line => line.Contains("evidence_request?:{selections:[{test_project,test_class}]}", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Tester),
            line => line.Contains("evidence_request?:{selections:[{test_project,test_class}]}", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line =>
                line.StartsWith("findings:", StringComparison.Ordinal) &&
                line.Contains("severity:blocking|advisory", StringComparison.Ordinal) &&
                line.Contains("severity is required", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line => line.StartsWith("touched_anchors:", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line => line.StartsWith("criteria_verdicts:", StringComparison.Ordinal));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line =>
                line.StartsWith("findings:", StringComparison.Ordinal) &&
                line.Contains("category:spec-compliance|spec-defect|correctness", StringComparison.Ordinal) &&
                line.Contains("|acceptance-owned", StringComparison.Ordinal));
        Assert.Contains(
            "criteria_verdicts",
            AgentOutputDirectives.RequiredWorkerResultFieldNamesForRole(AgentRole.Reviewer));
        Assert.Contains(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer),
            line =>
                line.StartsWith("blockers:", StringComparison.Ordinal) &&
                line.Contains("none - token first when verdict is pass", StringComparison.Ordinal) &&
                line.Contains("semicolon-delimited token", StringComparison.Ordinal) &&
                line.Contains("file:line", StringComparison.Ordinal) &&
                line.Contains("violated acceptance criterion", StringComparison.Ordinal) &&
                line.Contains("blank is invalid", StringComparison.Ordinal) &&
                line.Contains("advisory findings belong only in findings", StringComparison.Ordinal));
        Assert.Contains(
            "With none, use `verdict: pass` and `blockers: none`; advisories belong only in `findings`",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Reviewer),
            StringComparison.Ordinal);
        Assert.Contains(
            "With none, use `verdict: pass` and `blockers: none`; advisories belong only in `findings`",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Reviewer, TaskComplexity.Simple),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "requires `needs-work` or `fail`",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Reviewer),
            StringComparison.Ordinal);
        foreach (var role in new[]
                 {
                     AgentRole.Researcher,
                     AgentRole.Planner,
                     AgentRole.Developer,
                     AgentRole.Tester,
                     AgentRole.Reviewer
                 })
        {
            Assert.Contains(
                AgentOutputDirectives.WorkerResultTemplateLinesForRole(role),
                line => line.StartsWith("skills:", StringComparison.Ordinal));
            Assert.Contains("skills", AgentOutputDirectives.RequiredWorkerResultFieldNamesForRole(role));
        }
    }

    [Xunit.Fact(DisplayName = "Reviewer_requirements_order_spec_before_quality_within_budget")]
    public void ReviewerRequirementsOrderSpecBeforeQualityWithinBudget()
    {
        const int preChangeComplexChars = 3156;
        const int preChangeCompactChars = 2346;
        var complex = SdlcRolePromptRequirements.BuildPlainText(AgentRole.Reviewer);
        var compact = SdlcRolePromptRequirements.BuildPlainText(AgentRole.Reviewer, TaskComplexity.Simple);

        Assert.True(
            complex.IndexOf("### 1. Spec compliance", StringComparison.Ordinal) <
            complex.IndexOf("### 2. Code quality", StringComparison.Ordinal));
        Assert.True(
            compact.IndexOf("### 1. Spec compliance", StringComparison.Ordinal) <
            compact.IndexOf("### 2. Code quality", StringComparison.Ordinal));
        Assert.Contains(
            "not-verifiable with file+line or concrete task evidence",
            complex,
            StringComparison.Ordinal);
        Assert.Contains(
            "zero-based `criterion_index` values (0..N-1), with exactly one entry for every criterion",
            complex,
            StringComparison.Ordinal);
        Assert.Contains(
            "zero-based `criterion_index` values (0..N-1), exactly one per criterion",
            compact,
            StringComparison.Ordinal);
        Assert.DoesNotContain("not-verifiable-from-diff", complex, StringComparison.Ordinal);
        Assert.DoesNotContain("not-verifiable-from-diff", compact, StringComparison.Ordinal);
        const string attestationInstructionStart = "End needs-work verdict prose";
        const string exactAttestationInstruction =
            "End needs-work verdict prose with this exact standalone line immediately before WORKER_RESULT: `no other blocking findings exist in this diff`. Keep it outside `blockers`.";
        foreach (var requirements in new[] { complex, compact })
        {
            Assert.Contains("Emit exactly one `findings` entry per OPEN_ACTIVE_RECHECK stable_id", requirements, StringComparison.Ordinal);
            Assert.Contains("Narrative does not update the ledger; omission leaves it open", requirements, StringComparison.Ordinal);
            Assert.Contains("complete candidate diff supplied for the current round", requirements, StringComparison.Ordinal);
            Assert.Contains("enumerate every blocking finding", requirements, StringComparison.Ordinal);
            Assert.Contains("file:line", requirements, StringComparison.Ordinal);
            Assert.Contains("severity `blocking`", requirements, StringComparison.Ordinal);
            Assert.Contains("violated acceptance criterion", requirements, StringComparison.Ordinal);
            var attestationRequirement = Assert.Single(
                requirements.Split(Environment.NewLine),
                line => line.Contains(attestationInstructionStart, StringComparison.Ordinal));
            Assert.Equal(
                exactAttestationInstruction,
                attestationRequirement[attestationRequirement.IndexOf(attestationInstructionStart, StringComparison.Ordinal)..]);
            Assert.Contains("REVIEW DEFECT", requirements, StringComparison.Ordinal);
            Assert.Contains("demonstrably present in an earlier reviewed complete candidate diff", requirements, StringComparison.Ordinal);
            Assert.Contains("violated criterion index, normalized file path, line/region, then stable_id", requirements, StringComparison.Ordinal);
            Assert.DoesNotContain("Use only `Core.Tests`", requirements, StringComparison.Ordinal);
            Assert.Contains(
                "Use a test project from `config/acceptance-manifest.json` by label, file name, or path",
                requirements,
                StringComparison.Ordinal);
        }
        Assert.True(
            complex.Length <= SdlcRolePromptRequirements.ReviewerComplexRequirementsMaxChars,
            $"Complex Reviewer requirements grew from {preChangeComplexChars} to {complex.Length} chars.");
        Assert.True(
            compact.Length <= SdlcRolePromptRequirements.ReviewerCompactRequirementsMaxChars,
            $"Compact Reviewer requirements grew from {preChangeCompactChars} to {compact.Length} chars.");
    }

    [Xunit.Fact(DisplayName = "Role_requirements_define_canonical_inconclusive_and_premise_invalid_results")]
    public void RoleRequirementsDefineCanonicalInconclusiveAndPremiseInvalidResults()
    {
        foreach (var role in new[] { AgentRole.Developer, AgentRole.Tester })
        {
            foreach (var complexity in new[] { TaskComplexity.Simple, TaskComplexity.Complex })
            {
                Assert.Contains("blockers: premise-invalid - <fact and evidence>",
                    SdlcRolePromptRequirements.BuildPlainText(role, complexity), StringComparison.Ordinal);
            }
            var directive = string.Join("\n", AgentOutputDirectives.WorkerResultTemplateLinesForRole(role));
            Assert.DoesNotContain("Planner/Researcher only", directive, StringComparison.Ordinal);
            Assert.Contains("Planner/Researcher/Developer/Tester", directive, StringComparison.Ordinal);
        }
        Assert.Contains(
            "tests: inconclusive - <current-round evidence>",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
            StringComparison.Ordinal);
        Assert.Contains(
            "blockers: none",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple),
            StringComparison.Ordinal);
        Assert.Contains(
            "blockers: premise-invalid - <fact and evidence>",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Planner),
            StringComparison.Ordinal);
        Assert.Contains(
            "blockers: premise-invalid - <fact and evidence>",
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Researcher, TaskComplexity.Simple),
            StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void TesterRequirementsUseManagedRunnerMethodSymbolsNotDisplayText()
    {
        foreach (var requirements in new[]
                 {
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple)
                 })
        {
            Assert.Contains("Name~Method-symbol", requirements, StringComparison.Ordinal);
            Assert.Contains("reject DisplayName text", requirements, StringComparison.Ordinal);
            Assert.DoesNotContain("DisplayName~Method", requirements, StringComparison.Ordinal);
        }
    }

    [Xunit.Fact(DisplayName = "Tester_requirements_consume_matching_receipts_before_requesting_a_run")]
    public void TesterRequirementsConsumeMatchingReceiptsBeforeRequestingARun()
    {
        foreach (var requirements in new[]
                 {
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple)
                 })
        {
            Assert.Contains("RECEIPT-FIRST", requirements, StringComparison.Ordinal);
            Assert.Contains("PRIMARY PATH", requirements, StringComparison.Ordinal);
            Assert.True(
                requirements.IndexOf("RECEIPT-FIRST", StringComparison.Ordinal) <
                requirements.IndexOf("PRIMARY PATH", StringComparison.Ordinal));
            var receiptFirst = Assert.Single(
                requirements.Split(Environment.NewLine),
                line => line.StartsWith("- RECEIPT-FIRST:", StringComparison.Ordinal));
            Assert.Contains("candidate", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("proven equivalent worktree/dispatch", receiptFirst, StringComparison.Ordinal);
            Assert.Contains("`test_project`/`test_class`", receiptFirst, StringComparison.Ordinal);
            Assert.Contains("cite", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("covered", receiptFirst, StringComparison.Ordinal);
            Assert.Contains("missing", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stale", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("mismatched", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unreadable", receiptFirst, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unproven", receiptFirst, StringComparison.Ordinal);
            Assert.Contains("stale narrative", receiptFirst, StringComparison.Ordinal);
        }
    }

    [Xunit.Fact(DisplayName = "Tester_compact_requirements_stay_within_prompt_budget")]
    public void TesterCompactRequirementsStayWithinPromptBudget()
    {
        var compact = SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple);

        Assert.True(
            compact.Length <= SdlcRolePromptRequirements.TesterCompactRequirementsMaxChars,
            $"Compact Tester requirements grew to {compact.Length} chars.");
    }

    [Xunit.Fact(DisplayName = "Tester_requirements_reject_unsupported_observation_change_pretexts_after_matching_timeout")]
    public void TesterRequirementsRejectUnsupportedObservationChangePretextsAfterMatchingTimeout()
    {
        foreach (var requirements in new[]
                 {
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple)
                 })
        {
            Assert.Contains("timeout/killed/no-results", requirements, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("inconclusive, not a pass", requirements, StringComparison.Ordinal);
            Assert.Contains("candidate", requirements, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("`test_project`", requirements, StringComparison.Ordinal);
            Assert.Contains("`test_class`", requirements, StringComparison.Ordinal);
            Assert.Contains("selection", requirements, StringComparison.Ordinal);
            Assert.Contains("only `test_project` and `test_class` define that selection", requirements, StringComparison.Ordinal);
            Assert.Contains("unsupported fields", requirements, StringComparison.Ordinal);
            Assert.Contains("cosmetic selector differences", requirements, StringComparison.Ordinal);
            Assert.Contains("full-gate/operator/acceptance", requirements, StringComparison.Ordinal);
            Assert.Contains("deadline", requirements, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cause", requirements, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Xunit.Fact(DisplayName = "Researcher_requirements_lead_with_stdout_only_no_plan_file_contract")]
    public void ResearcherRequirementsLeadWithStdoutOnlyNoPlanFileContract()
    {
        const string requirement = "- Stdout is the only channel the orchestrator reads: print the complete research artifact as your final message. Never write a plan file or any other file, and never reply with only a summary or a file path.";

        foreach (var requirements in new[]
                 {
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Researcher),
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Researcher, TaskComplexity.Simple)
                 })
        {
            var lines = requirements.Split(Environment.NewLine);
            Assert.Equal("## Researcher Requirements", lines[0]);
            Assert.Equal(requirement, lines[1]);
            Assert.Contains(requirement, requirements, StringComparison.Ordinal);
        }
    }

    [Xunit.Fact(DisplayName = "Developer_requirements_always_require_failure_evidence_before_editing")]
    public void DeveloperRequirementsAlwaysRequireFailureEvidenceBeforeEditing()
    {
        const string requirement = "Do not run tests. The conductor runs focused tests.";

        Assert.Contains(requirement, SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer), StringComparison.Ordinal);
        Assert.Contains(
            requirement,
            SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer, TaskComplexity.Simple),
            StringComparison.Ordinal);
        foreach (var role in new[] { AgentRole.Planner, AgentRole.Researcher, AgentRole.Tester, AgentRole.Reviewer })
        {
            Assert.DoesNotContain(requirement, SdlcRolePromptRequirements.BuildPlainText(role), StringComparison.Ordinal);
            Assert.DoesNotContain(
                requirement,
                SdlcRolePromptRequirements.BuildPlainText(role, TaskComplexity.Simple),
                StringComparison.Ordinal);
        }
    }

    [Xunit.Fact(DisplayName = "Tester_requirements_lock_the_pending_execution_evidence_distinction")]
    public void TesterRequirementsLockThePendingExecutionEvidenceDistinction()
    {
        // The worker reads this bullet at the point of decision, so the guidance must name the same
        // wire states the classifier emits into the brief. A renamed state that only moves in one of
        // the two places leaves the Tester reading a token no brief will ever carry.
        var pending = FindingEvidenceExecutionClassifier.ToWireValue(FindingEvidenceExecutionState.PendingExecution);
        var executed = FindingEvidenceExecutionClassifier.ToWireValue(FindingEvidenceExecutionState.ExecutedOnCandidate);
        var noneRequested = FindingEvidenceExecutionClassifier.ToWireValue(FindingEvidenceExecutionState.NoneRequested);

        foreach (var requirements in new[]
                 {
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
                     SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester, TaskComplexity.Simple)
                 })
        {
            var bullet = Assert.Single(
                requirements.Split(Environment.NewLine),
                line => line.Contains("evidence_index", StringComparison.Ordinal));
            Assert.Contains("MUST carry `evidence_request`", bullet, StringComparison.Ordinal);
            Assert.Contains($"`state={pending}`", bullet, StringComparison.Ordinal);
            Assert.Contains("is NOT a pass", bullet, StringComparison.Ordinal);
            Assert.Contains($"`state={executed}`", bullet, StringComparison.Ordinal);
            Assert.Contains("`candidate_sha`", bullet, StringComparison.Ordinal);
            Assert.Contains("Never call the source correct", bullet, StringComparison.Ordinal);
            // The brief renders evidence_index only for a finding that carries a request, so the
            // guidance must not send the worker looking for a state no brief can ever print.
            Assert.DoesNotContain($"state={noneRequested}", bullet, StringComparison.Ordinal);
        }

        // Negative control: roles that never emit evidence_request are not given the execution-state
        // vocabulary, so the distinction stays with the role that decides on it.
        foreach (var role in new[] { AgentRole.Planner, AgentRole.Researcher, AgentRole.Developer })
        {
            Assert.DoesNotContain(
                "evidence_index",
                SdlcRolePromptRequirements.BuildPlainText(role),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "evidence_index",
                SdlcRolePromptRequirements.BuildPlainText(role, TaskComplexity.Simple),
                StringComparison.Ordinal);
        }
    }

    [Xunit.Theory(DisplayName = "TryParseHumanInputRequest_ignores_explicit_no_input_directives")]
    [Xunit.InlineData("Human input: none")]
    [Xunit.InlineData("Human input: no")]
    [Xunit.InlineData("Human input: not needed")]
    [Xunit.InlineData("Human input: not needed.")]
    [Xunit.InlineData("Human input: no input needed.")]
    [Xunit.InlineData("HUMAN_INPUT: none")]
    public void TryParseHumanInputRequestIgnoresExplicitNoInputDirectives(string output)
    {
        Assert.True(AgentOutputDirectives.TryParseHumanInputRequest(output) is null);
    }

    [Xunit.Theory(DisplayName = "TryParseHumanInputRequest_reads_real_human_input_directives")]
    [Xunit.InlineData("HUMAN_INPUT: Which branch should I modify?", "Which branch should I modify?")]
    [Xunit.InlineData("Implemented setup.\nHUMAN_INPUT: Which test command should run?", "Which test command should run?")]
    [Xunit.InlineData("Human input: Which API should I inspect?", "Which API should I inspect?")]
    public void TryParseHumanInputRequestReadsRealHumanInputDirectives(string output, string expected)
    {
        Assert.Equal(expected, AgentOutputDirectives.TryParseHumanInputRequest(output));
    }

    [Xunit.Fact]
    public void ParseHumanInputRequestKeepsPlannerQuestionBesideEvidence()
    {
        var parsed = AgentOutputDirectives.ParseHumanInputRequest("""
            HUMAN_INPUT: Should criterion 1 change?
            PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"receipt","availability":"retrievable","store":"goal-events","needed":"stdout","reason":"inaccessible"}
            """, AgentRole.Planner);

        Assert.False(parsed.IsMalformed, parsed.Diagnostic);
        Assert.Null(parsed.Directive);
        Assert.Equal(1, parsed.EvidenceLineCount);
        Assert.Collection(parsed.Directives,
            question =>
            {
                Assert.Equal("Should criterion 1 change?", question.Question);
                Assert.Null(question.PlannerEvidence);
            },
            evidence => Assert.Equal("receipt", evidence.PlannerEvidence?.EvidenceKey));
    }

    [Xunit.Fact]
    public void ParseHumanInputRequestRejectsDeveloperQuestionBesideEvidence()
    {
        var parsed = AgentOutputDirectives.ParseHumanInputRequest("""
            HUMAN_INPUT: Should criterion 1 change?
            PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"receipt","availability":"retrievable","store":"goal-events","needed":"stdout","reason":"inaccessible"}
            """, AgentRole.Developer);

        Assert.True(parsed.IsMalformed);
        Assert.Empty(parsed.Directives);
        Assert.Equal("PLANNER_EVIDENCE_REQUEST is valid only for the Planner role", parsed.Diagnostic);
    }

    [Xunit.Fact]
    public void ParseHumanInputRequestClassifiesRetrievablePlannerEvidenceAndUsesStableFingerprint()
    {
        const string first =
            "PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":2,\"evidence_key\":\"third-round-receipt\",\"availability\":\"retrievable\",\"store\":\".orchestrator/goal-events/<goal>.jsonl\",\"needed\":\"timestamp and classifier receipt\",\"reason\":\"worker cannot read orchestrator state\"}";
        const string wordingVariant =
            "PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":2,\"evidence_key\":\"third-round-receipt\",\"availability\":\"retrievable\",\"store\":\"event store\",\"needed\":\"the original stdout\",\"reason\":\"not packaged\"}";

        var parsed = AgentOutputDirectives.ParseHumanInputRequest(first, AgentRole.Planner);
        var variant = AgentOutputDirectives.ParseHumanInputRequest(wordingVariant, AgentRole.Planner);

        Assert.False(parsed.IsMalformed);
        Assert.Contains("Availability: retrievable", parsed.Directive!.Question, StringComparison.Ordinal);
        Assert.Contains(".orchestrator/goal-events/<goal>.jsonl", parsed.Directive.Question, StringComparison.Ordinal);
        Assert.Equal(parsed.Directive.QuestionFingerprint, variant.Directive!.QuestionFingerprint);
    }

    [Xunit.Fact]
    public void ParseHumanInputRequestClassifiesPostImplementationPlannerEvidenceWithOwner()
    {
        const string output =
            "PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":4,\"evidence_key\":\"live-crash-rehearsal\",\"availability\":\"post-implementation\",\"owner\":\"operator\",\"needed\":\"live and stopped two-process observation\",\"reason\":\"the candidate must exist before the observation can run\"}";

        var parsed = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Assert.False(parsed.IsMalformed, parsed.Diagnostic);
        Assert.NotNull(parsed.Directive);
        Assert.Equal("ProspectiveAcceptanceEvidence", parsed.Directive.Kind.ToString());
        Assert.Equal("operator", parsed.Directive.EvidenceOwner);
        Assert.Contains("Owner: operator", parsed.Directive.Question, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ParseHumanInputRequestKeepsNeverRecordedEvidenceAsBlockingPrerequisite()
    {
        const string output =
            "PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":2,\"evidence_key\":\"missing-decision\",\"availability\":\"never-recorded\",\"needed\":\"the selected data contract\",\"reason\":\"the choice was never recorded\"}";

        var parsed = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Assert.False(parsed.IsMalformed, parsed.Diagnostic);
        Assert.Equal(HumanWaitKind.PlannerPrerequisiteEvidence, parsed.Directive!.Kind);
        Assert.Contains("Availability: never-recorded", parsed.Directive.Question, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":1,\"evidence_key\":\"receipt\",\"availability\":\"retrievable\",\"needed\":\"stdout\",\"reason\":\"inaccessible\"}")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":1,\"evidence_key\":\"receipt\",\"availability\":\"never-recorded\",\"store\":\"somewhere\",\"needed\":\"stdout\",\"reason\":\"absent\"}")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":1,\"evidence_key\":\"receipt\",\"availability\":\"never-recorded\",\"store\":\"\",\"needed\":\"stdout\",\"reason\":\"absent\"}")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":1,\"evidence_key\":\"receipt\",\"availability\":\"post-implementation\",\"needed\":\"live observation\",\"reason\":\"candidate required\"}")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: {\"criterion_index\":1,\"evidence_key\":\"receipt\",\"availability\":\"post-implementation\",\"owner\":\"operator\",\"store\":\"somewhere\",\"needed\":\"live observation\",\"reason\":\"candidate required\"}")]
    [Xunit.InlineData("PLANNER_EVIDENCE_REQUEST: not-json")]
    public void ParseHumanInputRequestRejectsMalformedPlannerEvidence(string output)
    {
        var parsed = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);

        Assert.True(parsed.IsMalformed);
        Assert.Null(parsed.Directive);
        Assert.StartsWith("Malformed PLANNER_EVIDENCE_REQUEST:", parsed.Diagnostic, StringComparison.Ordinal);
    }
}
