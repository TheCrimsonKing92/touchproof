using Mcg.AgentOrchestrator.Core;

public sealed class AgentOutputDirectivesPlannerLineRulesTests
{
    [Xunit.Fact]
    public void PlannerDirectiveStatesMappingLineLayoutRules()
    {
        var directive = PlannerDirective();

        Xunit.Assert.Contains("Example: `1. disposition=planned; plan=<one sentence>`. Use bare criterion number", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("bare criterion number followed by a period", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("non-empty one-sentence summary on that same line", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("detail bullets that follow must not begin with a digit and a period", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("concrete repository-relative file, never a wildcard pattern", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("`git ls-files <path>`", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("unless it is marked as a new file", directive, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void PlannerDirectiveStatesCitationDecisionProcedure(bool fileAccess)
    {
        var context = fileAccess ? Directory.CreateTempSubdirectory("planner-rules-") : null;
        try
        {
            var directive = AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner, context?.FullName)[0];
            const string citationRule = "Cited repository paths must exist unless explicitly marked as a new file to create.";
            if (context is not null)
            {
                WorkerStandingRules.WriteContextArtifact(AgentRole.Planner, context.FullName);
                Xunit.Assert.Contains($"Read {WorkerStandingRules.PlannerContextFileName}", directive, StringComparison.Ordinal);
                Xunit.Assert.DoesNotContain(citationRule, directive, StringComparison.Ordinal);
                directive = File.ReadAllText(Path.Combine(context.FullName, WorkerStandingRules.PlannerContextFileName));
                Xunit.Assert.Contains("Repeat `PLANNER_EVIDENCE_REQUEST:` JSON-object lines", directive, StringComparison.Ordinal);
            }

            Xunit.Assert.Contains(
                "Example `src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteOrchestratorStateRepository.AttentionReads.cs:43`.",
                directive, StringComparison.Ordinal);
            Xunit.Assert.Contains("Describe a runtime output, a file name pattern, or a conventional path this repository lacks in prose, not in backticks.", directive, StringComparison.Ordinal);
            Xunit.Assert.Contains(citationRule, directive, StringComparison.Ordinal);
            Xunit.Assert.Contains("Cite each path as a backticked concrete repository-relative file, never a wildcard pattern. Verify each cited path with `git ls-files <path>` before finishing, unless it is marked as a new file.", directive, StringComparison.Ordinal);
            Xunit.Assert.Contains(NewFileCitationMarkerRule.ExemplarLine, directive, StringComparison.Ordinal);
            Xunit.Assert.Contains("One marker per path covers every later mention of that same resolved path anywhere in the plan.", directive, StringComparison.Ordinal);
            Xunit.Assert.DoesNotContain("A marker applies only to the single citation it is adjacent to", directive, StringComparison.Ordinal);
        }
        finally
        {
            context?.Delete(recursive: true);
        }
    }

    [Xunit.Fact]
    public void PlannerEvidenceLinesDescribeExecutionOwnership()
    {
        var directive = PlannerDirective();
        Xunit.Assert.Contains("for Acceptance gate/Operator only", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("skip workers", directive, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("per criterion_index/evidence_key", directive, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void PlannerDirectiveRetainsRequiredPlanAndEvidenceRules()
    {
        var directive = PlannerDirective();
        string[] requiredFragments =
        [
            "Planner: print the complete decision-changing plan in stdout before WORKER_RESULT; stdout is authoritative. ",
            "Artifacts are optional fallbacks if stdout parsing fails; a summary or private model-home file path alone is invalid. ",
            "Use these exact substantive headings: ## Premise validity; ## Acceptance criteria mapping; ## Target seams and symbols; ",
            "## Ownership and lifecycle; ## External and edge contracts; ## New files; ## Integration seams; ## Verification commands and classes; ## Risks and stop conditions. ",
            "Map every numbered acceptance criterion, and state valid/invalid premise evidence, backticked file/symbol citations, the owner/lifecycle decision, external and unhappy-path contracts, integration sequence, ",
            "For every criterion mapping use `disposition=planned; plan=<mapping>` or `disposition=undecidable; would-settle=<evidence>; required-source=<producer/store>; unavailable-because=<reason>`. ",
            "An undecidable criterion does not block other criteria and requires `blockers: none` when no operator action is needed. ",
            "Repeat `PLANNER_EVIDENCE_REQUEST:` JSON-object lines for Acceptance gate/Operator only; skip workers (≤16 lines/65536 UTF-8 bytes). ",
            "Mix historical/future Acceptance/Operator items; none only alone; no substantive HUMAN_INPUT. ",
            "Each object requires criterion_index, evidence_key, availability, needed, and reason; needed is a non-empty string naming the evidence, never true or false. ",
            "Unreadable store: availability=retrievable plus store. Never-recorded: prefer undecidable; operator action requires availability=never-recorded, no store. ",
            "Prerequisites block now; future obligations: availability=post-implementation plus owner, no store, never claim execution. ",
            "Gate tests: owner=acceptance-gate; non-empty tests array of class, exact rows or Class.Method " +
            "(use method if any arg >50 chars, trimmed in xUnit row names). " +
            "Selectorless acceptance: authorized explicit answer; Operator checks stay independent. ",
            "Host alone binds goal/task/dispatch brief version. Invalid batch/identity conflicts or out-of-range criteria reject all; fix diagnostics and replan. ",
            "backticked verification commands with TEST-VERIFIABLE or REAL-WORLD-DEPENDENT, and explicit stop conditions. ",
            "Cited repository paths must exist unless explicitly marked as a new file to create. ",
            "Mark a new file with the exact token `(new file)` or `— new file` immediately after its backticked path, ",
            "or use `— new` followed by up to three descriptive words and an artifact-kind noun (`store`, `class`, `record`, `interface`, `test`, `fixture`, `script`, `document`, or `receipt`) that ends the clause. ",
            "The descriptive form must end at a period, semicolon, or the end of the line. Alternatively, use the words 'new file', 'create', or 'add' within 24 characters before the path containing no other backtick. ",
            "To cite a symbol, use a double colon such as `Path/File.cs::SymbolName`, or `Path/File.cs:123`, or `Path/File.cs#L12`; ",
            "a single colon before a symbol name is not recognised and the whole string is then treated as a file path that does not exist.",
        ];

        foreach (var fragment in requiredFragments)
        {
            Xunit.Assert.Contains(fragment, directive, StringComparison.Ordinal);
        }
        Xunit.Assert.DoesNotContain("emit exactly one", directive, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("cargo", "test identities exactly as the test runner reports them, such as crate::module_path::test_name, keeping every :: separator")]
    [Xunit.InlineData("npm", "test identities exactly as the test runner reports them, such as test_file::test_name, keeping the :: separator")]
    public void PlannerDirective_DeclaredStack_RetainsGateTestsSentence(string command, string expectedForm)
    {
        var directive = AgentOutputDirectives.WorkerResultTemplateLinesForRole(
            AgentRole.Planner, stack: ProjectStack.Declared, testCheckCommands: [command])[0];

        Xunit.Assert.Contains("Gate tests: owner=acceptance-gate; non-empty tests array of " + expectedForm +
            ". Selectorless acceptance: authorized explicit answer; Operator checks stay independent. ",
            directive, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void OtherRoleDirectiveBranchesMatchHead()
    {
        string[] developerAtHead =
        [
            "Developer: set `assigned_scope_complete` to `true` only when your assigned implementation is complete; `false` requests bounded revision and excludes later Acceptance/operator evidence.",
            "Developer: if the build host returned a queue deadline, a compile deadline or an apparatus failure and printed no compiler error, that is not a code blocker; finish the edits, put the host message and invocation id in `commands`, keep `blockers: none`, and set `assigned_scope_complete` from the edits alone; the conductor then builds the candidate.",
            AgentOutputDirectives.WorkerWriteDenialGuidance,
            "WORKER_RESULT:",
            "files: <comma-separated changed files or none>",
            "commands: <commands run or none>",
            "tests: <pass|fail|not-run|deferred|inconclusive - token first, then current-round evidence>",
            "commit: <commit sha or none>",
            "blockers: <none|premise-invalid - fact and evidence (Planner/Researcher/Developer/Tester)|exact-blocker - token first; blank is invalid; put deferred-verification notes in tests>",
            "assigned_scope_complete: <true|false>",
            "criteria_self_check: <one-line JSON array, one entry per refined criterion: {criterion_index,status:proven|not-owned|unmet,evidence}; zero-based like criteria_verdicts; evidence <=200 chars: proven=test class.method + why its assertion fails without this round's change, not-owned=named owner role, unmet=missing work; whole field <3500 chars; [] when no refined criteria>",
            "reach_check: <optional one-line JSON array of {symbol,reference,disposition}; max 100 entries and 32768 UTF-8 bytes; [] allowed; omit and explain in report prose if still over the limits>",
            "model_fit: <provider/model - adequate|overkill|underpowered - task shape - reason>",
            "skills: <selected skills used or none>",
            "confidence: <high|medium|low>",
            "END_WORKER_RESULT",
        ];
        string[] researcherAtHead =
        [
            "Researcher: print the complete evidence-backed research artifact in stdout before WORKER_RESULT. Use these exact substantive headings: ## Current source findings; ## Prior goal evidence; ## Upstream capabilities; ## Likely seams and risks. A summary or provider-private path alone is invalid.",
            "WORKER_RESULT:",
            "files: <comma-separated changed files or none>",
            "commands: <commands run or none>",
            "tests: <pass|fail|not-run|deferred|inconclusive - token first, then current-round evidence>",
            "commit: <commit sha or none>",
            "blockers: <none|premise-invalid - fact and evidence (Planner/Researcher/Developer/Tester)|exact-blocker - token first; blank is invalid; put deferred-verification notes in tests>",
            "citations: <repository files, docs, or evidence sources used>",
            "model_fit: <provider/model - adequate|overkill|underpowered - task shape - reason>",
            "skills: <selected skills used or none>",
            "confidence: <high|medium|low>",
            "END_WORKER_RESULT",
        ];
        string[] reviewerAtHead =
        [
            "WORKER_RESULT:",
            "files: <comma-separated changed files or none>",
            "commands: <commands run or none>",
            "tests: <pass|fail|not-run|deferred|inconclusive - token first, then current-round evidence>",
            "commit: <commit sha or none>",
            "blockers: <none - token first when verdict is pass; otherwise one complete semicolon-delimited token per open blocking finding, each with file:line, severity blocking, and a violated acceptance criterion; no literal semicolons inside a token; blank is invalid; advisory findings belong only in findings>",
            "findings: <one-line JSON array of {stable_id,state:open|resolved,severity:blocking|advisory,class_id:none|dispositive-misclassification,category:spec-compliance|spec-defect|correctness|test-evidence|test-coverage|code-quality|operator-owned|acceptance-owned,location:{file,region,hunk?},description,evidence_request?:{selections:[{test_project,test_class}]}}; severity is required; Reviewer findings require class_id and a registered blocking class cannot be advisory; open blocking test-evidence requires evidence_request for Tester and Reviewer; [] when none>",
            "touched_anchors: <one-line JSON array of {file,region,hunk?} for prior finding anchors touched by this round's diff; [] when none>",
            "criteria_verdicts: <one-line JSON array of {criterion_index,verdict:met|not-met|not-verifiable,evidence}; [] when the goal has no refined acceptance criteria>",
            "verdict: <pass|needs-work|fail>",
            "model_fit: <provider/model - adequate|overkill|underpowered - task shape - reason>",
            "skills: <selected skills used or none>",
            "confidence: <high|medium|low>",
            "END_WORKER_RESULT",
        ];

        Xunit.Assert.Equal(developerAtHead, AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Developer));
        Xunit.Assert.Equal(researcherAtHead, AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Researcher));
        Xunit.Assert.Equal(reviewerAtHead, AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Reviewer));
    }

    private static string PlannerDirective() =>
        Xunit.Assert.Single(
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)
                .Where(line => line.StartsWith("Planner:", StringComparison.Ordinal)));
}
