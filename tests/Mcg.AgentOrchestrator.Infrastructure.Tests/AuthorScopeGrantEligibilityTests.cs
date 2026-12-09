using Mcg.AgentOrchestrator.App.Orchestration;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;
using Reason = Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility.ReasonCode;

public sealed class AuthorScopeGrantEligibilityTests
{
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
}
