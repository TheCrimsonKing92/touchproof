using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;
using Reason = Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility.ReasonCode;

public sealed class AuthorScopeGrantAttributedFailureTests
{
    private const string Selection = "src/Mcg.AgentOrchestrator.App/Orchestration/PreTesterCoupledClassSelections.cs";
    private const string Reverse = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/PreTesterReverseDependencySelectionTests.cs";
    private const string Refile = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RevertedLandingRefileIntentTests.cs";
    private const string Status = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ConductorStatusLatestLandingSourceTests.cs";
    private const string Failure = "PreTesterReverseDependencySelectionTests.Selects";
    private const string Receipt = "b873be8b";
    private const string Constraint = "every Assert line must stay byte-identical and only setup and fixture lines may change";

    private static string Git(Fixture fixture, params string[] args) =>
        GoalRepositoryWorktreeProvisionerFixture.Run(fixture.Checkout, args).Trim();

    private static void Write(Fixture fixture, string path, string source)
    {
        var target = Path.Combine(fixture.Checkout, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, source);
    }

    private static void Branch(Fixture fixture)
    {
        Write(fixture, Reverse, "class PreTesterReverseDependencySelectionTests { PreTesterCoupledClassSelections data; }");
        Write(fixture, Selection, "class PreTesterCoupledClassSelections {}");
        Git(fixture, "add", "tests", "src");
        Git(fixture, "commit", "-m", "Seed selection and tests");
        Git(fixture, "checkout", "-b", "goal");
    }

    private static void Route(Fixture fixture, string tests = Failure, string? sha = null)
    {
        var goal = fixture.Goal;
        sha ??= Git(fixture, "rev-parse", "HEAD");
        goal.Append(new(goal.Id, goal.Tasks.Single().Id, ProgressKind.TaskRetried,
            $"ATTRIBUTED_FAILURE_ROUTE source=train-recorded candidate_sha={sha} receipt_id={Receipt} signature=abcd\r\n" +
            $"failing_tests={tests}\r\n", DateTimeOffset.UtcNow));
    }

    private static AuthorScopeGrantEligibility.Candidate Request(Fixture fixture, string target, string detail = "") =>
        Assert.IsType<AuthorScopeGrantEligibility.Candidate>(AuthorScopeGrantEligibility.ForRequest(
            fixture.WorkerRequest($"May I edit `{target}` to fix setup? {detail}"), fixture.Goal, _ => fixture.Checkout));

    [Fact]
    public void DeclaringTest()
    {
        using var fixture = new Fixture();
        Branch(fixture);
        Route(fixture, "Suite.Other.Fails,PreTesterReverseDependencySelectionTests.Selects(value: 1)");
        var candidate = Request(fixture, Reverse);
        Assert.True(candidate.Eligible, candidate.Describe());
        Assert.Contains(Receipt, candidate.Purpose);
        Assert.Contains("Other, PreTesterReverseDependencySelectionTests", candidate.Purpose);
        Assert.Contains(Constraint, candidate.Purpose);
        Assert.Equal(Receipt, Assert.Single(candidate.Paths).Grounding?.ReceiptId);
    }

    [Fact]
    public void ChangedSource()
    {
        using var fixture = new Fixture();
        Branch(fixture);
        Write(fixture, Fixture.Source, "class Changed {}");
        Git(fixture, "commit", "-am", "Change source directly");
        Route(fixture);
        var candidate = Request(fixture, Fixture.Source);
        Assert.True(candidate.Eligible, candidate.Describe());
        Assert.Equal(Receipt, Assert.Single(candidate.Paths).Grounding?.ReceiptId);
    }

    [Theory]
    [InlineData("class Consumer { PreTesterCoupledClassSelections input; }", true)]
    [InlineData("class Consumer { OtherPreTesterCoupledClassSelections input; }", false)]
    [InlineData("class Consumer { /* PreTesterCoupledClassSelections */ }", false)]
    [InlineData("class Consumer { string s = \"PreTesterCoupledClassSelections\"; }", false)]
    public void SelectionReplay(string change, bool shared)
    {
        using var fixture = new Fixture();
        Branch(fixture);
        Write(fixture, Fixture.Second, change);
        Git(fixture, "commit", "-am", "Reference selection from the goal diff");
        Route(fixture);
        var candidate = Request(fixture, Selection);
        Assert.Equal(shared, candidate.Eligible);
        if (shared)
        {
            Assert.Contains(Constraint, candidate.Purpose);
            Assert.Contains(Receipt, candidate.Purpose);
            Assert.Contains("PreTesterReverseDependencySelectionTests", candidate.Purpose);
        }
        else
            Assert.Equal(Reason.MissingCitation, Assert.Single(Assert.Single(candidate.Paths).Reasons).Code);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("stale")]
    [InlineData("malformed")]
    [InlineData("wrong-receipt")]
    [InlineData("other-namespace")]
    public void NoGrounds(string scenario)
    {
        using var fixture = new Fixture();
        Branch(fixture);
        if (scenario != "absent") Route(fixture);
        if (scenario == "stale") Route(fixture, sha: "deadbeef");
        if (scenario == "malformed") Route(fixture, "");
        if (scenario == "other-namespace") Route(fixture, "Elsewhere." + Failure);
        var candidate = Request(fixture, Reverse, scenario == "wrong-receipt" ? "receipt_id=other" : "");
        Assert.False(candidate.Eligible);
        Assert.Equal(Reason.MissingCitation, Assert.Single(Assert.Single(candidate.Paths).Reasons).Code);
    }

    [Theory]
    [InlineData(Fixture.Denied, "Denylisted")]
    [InlineData(".orchestrator/state.json", "ProtectedMetadata")]
    [InlineData("src/Absent.cs", "MissingNotPermitted")]
    public void Restrictions(string path, string expected)
    {
        using var fixture = new Fixture();
        Branch(fixture);
        Write(fixture, Fixture.Denied, "class ChangedPolicy {}");
        Git(fixture, "commit", "-am", "Change denied file");
        Route(fixture);
        var candidate = Request(fixture, path);
        Assert.False(candidate.Eligible);
        var result = Assert.Single(candidate.Paths);
        Assert.Null(result.Grounding);
        var codes = result.Reasons.Select(reason => reason.Code);
        if (expected == nameof(Reason.ProtectedMetadata))
            Assert.Equal(new[] { Reason.ProtectedMetadata, Reason.MissingNotPermitted, Reason.MissingCitation }, codes);
        else
            Assert.Equal(new[] { Enum.Parse<Reason>(expected), Reason.MissingCitation }, codes);
    }

    [Fact]
    public async Task LandingReplay()
    {
        using var fixture = new Fixture();
        Write(fixture, Refile, "namespace Suite; class RevertedLandingRefileIntentTests {}");
        Write(fixture, Status, "class ConductorStatusLatestLandingSourceTests {}");
        Git(fixture, "add", "tests");
        Git(fixture, "commit", "-m", "Seed landing tests");
        Route(fixture, "Suite.RevertedLandingRefileIntentTests.Refile,ConductorStatusLatestLandingSourceTests.Load");
        var request = fixture.WorkerRequest($"May I edit `{Refile}` and `{Status}` to fix setup?");
        await fixture.RunAuthor("scope-add: Fix setup.");
        var applied = await fixture.Apply(Assert.Single(await fixture.Pending()));

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.True(request.IsCompleted);
        var brief = fixture.Goal.AuthoritativeBrief.Text;
        Assert.Contains(Fixture.ScopePrefix + Refile, brief);
        Assert.Contains(Fixture.ScopePrefix + Status, brief);
        Assert.Contains(Constraint, brief);
        var decisions = fixture.GrantDecisions();
        Assert.Equal(2, decisions.Length);
        Assert.All(decisions, decision =>
        {
            Assert.Contains(new PolicyDecisionFact("citationSource", Receipt), decision.Facts);
            var purpose = Assert.Single(decision.Facts, fact => fact.Name == "purpose").Value;
            Assert.Contains("RevertedLandingRefileIntentTests", purpose);
            Assert.Contains("ConductorStatusLatestLandingSourceTests", purpose);
            Assert.Contains(Constraint, purpose);
        });
    }
}
