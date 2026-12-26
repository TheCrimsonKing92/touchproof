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
                Assert.Equal(($"{path}:1", true), (uncited.Citation, uncited.CitationSupplied));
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

        var request = fixture.Amendment($"Criterion 1 unchanged. Scope adds `{Fixture.Source}`", "No citation supplied.");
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

    private static AuthorScopeGrantEligibility.Candidate EvaluateRewrite(
        string path, string ownership, string prefix = "3. ", (string Path, string Mention)? uncitedFile = null)
    {
        using var repository = new GoalRepositoryWorktreeProvisionerFixture();
        Fixture.CommitFiles(repository, uncitedFile is { } file ? [path, file.Path] : [path]);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal($"""
            Keep gate-only goals out of the input load set.

            ## Acceptance Criteria
            1. Existing payloads are preserved.
            2. Input loads exclude gate-only goals.
            3. Change only the declared file and preserve every existing test expectation. {Ownership}

            ## Scope
            - `{Fixture.Source}`
            """, [new TaskSpec(TaskId.New(), "Inspect the pinned input tests.", AgentRole.Planner)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var additionalFile = uncitedFile is { } extra ? $" and {extra.Mention}" : "";
        var proposed = $"""
            {prefix}Change only `{Fixture.Source}` and `{path}`{additionalFile}. In the tests `InputTests.First_load`, `InputTests.Second_load` and `InputTests.Third_load`, exclude gate-only goals from the expected load set. Every payload-equality and other assertion is kept unchanged. {ownership}
            """;
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, goal.Tasks.Single().Id,
            $"Defect: Three input tests expect gate-only goals.\nEvidence: {path}:1",
            HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 3, amendmentProposedText: proposed).Request;
        return Assert.IsType<AuthorScopeGrantEligibility.Candidate>(
            AuthorScopeGrantEligibility.ForRequest(request, goal, _ => repository.CheckoutPath));
    }
}
