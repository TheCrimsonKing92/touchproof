using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

public sealed class PlannerScopeOnlyAmendmentAcceptTests : CliCommandTestBase
{
    private const string GrantedPath = "tests/ScopedAnswer.cs";
    private const string OtherPath = "tests/Other.cs";
    private const string QuotedDirectoryProposal = "Add `{0}` and `src/Existing.cs` to Scope.";
    private const string BareDirectoryProposal = "Add {0} and `src/Existing.cs` to Scope.";
    private const string Purpose = "Cover the scoped answer";
    private const string Ownership = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string ShortScopeNote =
        "Unchanged criterion text; scope additionally authorizes a minimal edit to `tests/ScopedAnswer.cs`.";
    private const string LongScopeNote =
        "Unchanged criterion text; scope additionally authorizes a minimal edit to `tests/ScopedAnswer.cs` to cover the " +
        "operator answer and verify the existing brief version, its original criteria, the recorded amendment disposition, " +
        "and the checkout state visible to the worker after the grant.";
    private const string Brief = """
        # Verify Planner amendment answers

        ## Acceptance Criteria

        1. Verify that a Planner amendment answer flows through the operator command, records the authoritative disposition, preserves the declared acceptance criteria exactly as they were written, and makes the granted checkout file available to the worker.
           Preserve this continuation line too.
        2. Verify the focused behavior.

        ## Scope

        - `src/Existing.cs` — Existing implementation
        """;
    private const string OwnedBrief = """
        # Verify Planner amendment answers

        ## Acceptance Criteria

        1. Verify that accepting a Planner amendment records the proposed criterion in the authoritative brief and returns the Planner to assigned work. Developer owns; Acceptance executes. TEST-VERIFIABLE.
        2. Verify the focused behavior. Developer owns; Acceptance executes. TEST-VERIFIABLE.

        ## Scope

        - `src/Existing.cs` — Existing implementation
        """;

    [Theory]
    [InlineData("tests/OwnerConsole", QuotedDirectoryProposal)]
    [InlineData("tests/OwnerConsole.Tests/", QuotedDirectoryProposal)]
    [InlineData(@"tests\OwnerConsole.Tests\", QuotedDirectoryProposal)]
    [InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/", BareDirectoryProposal)]
    [InlineData(@"tests\OwnerConsole.Tests\", BareDirectoryProposal)]
    [InlineData("tests/OwnerConsole.Tests/Fixtures", BareDirectoryProposal)]
    [InlineData("tests/OwnerConsole.Tests.", BareDirectoryProposal)]
    [InlineData("tests/OwnerConsole.Tests/", "Add these files to Scope: {0} and `tests/New.cs`")]
    public void Recording_a_directory_scope_grant_rejects_it_without_creating_a_request(string directory, string proposalFormat)
    {
        var reason = RecordRejectedScopeGrant(OwnedBrief, string.Format(CultureInfo.InvariantCulture, proposalFormat, directory));

        Assert.StartsWith("Planner,", reason, StringComparison.Ordinal);
        Assert.Contains(directory, reason, StringComparison.Ordinal);
        Assert.Contains("List each file as a repository-relative path", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tests/Existing.cs")]
    [InlineData("extensions/Build+Pack.cs")]
    public void Recording_a_scope_grant_for_only_declared_paths_rejects_it_without_creating_a_request(string barePath)
    {
        var brief = OwnedBrief + $"\n- {barePath}";
        var reason = RecordRejectedScopeGrant(brief, $@"Add `./src\Existing.cs` and `{barePath}` to Scope.");

        Assert.StartsWith("Planner,", reason, StringComparison.Ordinal);
        Assert.Contains("already declared in Scope", reason, StringComparison.Ordinal);
        Assert.Contains("src/Existing.cs", reason, StringComparison.Ordinal);
        Assert.Contains(barePath, reason, StringComparison.Ordinal);
        Assert.Contains("criterion replacement", reason, StringComparison.Ordinal);
        Assert.Contains("lists at least one path not yet in Scope", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Recording_a_scope_grant_with_a_uniquely_tracked_bare_name_records_the_resolved_path()
    {
        var (kernel, planner) = DispatchScopeGrant(OwnedBrief, "Add FocusedTests.cs to Scope.",
            ["tests/Unit/FocusedTests.cs"]);

        Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        var request = Assert.Single(kernel.HumanInputRequests);
        Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
        Assert.Equal("Add tests/Unit/FocusedTests.cs to Scope.", request.Amendment!.ProposedText);
        Assert.Contains("Scope entry FocusedTests.cs resolved to tests/Unit/FocusedTests.cs",
            request.Question.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("Missing.cs", "no tracked paths matched", new string[0])]
    [InlineData("Dup.cs", "matches tests/A/Dup.cs, tests/B/Dup.cs", new[] { "tests/B/Dup.cs", "tests/A/Dup.cs" })]
    public void Recording_a_scope_grant_with_an_unresolved_bare_name_rejects_it_without_creating_a_request(
        string entry, string candidateDetail, string[] trackedFiles)
    {
        var reason = RecordRejectedScopeGrant(OwnedBrief, $"Add {entry} to Scope.", trackedFiles);

        Assert.StartsWith("Planner,", reason, StringComparison.Ordinal);
        Assert.Contains("criterion 1", reason, StringComparison.Ordinal);
        Assert.Contains($"{entry}: {candidateDetail}", reason, StringComparison.Ordinal);
        Assert.Contains("full repository-relative path", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Recording_a_scope_grant_with_a_backslash_full_path_records_it()
    {
        const string proposal = @"Add tests\Unit\FocusedTests.cs to Scope.";
        var (kernel, planner) = DispatchScopeGrant(OwnedBrief, proposal, []);

        Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        var request = Assert.Single(kernel.HumanInputRequests);
        Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
        Assert.Equal(proposal, request.Amendment!.ProposedText);
        Assert.DoesNotContain("resolved to", request.Question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Add `src/Existing.cs` and `tests/ScopedAnswer.cs` to Scope.")]
    [InlineData("Add `tests/New.cs` to Scope for input/output coverage.")]
    [InlineData("Add these files to Scope: tests/New.cs and `src/Existing.cs` for input/output coverage.")]
    [InlineData("Scope adds\n- tests/New.cs.")]
    [InlineData("Scope adds\ntests/New.cs.")]
    public void Recording_a_scope_grant_with_a_new_file_and_a_criterion_replacement_leaves_each_request_open(string proposal)
    {
        const string declaredOnly = "Add `src/Existing.cs` to Scope.";
        using var grant = new AmendmentFixture(objective: OwnedBrief,
            proposedText: proposal, kind: "scope_grant");
        using var replacement = new AmendmentFixture(objective: OwnedBrief,
            proposedText: "Verify the authoritative amendment disposition. " + Ownership, kind: "criterion_replacement");

        Assert.False(grant.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, grant.Request.Amendment!.Kind);
        Assert.False(replacement.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, replacement.Request.Amendment!.Kind);
        Assert.Contains("already declared in Scope", RecordRejectedScopeGrant(OwnedBrief, declaredOnly), StringComparison.Ordinal);
    }

    [Fact]
    public void Recording_a_prose_scope_grant_returns_the_accepted_form_to_the_planner()
    {
        var (kernel, planner) = DispatchScopeGrant(OwnedBrief, ProseGrant, null);

        Assert.Empty(kernel.HumanInputRequests);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Equal(GoalStatus.Active, Assert.Single(kernel.Goals).Status);
        var feedback = Assert.IsType<AcceptedRetryFeedback>(planner.AcceptedRetryFeedback);
        Assert.Contains(FormatRefusal, feedback.Message, StringComparison.Ordinal);
        Assert.Contains("Criterion index: 1", feedback.Message, StringComparison.Ordinal);
        Assert.Contains("Kind: scope_grant", feedback.Message, StringComparison.Ordinal);
        Assert.Contains("Original proposed_text: " + ProseGrant, feedback.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recording_a_scope_grant_in_the_accepted_form_for_a_new_test_file_accepts_with_one_grant()
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief.ReplaceLineEndings("\r\n"),
            proposedText: $"Add `{GrantedPath}` to Scope for the focused answer coverage.", kind: "scope_grant");

        Assert.False(fixture.Request.IsCompleted);
        Assert.Equal(new[] { GrantedPath }, PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(fixture.Request.Amendment!));

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.True(fixture.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Contains($"- `{GrantedPath}` — {Purpose}", fixture.Goal.AuthoritativeBrief.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Recording_a_batch_with_a_prose_scope_grant_returns_the_batch_for_revision()
    {
        var (kernel, planner) = DispatchAmendments(OwnedBrief, null,
            ("criterion_replacement", "Verify the authoritative amendment disposition. " + Ownership),
            ("scope_grant", "Grant write scope in src/Existing.cs limited to the relabel guard at line 272."));

        Assert.Empty(kernel.HumanInputRequests);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Equal(GoalStatus.Active, Assert.Single(kernel.Goals).Status);
        var feedback = Assert.IsType<AcceptedRetryFeedback>(planner.AcceptedRetryFeedback);
        Assert.Contains("Criterion index: 2", feedback.Message, StringComparison.Ordinal);
        Assert.Contains(ProseGrant, feedback.Message, StringComparison.Ordinal);
        Assert.Contains("Planner, criterion 2: a scope_grant amendment requires proposed_text to begin with the file list, " +
            "for example: Add `path` to Scope. Put any bound or reason after the list or in a separate note. " +
            "File a change to criterion wording as kind criterion_replacement with a complete criterion that ends with its owner sentence.",
            feedback.Message, StringComparison.Ordinal);
    }

    private const string ProseGrant = "Grant write scope in src/Existing.cs limited to the relabel guard at line 272.";
    private const string FormatRefusal = "Planner, criterion 1: a scope_grant amendment requires proposed_text to begin with the file list, " +
        "for example: Add `path` to Scope. Put any bound or reason after the list or in a separate note. " +
        "File a change to criterion wording as kind criterion_replacement with a complete criterion that ends with its owner sentence.";

    [Fact]
    public void Repeated_format_refusal_opens_one_author_amendment_on_the_same_task()
    {
        var (kernel, planner) = DispatchScopeGrant(OwnedBrief, ProseGrant, null);
        var goal = Assert.Single(kernel.Goals);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        var now = DateTimeOffset.UtcNow;
        var dispatch = new TaskDispatchRecord("fixture", "plan", ".", now);
        kernel.RecordTaskDispatch(goal.Id, planner.Id, dispatch);
        var output = "PLANNER_BRIEF_AMENDMENT: " + JsonSerializer.Serialize(new
        {
            criterion_index = 1,
            defect = "Contradicts the regression.",
            evidence = "seed.txt:1",
            proposed_text = ProseGrant,
            kind = "scope_grant"
        });
        var batch = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
        var verification = new TaskVerificationRecord(dispatch.Command, dispatch.WorkingDirectory, 0, output, "", now);
        Assert.True(PlannerAmendmentBatchRecorder.TryHandleDispatch(kernel, goal, planner, batch, verification, 2));
        Assert.True(PlannerAmendmentBatchRecorder.TryHandleDispatch(kernel, goal, planner, batch, verification, 2));

        var request = Assert.Single(kernel.HumanInputRequests);
        Assert.False(request.IsCompleted);
        Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
        Assert.Equal(HumanWaitOwnerSeat.Author, HumanWaitKindRegistry.Get(request.Kind).Seat);
        Assert.Contains(FormatRefusal, request.Question, StringComparison.Ordinal);
        var amendment = Assert.IsType<PlannerBriefAmendmentPayload>(request.Amendment);
        Assert.Equal(1, amendment.CriterionIndex);
        Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, amendment.Kind);
        Assert.Equal(ProseGrant, amendment.ProposedText);
        Assert.Equal(GoalStatus.WaitingForHuman, goal.Status);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        Assert.Single(goal.Timeline, item => item.TaskId == planner.Id && item.Kind == ProgressKind.TaskRetried);
    }

    [Fact]
    public void Only_the_missing_file_list_is_a_format_refusal()
    {
        var refusal = PlannerScopeGrantRecordCheck.Classify(OwnedBrief, new(1, 1, ProseGrant, PlannerBriefAmendmentKind.ScopeGrant));
        Assert.True(refusal?.IsFormatOnly);
        Assert.Equal(FormatRefusal, refusal.Text);
        foreach (var proposal in new[] { "Add `tests/OwnerConsole` to Scope.", "Add `src/Existing.cs` to Scope." })
        {
            var substance = PlannerScopeGrantRecordCheck.Classify(OwnedBrief, new(1, 1, proposal, PlannerBriefAmendmentKind.ScopeGrant));
            Assert.False(substance?.IsFormatOnly);
            Assert.Equal(substance.Text, RecordRejectedScopeGrant(OwnedBrief, proposal));
        }
    }

    [Fact]
    public async Task All_listed_accept_adds_exactly_fifteen_paths_and_preserves_criterion_bytes()
    {
        var paths = Enumerable.Range(1, 15).Select(index => $"tests/Group{index % 3}/Focused{index}.cs").ToArray();
        var proposal = "Add these files to Scope:\n" + string.Join('\n', paths.Select(path => $"- `{path}`"));
        using var fixture = new AmendmentFixture(objective: OwnedBrief.ReplaceLineEndings("\r\n"),
            proposedText: proposal, kind: "scope_grant");
        var original = fixture.Goal.AuthoritativeBrief;
        var workspace = CreateRefinedWorkspace(fixture.Root);
        foreach (var path in paths)
            CreateGrantFile(workspace, path);

        var answer = await ExecuteAccept(fixture, workspace,
            ["Apply the scoped answer.", "--amendment", "accept", "--grant-all-listed", "--grant-purpose", Purpose]);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.True(fixture.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Contains("remaining: none", fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(original.Version + 1, revised.Version);
        var expectedScopeLines = paths.Select(path => $"- `{path}` — {Purpose}");
        // Scope is the last section in OwnedBrief, so the full suffix detects extra or changed lines.
        Assert.Equal(original.Text.TrimEnd('\r', '\n') + "\r\n" + string.Join("\r\n", expectedScopeLines),
            revised.Text.TrimEnd('\r', '\n'));
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(revised.Text));
        Assert.Contains("already declared in Scope", RecordRejectedScopeGrant(revised.Text, proposal), StringComparison.Ordinal);
    }

    private static string RecordRejectedScopeGrant(string brief, string proposedText, string[]? trackedFiles = null)
    {
        var (kernel, planner) = DispatchScopeGrant(brief, proposedText, trackedFiles);

        Assert.Empty(kernel.HumanInputRequests);
        Assert.Equal(WorkTaskStatus.Failed, planner.Status);
        return Assert.IsType<string>(planner.LastVerification?.OrchestratorFailureReason);
    }

    private static (AgentOrchestratorKernel Kernel, TaskSpec Planner) DispatchScopeGrant(
        string brief, string proposedText, string[]? trackedFiles) =>
        DispatchAmendments(brief, trackedFiles, ("scope_grant", proposedText));

    private static (AgentOrchestratorKernel Kernel, TaskSpec Planner) DispatchAmendments(
        string brief, string[]? trackedFiles, params (string Kind, string ProposedText)[] amendments)
    {
        const string workerResult = """
            WORKER_RESULT:
            files: none
            commands: source inspection
            tests: not-run - Planner role
            commit: none
            blockers: none
            model_fit: fixture/model - adequate
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation.", AgentRole.Planner);
        var goal = kernel.CreateGoal(brief, [planner, new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Preserve behavior pending ruling.", ["Preserve the existing behavior."],
            VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var directives = amendments.Select((amendment, index) => "PLANNER_BRIEF_AMENDMENT: " + JsonSerializer.Serialize(new
        {
            criterion_index = index + 1,
            defect = "Contradicts the regression.",
            evidence = "seed.txt:1",
            proposed_text = amendment.ProposedText,
            kind = amendment.Kind
        }));

        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            if (trackedFiles is not null)
            {
                foreach (var path in trackedFiles)
                {
                    var file = Path.Combine(root, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, "// tracked");
                }

                File.WriteAllText(Path.Combine(root, "seed.txt"), "seed");
                WorkerBuildNoBuildTestSupport.InitializeGit(root);
            }

            var stdout = Path.Combine(root, "planner.out.log");
            var stderr = Path.Combine(root, "planner.err.log");
            var exit = Path.Combine(root, "planner.exit.txt");
            var plan = WorkerDispatchTestSupport.PlannerContractPlanFixture().Replace(
                WorkerDispatchTestSupport.PlannerContractAcceptanceMappingBody,
                "1. disposition=planned; plan=obtain a ruling before implementation", StringComparison.Ordinal);
            File.WriteAllText(stdout, string.Join(Environment.NewLine, directives.Prepend(plan).Append(workerResult)));
            File.WriteAllText(stderr, string.Empty);
            File.WriteAllText(exit, "0");
            var now = DateTimeOffset.UtcNow;
            kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("planner-worker", "planner.exe", root, now));
            kernel.RecordTaskProcessStarted(goal.Id, planner.Id,
                new TaskProcessRecord(4242, "planner.exe", root, stdout, stderr, exit, now, null, null));
            new BackgroundDispatchRunner(isStillRunning: _ => false).RefreshLatestProcess(kernel, goal.Id, planner.Id);

            return (kernel, planner);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("Criterion 1 is unchanged, and Scope also adds `tests/ScopedAnswer.cs`.", false)]
    [InlineData("Criterion 1 is unchanged. Scope adds:\n- `tests/ScopedAnswer.cs`", false)]
    [InlineData("CRITERION #1: remains unchanged. Scope adds .\\tests\\ScopedAnswer.cs.", true)]
    public async Task Accept_with_listed_grant_adds_only_that_file_and_preserves_criteria(
        string proposal, bool held)
    {
        using var fixture = new AmendmentFixture(objective: Brief.ReplaceLineEndings("\r\n"), proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;
        if (held)
        {
            fixture.Kernel.SubmitHumanInput(fixture.Request.Id, "Resolve the amendment in the brief.");
            Assert.Equal(fixture.Request.Id, fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(fixture.Goal.Id)?.RequestId);
        }

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        Assert.Single(revised.Text.Split("\r\n"), line => line == $"- `{GrantedPath}` — {Purpose}");
        Assert.DoesNotContain(OtherPath, revised.Text, StringComparison.Ordinal);
        Assert.Equal(AcceptanceCriteriaParser.ParseDeclared(original.Text).ToArray(),
            AcceptanceCriteriaParser.ParseDeclared(revised.Text).ToArray());
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(revised.Text));
        Assert.Equal($"Scope grant from human-input request {fixture.Request.Id.Value} for {Purpose}; " +
            $"amendment Scope additions granted: {GrantedPath}; remaining: none", revised.Reason);
        Assert.Contains($"Scope additions granted: {GrantedPath}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Keep it brief. " + Ownership)]
    [InlineData("Scope also adds `tests/ScopedAnswer.cs`. " + Ownership)]
    [InlineData("Criterion 2 is unchanged and Scope adds `tests/ScopedAnswer.cs`. " + Ownership)]
    [InlineData("Criterion 1 is not unchanged, and Scope adds `tests/ScopedAnswer.cs`. " + Ownership)]
    [InlineData("Criterion 1 is unchanged, and Scope adds `tests/ScopedAnswer.cs`. Replace criterion 1. " + Ownership)]
    public async Task Accept_with_short_criterion_edit_still_rejects_as_incomplete(string proposal)
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("The proposed text is incomplete", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData(ShortScopeNote)]
    [InlineData(LongScopeNote)]
    public async Task Accept_with_incident_note_as_replacement_reports_meta_phrase_and_preserves_brief(string proposal)
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;
        var criteria = AcceptanceCriteriaParser.ParseDeclared(original.Text).ToArray();
        Assert.True(ShortScopeNote.Length < criteria[0].Length && criteria[0].Length < LongScopeNote.Length);
        Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, fixture.Request.Amendment!.Kind);
        Assert.Equal(proposal, fixture.Request.Amendment.ProposedText);

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("meta phrase 'Unchanged criterion text'", answer.Outcome, StringComparison.Ordinal);
        Assert.Contains("Supply the complete criterion", answer.Outcome, StringComparison.Ordinal);
        Assert.Contains("file a ScopeGrant amendment", answer.Outcome, StringComparison.Ordinal);
        var after = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(original, after);
        Assert.Equal(criteria, AcceptanceCriteriaParser.ParseDeclared(after.Text).ToArray());
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(after.Text));
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData(ShortScopeNote)]
    [InlineData(LongScopeNote)]
    public async Task Accept_with_incident_note_as_scope_grant_adds_one_file_and_preserves_criteria(string proposal)
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief.ReplaceLineEndings("\r\n"),
            proposedText: proposal, kind: "scope_grant");
        var original = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(PlannerBriefAmendmentKind.ScopeGrant, fixture.Request.Amendment!.Kind);
        Assert.DoesNotContain(GrantedPath, original.Text, StringComparison.Ordinal);

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        var scopeStart = revised.Text.IndexOf("## Scope", StringComparison.Ordinal);
        Assert.True(scopeStart >= 0);
        Assert.Equal(original.Text[..original.Text.IndexOf("## Scope", StringComparison.Ordinal)], revised.Text[..scopeStart]);
        var addedLine = Assert.Single(revised.Text[scopeStart..].Split("\r\n"),
            line => line.Contains(GrantedPath, StringComparison.Ordinal));
        Assert.Equal($"- `{GrantedPath}` — {Purpose}", addedLine);
        Assert.Equal(AcceptanceCriteriaParser.ParseDeclared(original.Text).ToArray(),
            AcceptanceCriteriaParser.ParseDeclared(revised.Text).ToArray());
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(revised.Text));
        Assert.EndsWith("remaining: none", revised.Reason, StringComparison.Ordinal);
        Assert.Contains($"Scope additions granted: {GrantedPath}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_with_typed_scope_grant_requires_an_explicit_grant()
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: ShortScopeNote, kind: "scope_grant");
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("Scope-only amendment requires an explicit grant", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData("Add `tests/Other.cs` to Scope.", "not a Scope addition listed by the amendment")]
    public async Task Accept_with_typed_scope_grant_requires_the_granted_path_in_proposed_text(string proposal, string reason)
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: proposal, kind: "scope_grant");
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains(reason, answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData("Unchanged criterion text")]
    [InlineData("Criterion text unchanged")]
    [InlineData("sAmE   as BEFORE")]
    public async Task Accept_rejects_meta_phrase_even_with_valid_owner_and_verifiability(string phrase)
    {
        const string body = "Verify that accepting a Planner amendment records the entire proposed criterion verbatim " +
            "in the next authoritative brief, preserves the other declared criteria and returns the Planner to assigned work.";
        var proposal = $"{phrase}; {body} {Ownership}";
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: proposal, kind: "criterion_replacement");
        var original = fixture.Goal.AuthoritativeBrief;
        var criterion = AcceptanceCriteriaParser.ParseDeclared(original.Text)[0];
        Assert.True(body.Length > criterion.IndexOf('.') + 1);

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains($"meta phrase '{phrase}'", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task Accept_with_complete_replacement_criterion_applies_it_verbatim()
    {
        const string withoutTag = "Verify that accepting a Planner amendment records the entire proposed criterion verbatim " +
            "in the next authoritative brief and returns the Planner to assigned work. Developer owns; Acceptance executes.";
        const string proposal = withoutTag + " TEST-VERIFIABLE.";
        var legacyBrief = OwnedBrief.Replace(" " + Ownership, string.Empty, StringComparison.Ordinal);
        using var untagged = new AmendmentFixture(objective: legacyBrief, proposedText: proposal);
        // Simulate a request stored before record-time tag validation.
        var snapshot = untagged.Kernel.ExportSnapshot();
        var request = Assert.Single(snapshot.HumanInputRequests);
        untagged.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            HumanInputRequests = [request with { Amendment = request.Amendment! with { ProposedText = withoutTag } }]
        });
        Assert.Equal(withoutTag, untagged.Request.Amendment!.ProposedText);
        var original = untagged.Goal.AuthoritativeBrief;

        var rejected = await AcceptWithoutGrant(untagged);

        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("has no verifiability tag", rejected.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, untagged.Goal.AuthoritativeBrief);

        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: proposal, kind: "criterion_replacement");
        var originalText = fixture.Goal.AuthoritativeBrief.Text;
        var originalCriteria = AcceptanceCriteriaParser.ParseDeclared(originalText);

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        Assert.Equal(new[] { proposal, originalCriteria[1] }, AcceptanceCriteriaParser.ParseDeclared(revised.Text).ToArray());
        Assert.Equal(originalText.Replace(originalCriteria[0], proposal, StringComparison.Ordinal), revised.Text);
    }

    [Theory]
    [InlineData("", PlannerBriefAmendmentKind.CriterionReplacement)]
    [InlineData(", \"kind\": \"criterion_replacement\"", PlannerBriefAmendmentKind.CriterionReplacement)]
    [InlineData(", \"kind\": \"scope_grant\"", PlannerBriefAmendmentKind.ScopeGrant)]
    public void Amendment_line_parses_the_supported_kinds(string kindField, PlannerBriefAmendmentKind expected)
    {
        var parsed = ParseAmendmentLine(kindField);

        Assert.False(parsed.IsMalformed);
        Assert.Equal(expected, Assert.IsType<HumanInputDirective>(parsed.Directive).AmendmentKind);
    }

    [Theory]
    [InlineData("\"criterion\"")]
    [InlineData("\"SCOPE_GRANT\"")]
    [InlineData("\" scope_grant\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("{}")]
    public void Amendment_line_rejects_unsupported_kinds(string kindValue)
    {
        var parsed = ParseAmendmentLine($", \"kind\": {kindValue}");

        Assert.True(parsed.IsMalformed);
        Assert.Null(parsed.Directive);
        Assert.Contains("kind", parsed.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("criterion_replacement", parsed.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("scope_grant", parsed.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Stored_amendment_payload_without_kind_reads_as_criterion_replacement()
    {
        const string json = """{"CriterionIndex":1,"RequestedBriefVersion":1,"ProposedText":"Stored proposal"}""";

        var payload = JsonSerializer.Deserialize<PlannerBriefAmendmentPayload>(
            json, SqliteOrchestratorStateRepository.HistorySerializerOptions);

        Assert.NotNull(payload);
        Assert.Equal(PlannerBriefAmendmentKind.CriterionReplacement, payload.Kind);
        Assert.Equal(1, payload.CriterionIndex);
        Assert.Equal(1, payload.RequestedBriefVersion);
        Assert.Equal("Stored proposal", payload.ProposedText);
    }

    [Fact]
    public void Accept_rejects_an_unsupported_stored_kind_before_editing_the_brief()
    {
        const string proposal = "Verify that an accepted amendment replaces the entire declared criterion, including the owner " +
            "and verifiability tag, and preserves all other declared criteria in the new version. " + Ownership;
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: proposal);
        var original = fixture.Goal.AuthoritativeBrief;
        var unsupported = fixture.Request.Amendment! with { Kind = (PlannerBriefAmendmentKind)7 };

        var rejection = Assert.Throws<PlannerBriefAmendmentAcceptRejectedException>(() =>
            PlannerBriefAmendmentBriefEditor.Apply(original, unsupported, null, fixture.Goal.BriefVersions));

        Assert.Contains("Unsupported Planner brief amendment kind '7'", rejection.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Developer owns; Reviewer executes. " + Ownership)]
    [InlineData("Developer owns; Reviewer executes. Verify the recorded decision. " + Ownership)]
    [InlineData("Judge owns; Acceptance executes. TEST-VERIFIABLE.")]
    [InlineData("Developer owns; Judge executes. TEST-VERIFIABLE.")]
    public async Task Accept_with_invalid_owner_region_rejects_without_applying(string ownerRegion)
    {
        const string body = "Verify that accepting a Planner amendment records the entire proposed criterion verbatim " +
            "in the next authoritative brief and returns the Planner to assigned work.";
        using var fixture = new AmendmentFixture(objective: OwnedBrief, proposedText: $"{body} {ownerRegion}");
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithoutGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("exactly one owner sentence using supported roles", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task Accept_with_unlisted_grant_rejects_and_identifies_both_paths()
    {
        using var fixture = new AmendmentFixture(objective: Brief,
            proposedText: $"Criterion 1 is unchanged, and Scope adds `{OtherPath}`.");
        var original = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains($"The scope grant `{GrantedPath}` is not a Scope addition listed by the amendment (listed: {OtherPath}).",
            answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(original, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task Later_accept_grants_the_remaining_file_and_preserves_amendment_history()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText:
            $"Criterion 1 remains unchanged. Scope adds:\r\n\r\n- `{GrantedPath}`\r\n- `{OtherPath}`");
        var original = fixture.Goal.AuthoritativeBrief;

        SeedLegacyPartialGrant(fixture.Kernel, fixture.Goal, fixture.Request,
            CreateRefinedWorkspace(fixture.Root), GrantedPath, Purpose);
        var first = fixture.Goal.AuthoritativeBrief;
        Assert.DoesNotContain(OtherPath, first.Text, StringComparison.Ordinal);
        Assert.Contains($"Scope additions granted: {GrantedPath}; remaining: {OtherPath}",
            fixture.Request.AuthoritativeAnswer!.Text, StringComparison.Ordinal);

        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(fixture.Kernel.ExportSnapshot());
        var duplicate = await AcceptWithGrant(fixture);
        Assert.Equal(OperatorIntentStatus.Rejected, duplicate.Status);
        Assert.Contains("was already granted for this amendment", duplicate.Outcome, StringComparison.Ordinal);
        Assert.Equal(first, fixture.Goal.AuthoritativeBrief);
        Assert.Single(fixture.Request.AnswerHistory);

        Assert.Equal(OperatorIntentStatus.Applied, (await AcceptWithGrant(fixture, OtherPath)).Status);
        var second = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(first.Version + 1, second.Version);
        Assert.Equal(DeclaredCriteriaBytes(original.Text), DeclaredCriteriaBytes(second.Text));
        Assert.Contains($"- `{GrantedPath}` — {Purpose}", second.Text, StringComparison.Ordinal);
        Assert.Contains($"- `{OtherPath}` — {Purpose}", second.Text, StringComparison.Ordinal);
        Assert.StartsWith($"Scope grant from human-input request {fixture.Request.Id.Value} for {Purpose}",
            second.Reason, StringComparison.Ordinal);
        Assert.Equal(2, fixture.Request.AnswerHistory.Count);
        Assert.Equal(first.Version, fixture.Request.AnswerHistory[0].BriefVersion);
        Assert.Equal(second.Version, fixture.Request.AuthoritativeAnswer!.BriefVersion);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer.AmendmentDisposition);
        Assert.Contains($"Scope additions granted: {GrantedPath}, {OtherPath}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Later_accept_rejects_if_declared_criteria_changed_after_the_first_grant()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText:
            $"Criterion 1 is unchanged. Scope adds `{GrantedPath}` and `{OtherPath}`.");
        SeedLegacyPartialGrant(fixture.Kernel, fixture.Goal, fixture.Request,
            CreateRefinedWorkspace(fixture.Root), GrantedPath, Purpose);
        var first = fixture.Goal.AuthoritativeBrief;
        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, first.Text.Replace(
            "Verify the focused behavior.", "Verify the full behavior.", StringComparison.Ordinal));
        var revised = fixture.Goal.AuthoritativeBrief;

        var answer = await AcceptWithGrant(fixture, OtherPath);

        Assert.Equal(OperatorIntentStatus.Rejected, answer.Status);
        Assert.Contains("The declared acceptance criteria changed since the previous grant", answer.Outcome, StringComparison.Ordinal);
        Assert.Equal(revised, fixture.Goal.AuthoritativeBrief);
        Assert.Single(fixture.Request.AnswerHistory);

        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, first.Text);
        Assert.Equal(OperatorIntentStatus.Applied, (await AcceptWithGrant(fixture, OtherPath)).Status);
        Assert.Contains($"- `{OtherPath}` — {Purpose}", fixture.Goal.AuthoritativeBrief.Text, StringComparison.Ordinal);
        Assert.Contains($"Scope additions granted: {GrantedPath}, {OtherPath}; remaining: none",
            fixture.Request.AuthoritativeAnswer!.Text, StringComparison.Ordinal);
    }

    internal static void SeedLegacyPartialGrant(AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest request,
        OrchestratorWorkspace workspace, string path, string purpose)
    {
        CreateGrantFile(workspace, path);
        var grant = new OperatorScopeGrant(path, purpose, false);
        Assert.True(PlannerBriefAmendmentAnswer.TryApplyScopeOnlyAnswer(kernel, goal, request,
            "Apply the scoped answer.", Guid.NewGuid().ToString("N"), grant,
            () => BriefScopeGrantEditor.PrepareEdit(goal, grant, workspace.ResolveExecutionDirectory(goal.Id)),
            isDecisionReplay: false));
        Assert.True(request.IsCompleted);
        Assert.True(PlannerBriefAmendmentAnswer.HasRemainingScopeGrants(goal, request));
    }

    private static HumanInputDirectiveParseResult ParseAmendmentLine(string kindField) =>
        AgentOutputDirectives.ParseHumanInputRequest(
            $$"""PLANNER_BRIEF_AMENDMENT: {"criterion_index":1,"defect":"Needs an amendment","evidence":"seed.txt:1","proposed_text":"Update Scope"{{kindField}}}""",
            AgentRole.Planner);

    private Task<OperatorIntentRecord> AcceptWithoutGrant(AmendmentFixture fixture) =>
        ExecuteAccept(fixture, CreateRefinedWorkspace(fixture.Root),
            ["Apply the proposed criterion.", "--amendment", "accept"]);

    private Task<OperatorIntentRecord> AcceptWithGrant(AmendmentFixture fixture, string grantedPath = GrantedPath)
    {
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateGrantFile(workspace, grantedPath);
        return ExecuteAccept(fixture, workspace,
            ["Apply the scoped answer.", "--amendment", "accept", "--grant-file", grantedPath, "--grant-purpose", Purpose]);
    }

    private static void CreateGrantFile(OrchestratorWorkspace workspace, string grantedPath)
    {
        var path = Path.Combine(workspace.ExecutionDirectory, grantedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
    }

    private static async Task<OperatorIntentRecord> ExecuteAccept(
        AmendmentFixture fixture, OrchestratorWorkspace workspace, string[] arguments)
    {
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace, arguments);
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value),
            intent => intent.Status == OperatorIntentStatus.Pending);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        return Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(pending.Id));
    }

    private static byte[] DeclaredCriteriaBytes(string text)
    {
        var start = text.IndexOf("## Acceptance Criteria", StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected a declared Acceptance Criteria section.");
        var end = text.IndexOf("## Scope", start, StringComparison.Ordinal);
        Assert.True(end > start, "Expected the Scope section after the declared Acceptance Criteria.");
        return Encoding.UTF8.GetBytes(text[start..end]);
    }

    [Fact]
    public Task Accept_without_grant_closes_the_wait_when_every_listed_path_is_already_declared() =>
        VerifyDeclaredAcceptance(AcceptWithoutGrant);

    [Fact]
    public Task Accept_with_all_listed_grant_closes_the_wait_when_every_listed_path_is_already_declared() =>
        VerifyDeclaredAcceptance(fixture =>
        {
            var workspace = CreateRefinedWorkspace(fixture.Root);
            CreateGrantFile(workspace, GrantedPath);
            return ExecuteAccept(fixture, workspace,
                ["Apply the scoped answer.", "--amendment", "accept", "--grant-all-listed", "--grant-purpose", Purpose]);
        });

    [Fact]
    public Task Accept_with_a_redundant_single_grant_closes_the_wait_when_every_listed_path_is_already_declared() =>
        VerifyDeclaredAcceptance(fixture => AcceptWithGrant(fixture));

    private static async Task VerifyDeclaredAcceptance(Func<AmendmentFixture, Task<OperatorIntentRecord>> accept)
    {
        using var fixture = new AmendmentFixture(objective: OwnedBrief.ReplaceLineEndings("\r\n"),
            proposedText: ShortScopeNote, kind: "scope_grant");
        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, fixture.Goal.AuthoritativeBrief.Text + $"\r\n- `{GrantedPath}`");
        var before = fixture.Goal.AuthoritativeBrief;
        Assert.False(fixture.Request.IsCompleted);

        var answer = await accept(fixture);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.True(fixture.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(PlannerBriefAmendmentWaitState.Accepted, PlannerBriefAmendmentWaitSpec.Project(
            fixture.Request, fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(fixture.Goal.Id)));
        Assert.Equal(before.Version, fixture.Goal.AuthoritativeBrief.Version);
        Assert.Equal(DeclaredCriteriaBytes(before.Text), DeclaredCriteriaBytes(fixture.Goal.AuthoritativeBrief.Text));
        Assert.Equal(before.Text, fixture.Goal.AuthoritativeBrief.Text);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Planner.Status);
    }

    [Fact]
    public async Task Conductor_accept_closes_the_wait_when_every_listed_path_is_already_declared()
    {
        using var fixture = new AuthorWorkerFileRequestGrantTests.Fixture(AgentRole.Planner);
        const string path = AuthorWorkerFileRequestGrantTests.Fixture.Source;
        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{path}`", $"{path}:2");
        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, fixture.Goal.AuthoritativeBrief.Text + $"\r\n- `{path}`");
        var before = fixture.Goal.AuthoritativeBrief;

        await fixture.RunAuthor("scope-add: Update the input handling.");
        var answer = await fixture.Apply(Assert.Single(await fixture.Pending()));

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.True(request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Goal.Tasks.Single().Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accept_with_a_declared_and_an_undeclared_path_adds_only_the_undeclared_path(bool allListed)
    {
        const string proposal = "Add `src/Existing.cs` and `tests/ScopedAnswer.cs` to Scope.";
        using var fixture = new AmendmentFixture(objective: OwnedBrief.ReplaceLineEndings("\r\n"),
            proposedText: proposal, kind: "scope_grant");
        var before = fixture.Goal.AuthoritativeBrief;
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateGrantFile(workspace, "src/Existing.cs");
        CreateGrantFile(workspace, GrantedPath);

        var answer = await ExecuteAccept(fixture, workspace, allListed
            ? ["Apply the scoped answer.", "--amendment", "accept", "--grant-all-listed", "--grant-purpose", Purpose]
            : ["Apply the scoped answer.", "--amendment", "accept", "--grant-file", GrantedPath, "--grant-purpose", Purpose]);

        Assert.Equal(OperatorIntentStatus.Applied, answer.Status);
        Assert.True(fixture.Request.IsCompleted);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Contains("remaining: none", fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(before.Version + 1, revised.Version);
        Assert.Equal(before.Text + $"\r\n- `{GrantedPath}` — {Purpose}", revised.Text.TrimEnd('\r', '\n'));
        Assert.Contains("already declared in Scope", RecordRejectedScopeGrant(revised.Text, proposal), StringComparison.Ordinal);
    }
}
