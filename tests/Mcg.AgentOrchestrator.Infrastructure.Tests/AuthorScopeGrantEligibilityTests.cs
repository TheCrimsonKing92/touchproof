using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;
using Reason = Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility.ReasonCode;

public sealed class AuthorScopeGrantEligibilityTests
{
    private const string InputTests = "tests/Example/InputTests.cs";
    private const string Ownership = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";

    [Fact]
    public void Pinned_test_rewrite_names_only_the_eligible_added_file()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership);

        Assert.Equal("planner-criterion-rewrite", candidate.ForkKind);
        Assert.True(candidate.Eligible, candidate.Describe());
        var path = Assert.Single(candidate.Paths);
        Assert.Equal(InputTests, path.CanonicalPath);
        Assert.Equal($"{InputTests}:1", path.Citation);
    }

    private const string GateTest = """
        public class GateTests
        {
            [Fact] public void First_load() => Assert.True(IncludesGateOnlyGoals);
        }
        """;
    private const string GateCriterion = "Preserve `IncludesGateOnlyGoals`.";

    [Fact]
    public void Rewrite_omitting_a_symbol_the_added_test_names_without_naming_the_test_is_refused()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, current: GateCriterion,
            expectation: "Exclude gate-only goals.", content: GateTest);

        Assert.False(candidate.Eligible);
        var path = Assert.Single(candidate.Paths);
        Assert.Equal(InputTests, path.CanonicalPath);
        var reason = Assert.Single(path.Reasons);
        Assert.Equal(Reason.UnnamedReversedExpectation, reason.Code);
        Assert.Contains("condition (3)", reason.Detail);
        Assert.Contains("IncludesGateOnlyGoals", reason.Detail);
        Assert.Contains("without naming", reason.Detail);
    }

    [Theory]
    [InlineData("First_load")]
    [InlineData("GateTests")]
    public void Rewrite_omitting_a_test_symbol_is_eligible_when_it_names_a_declared_test_member(string name)
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, current: GateCriterion,
            expectation: $"Exclude gate-only goals in `{name}`.", content: GateTest);

        Assert.True(candidate.Eligible, candidate.Describe());
        Assert.Equal($"{InputTests}:1", Assert.Single(candidate.Paths).Citation);
    }

    [Fact]
    public void Rewrite_omitting_no_symbol_the_added_test_names_stays_eligible()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, current: GateCriterion + " Keep `OtherGoal`.",
            expectation: "Preserve IncludesGateOnlyGoals.", content: GateTest);

        Assert.True(candidate.Eligible, candidate.Describe());
        Assert.Empty(Assert.Single(candidate.Paths).Reasons);
    }

    [Fact]
    public void Rewrite_naming_only_an_undeclared_symbol_is_still_refused()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, current: GateCriterion,
            expectation: "Exclude gate-only goals in `Fourth_load`.", content: GateTest + "\n// Fourth_load");

        Assert.False(candidate.Eligible);
        Assert.Equal(Reason.UnnamedReversedExpectation, Assert.Single(Assert.Single(candidate.Paths).Reasons).Code);
    }

    [Fact]
    public void Worker_request_and_non_test_rewrite_paths_are_unaffected_by_the_reversed_expectation_rule()
    {
        using var fixture = new Fixture(criterion: GateCriterion);
        using var repository = SeedSource(GateTest, InputTests);
        var request = fixture.WorkerRequest($"May I edit `{InputTests}:3` to update the expected load set?");
        var worker = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));
        Assert.True(worker.Eligible, worker.Describe());
        Assert.Equal($"{InputTests}:3", Assert.Single(worker.Paths).Citation);

        var rewrite = EvaluateRewrite("src/Example/Gate.cs", Ownership, current: GateCriterion,
            expectation: "Exclude gate-only goals.", content: GateTest);
        Assert.True(rewrite.Eligible, rewrite.Describe());
        Assert.Equal("src/Example/Gate.cs:1", Assert.Single(rewrite.Paths).Citation);
    }

    [Theory]
    [InlineData("Operator owns; Operator executes. TEST-VERIFIABLE.")]
    [InlineData("Developer owns; Acceptance executes. REAL-WORLD-DEPENDENT.")]
    public void Rewrite_with_changed_owner_or_tag_is_ineligible(string ownership)
    {
        var candidate = EvaluateRewrite(InputTests, ownership);

        Assert.False(candidate.Eligible);
        Assert.Equal("criterion-owner-or-tag-changed", candidate.RejectionReason);
    }

    [Fact]
    public void Rewrite_with_a_denylisted_file_is_ineligible()
    {
        var candidate = EvaluateRewrite(Fixture.Denied, Ownership);

        Assert.Equal("planner-criterion-rewrite", candidate.ForkKind);
        Assert.False(candidate.Eligible);
        var path = Assert.Single(candidate.Paths);
        Assert.Equal(Fixture.Denied, path.CanonicalPath);
        Assert.Equal(Reason.Denylisted, Assert.Single(path.Reasons).Code);
    }

    [Theory]
    [InlineData("Directory.Build.props", "`Directory.Build.props`")]
    [InlineData("Directory.Build.props", "Directory.Build.props")]
    [InlineData("LICENSE", "`LICENSE`")]
    [InlineData("LICENSE", "LICENSE")]
    [InlineData("docs/NOTICE", "`docs/NOTICE`")]
    [InlineData("docs/NOTICE", "docs/NOTICE")]
    public void Rewrite_with_an_uncited_file_is_ineligible(string path, string mention)
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, uncitedFile: (path, mention));

        Assert.Equal("planner-criterion-rewrite", candidate.ForkKind);
        Assert.True(candidate.Eligible);
        Assert.Collection(candidate.Paths,
            test =>
            {
                Assert.Equal(InputTests, test.CanonicalPath);
                Assert.True(test.Eligible);
            },
            uncited =>
            {
                Assert.Equal(path, uncited.CanonicalPath);
                Assert.True(uncited.ExistsAtBase);
                Assert.Equal(($"{path}:2", true), (uncited.Citation, uncited.CitationSupplied));
            });
    }

    [Fact]
    public void Rewrite_with_a_cited_root_file_names_it_as_the_added_path()
    {
        const string rootFile = "Directory.Build.props";
        var candidate = EvaluateRewrite(rootFile, Ownership);

        Assert.Equal("planner-criterion-rewrite", candidate.ForkKind);
        Assert.True(candidate.Eligible, candidate.Describe());
        var path = Assert.Single(candidate.Paths);
        Assert.Equal(rootFile, path.CanonicalPath);
        Assert.Equal($"{rootFile}:1", path.Citation);
    }

    [Fact]
    public void Rewrite_numbered_for_a_different_criterion_is_ineligible()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, "2. ");

        Assert.False(candidate.Eligible);
        Assert.Equal("not-scope-only", candidate.RejectionReason);
    }

    [Fact]
    public void Base_citations_and_protected_paths_produce_typed_results()
    {
        using var repository = new GoalRepositoryWorktreeProvisionerFixture();
        const string testFile = "tests/Example/InputTests.cs";
        const string allowedLookalike = ".orchestrator-notes/Example.cs";
        Fixture.CommitFiles(repository, Fixture.Source, Fixture.Denied, testFile, allowedLookalike);
        const string brief = """
            ## Scope
            - `src/Example/`
            - `src/Scoped/*.cs`
            - src/Recursive/**
            - `src/Single/Existing.cs`
            Evidence comes from `src/Evidence/*.cs`.

            ## Verification
            - `src/Verification/*.cs`
            """;
        var sourceOnDisk = Path.Combine(repository.CheckoutPath, Fixture.Source);
        File.AppendAllText(sourceOnDisk, "// working tree only\n");

        AuthorScopeGrantEligibility.Result Evaluate(string path, string question) =>
            AuthorScopeGrantEligibility.Evaluate(repository.CheckoutPath, brief, path, question);
        void Reject(string path, string question, params Reason[] reasons) =>
            Assert.Equal(reasons, Evaluate(path, question).Reasons.Select(reason => reason.Code));

        var existing = Evaluate(@"src\Example\.\WorkerInput.cs", $"{Fixture.Source}:2");
        Assert.True(existing.Eligible, string.Join(", ", existing.Reasons));
        Assert.Equal($"{Fixture.Source}:2", existing.Citation);
        Assert.Equal(repository.Git("rev-parse", "HEAD"), existing.BaseRevision);
        Assert.Equal("landing-policy", Assert.Single(Evaluate(Fixture.Denied, $"{Fixture.Denied}:1").Reasons).Detail);
        Reject(Fixture.Denied, $"{Fixture.Denied}:1", Reason.Denylisted);
        Reject(".orchestrator/state.json", "", Reason.ProtectedMetadata, Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject(".GIT/config", "", Reason.ProtectedMetadata, Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/Other/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/ExampleOther/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/Scoped/Missing.cs", $"{Fixture.Source}:1", Reason.MissingCitation);
        Reject("src/Recursive/Nested/Missing.cs", "", Reason.MissingCitation);
        Reject("src/ScopedOther/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/Single/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/Evidence/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject("src/Verification/Missing.cs", "", Reason.MissingNotPermitted, Reason.MissingCitation);
        Reject(Fixture.Source, "No citation supplied.", Reason.MissingCitation);
        Reject(Fixture.Source, $"{Fixture.Source}:3", Reason.MissingCitation);
        Assert.True(Evaluate(testFile, $"{testFile}:2").Eligible);
        Reject(testFile, $"{testFile}:3", Reason.MissingCitation);
        Reject("tests/Example/NewTests.cs", "", Reason.NewFileUncited);
        Reject("../outside.cs", "", Reason.InvalidOrOutsideRepository);
        Assert.True(Evaluate(allowedLookalike, $"{allowedLookalike}:2").Eligible);
    }

    [Theory]
    [InlineData("\n  \n// third\n", 3)]
    [InlineData("\n  \n", null)]
    [InlineData("", null)]
    public void Amendment_supplies_first_nonblank_line_from_base(string content, int? expectedLine)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        using var repository = new GoalRepositoryWorktreeProvisionerFixture();
        var file = Path.Combine(repository.CheckoutPath, Fixture.Source);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        repository.Git("add", "--", Fixture.Source);
        repository.Git("commit", "-m", "Seed leading blank lines");
        File.WriteAllText(file, "// working tree only");

        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`", "No citation supplied for `third`.");
        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));
        var path = Assert.Single(candidate.Paths);
        if (expectedLine is null)
        {
            Assert.False(candidate.Eligible);
            Assert.False(path.CitationSupplied);
            Assert.Null(path.Citation);
            Assert.Equal(Reason.MissingCitation, Assert.Single(path.Reasons).Code);
            return;
        }
        Assert.True(candidate.Eligible, candidate.Describe());
        Assert.True(path.CitationSupplied);
        Assert.Equal($"{Fixture.Source}:{expectedLine}", path.Citation);
    }

    [Theory]
    [InlineData(Fixture.Denied, "", "Denylisted", "MissingCitation")]
    [InlineData(".orchestrator/state.json", "", "ProtectedMetadata", "MissingNotPermitted", "MissingCitation")]
    [InlineData("src/Other/Missing.cs", "", "MissingNotPermitted", "MissingCitation")]
    [InlineData("tests/Example/NewTests.cs", "", "NewFileUncited")]
    [InlineData(Fixture.Source, Fixture.Source + ":9", "MissingCitation")]
    [InlineData(Fixture.Source, Fixture.Source + ":0", "MissingCitation")]
    public void Amendment_preserves_refusals(string file, string question, params string[] codes)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{file}`", question);
        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => fixture.Checkout));
        Assert.False(candidate.Eligible);
        var path = Assert.Single(candidate.Paths);
        Assert.Equal(codes, path.Reasons.Select(reason => reason.Code.ToString()));
        Assert.Null(path.Citation);
        Assert.False(path.CitationSupplied);
    }

    [Fact]
    public void Worker_and_direct_evaluation_require_requester_citations()
    {
        using var fixture = new Fixture();
        var request = fixture.WorkerRequest($"May I edit `{Fixture.Source}` to update the input handling?");
        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => fixture.Checkout));
        Assert.Equal("worker-file-request", candidate.ForkKind);
        var direct = AuthorScopeGrantEligibility.Evaluate(fixture.Checkout, fixture.Goal.AuthoritativeBrief.Text, Fixture.Source, "");
        foreach (var path in new[] { Assert.Single(candidate.Paths), direct })
        {
            Assert.Equal(Reason.MissingCitation, Assert.Single(path.Reasons).Code);
            Assert.False(path.CitationSupplied);
            Assert.Null(path.Citation);
        }
    }

    [Fact]
    public void Amendment_supplies_the_first_line_naming_a_defect_symbol()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        using var repository = SeedSource("using System;\n// readinputmode ReadInputModeLegacy\nclass WorkerInput {}\n" +
            "void ReadInputMode() {}\n// ReadInputMode\n");
        File.WriteAllText(Path.Combine(repository.CheckoutPath, Fixture.Source), "// ReadInputMode");
        var request = fixture.Kernel.RequestHumanInputDeduplicated(fixture.Goal.Id, fixture.Goal.Tasks.Single().Id,
            "Defect: `ReadInputMode` ignores the configured input.\nEvidence: See WorkerInput.",
            HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 1,
            amendmentProposedText: $"Criterion 1 unchanged. Scope adds `{Fixture.Source}`").Request;

        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));
        Assert.True(candidate.Eligible, candidate.Describe());
        var path = Assert.Single(candidate.Paths);
        Assert.Equal($"{Fixture.Source}:4", path.Citation);
        Assert.True(path.CitationSupplied);
    }

    [Theory]
    [InlineData("See 'input-mode'.")]
    [InlineData("See \"input-mode\".")]
    [InlineData("See `Options.Read(@mode)`.")]
    public void Evidence_supplies_a_whole_literal_or_an_identifier_from_a_call(string evidence)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        using var repository = SeedSource("// input\n// modeSuffix\n// input-mode\n");
        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`", evidence);

        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));
        Assert.True(candidate.Eligible, candidate.Describe());
        var path = Assert.Single(candidate.Paths);
        Assert.Equal($"{Fixture.Source}:3", path.Citation);
        Assert.True(path.CitationSupplied);
    }

    [Fact]
    public void Rewrite_supplies_the_first_line_naming_a_proposed_criterion_symbol()
    {
        var candidate = EvaluateRewrite(InputTests, Ownership, uncitedFile: ("docs/NOTICE", "`docs/NOTICE`"),
            uncitedContent: "using System;\n// First_loader\npublic void First_load() { }\n");

        Assert.True(candidate.Eligible, candidate.Describe());
        var path = Assert.Single(candidate.Paths, result => result.CanonicalPath == "docs/NOTICE");
        Assert.Equal("docs/NOTICE:3", path.Citation);
        Assert.True(path.CitationSupplied);
    }

    [Theory]
    [InlineData("See `ReadInputMode` and \"input-mode\" and `ReadInputMode`.", "[\"ReadInputMode\",\"input-mode\"]")]
    [InlineData("No citation supplied.", null)]
    [InlineData("See `src/Example/WorkerInput.cs`.", null)]
    [InlineData("See `src/Example/SecondInput.cs:1`.", null)]
    [InlineData("See `WorkerInput.cs`.", null)]
    [InlineData("See 'src/Example/WorkerInput.cs'.", null)]
    [InlineData("The operator's input isn't cited.", null)]
    [InlineData("See `Foo.Bar(@x)`.", "[\"Foo\",\"Bar\",\"x\"]")]
    public void Amendment_without_a_matching_symbol_is_refused_as_missing_citation(string evidence, string? searched)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        using var repository = SeedSource("using System;\nnamespace Example;\nclass WorkerInput {} // SecondInput src cs\n" +
            "// readinputmode ReadInputModeLegacy _ReadInputMode ReadInputMode2 input mode\n");
        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`", evidence);
        var candidate = Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));

        Assert.False(candidate.Eligible);
        var path = Assert.Single(candidate.Paths);
        Assert.Null(path.Citation);
        Assert.False(path.CitationSupplied);
        var reason = Assert.Single(path.Reasons);
        Assert.Equal(Reason.MissingCitation, reason.Code);
        Assert.Equal($"Request must cite a line in this file at {path.BaseRevision}" +
            (searched is null ? "; no symbols were named in the request" : $"; searched symbols: {searched}"), reason.Detail);
    }

    [Fact]
    public void Symbol_supply_preserves_requester_citations_worker_refusals_and_denylist()
    {
        using var fixture = new Fixture(AgentRole.Planner);
        AuthorScopeGrantEligibility.Candidate Evaluate(HumanInputRequest request) =>
            Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
                AuthorScopeGrantEligibility.ForRequest(request, fixture.Goal, _ => fixture.Checkout));

        var cited = Evaluate(fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`",
            $"{Fixture.Source}:2 see `first`"));
        Assert.True(cited.Eligible, cited.Describe());
        var path = Assert.Single(cited.Paths);
        Assert.Equal($"{Fixture.Source}:2", path.Citation);
        Assert.False(path.CitationSupplied);

        var worker = Evaluate(fixture.WorkerRequest($"May I edit `{Fixture.Source}` to update `first` handling?"));
        Assert.Equal("worker-file-request", worker.ForkKind);
        Assert.False(worker.Eligible);
        var uncited = Assert.Single(worker.Paths);
        Assert.Equal(Reason.MissingCitation, Assert.Single(uncited.Reasons).Code);
        Assert.Null(uncited.Citation);
        Assert.False(uncited.CitationSupplied);

        var denied = Evaluate(fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Denied}`", "See `first`."));
        Assert.False(denied.Eligible);
        var blocked = Assert.Single(denied.Paths);
        Assert.Equal(new[] { Reason.Denylisted, Reason.MissingCitation }, blocked.Reasons.Select(reason => reason.Code));
        Assert.Null(blocked.Citation);
        Assert.False(blocked.CitationSupplied);
    }

    private static GoalRepositoryWorktreeProvisionerFixture SeedSource(string content, string path = Fixture.Source)
    {
        var repository = new GoalRepositoryWorktreeProvisionerFixture();
        var file = Path.Combine(repository.CheckoutPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        repository.Git("add", "--", path);
        repository.Git("commit", "-m", "Seed symbol evidence");
        return repository;
    }

    private static AuthorScopeGrantEligibility.Candidate EvaluateRewrite(
        string path, string ownership, string prefix = "3. ", (string Path, string Mention)? uncitedFile = null,
        string uncitedContent = "using System;\n// First_load input\n",
        string current = "Change only the declared file and preserve every existing test expectation.",
        string expectation = "In the tests `InputTests.First_load`, `InputTests.Second_load` and `InputTests.Third_load`, exclude gate-only goals from the expected load set. Every payload-equality and other assertion is kept unchanged.",
        string? content = null)
    {
        using var repository = content is null ? new GoalRepositoryWorktreeProvisionerFixture() : SeedSource(content, path);
        if (content is null)
            Fixture.CommitFiles(repository, path);
        if (uncitedFile is { } file)
        {
            var target = Path.Combine(repository.CheckoutPath, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, uncitedContent);
            repository.Git("add", "--", file.Path);
            repository.Git("commit", "-m", "Seed uncited rewrite file");
        }
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal($"""
            Keep gate-only goals out of the input load set.

            ## Acceptance Criteria
            1. Existing payloads are preserved.
            2. Input loads exclude gate-only goals.
            3. {current} {Ownership}

            ## Scope
            - `{Fixture.Source}`
            """, [new TaskSpec(TaskId.New(), "Inspect the pinned input tests.", AgentRole.Planner)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var additionalFile = uncitedFile is { } extra ? $" and {extra.Mention}" : "";
        var proposed = $"""
            {prefix}Change only `{Fixture.Source}` and `{path}`{additionalFile}. {expectation} {ownership}
            """;
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, goal.Tasks.Single().Id,
            $"Defect: Three input tests expect gate-only goals.\nEvidence: {path}:1",
            HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 3, amendmentProposedText: proposed).Request;
        return Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, goal, _ => repository.CheckoutPath));
    }
}
