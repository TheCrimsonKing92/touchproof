using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = AuthorWorkerFileRequestGrantTests.Fixture;
using static Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility;

public sealed class AuthorScopeGrantCeilingRaiseTests
{
    private const string Raise = "Raise the ceiling entry to fit one new test";

    [Fact]
    public void Explicit_raise_purpose_is_refused_as_a_ceiling_raise() =>
        AssertRaise(Raise);

    [Fact]
    public void Reworded_measured_count_purpose_is_refused_as_a_ceiling_raise() =>
        AssertRaise("set the row for ConductorDriverTestsDispatchRecovery.cs to its new measured count");

    [Theory]
    [InlineData("")]
    [InlineData("Requested file change")]
    [InlineData("Update the row")]
    [InlineData("Tighten")]
    [InlineData("Remove the entry")]
    public void Missing_or_fallback_purpose_is_refused_as_a_ceiling_raise(string purpose)
    {
        Assert.True(AuthorSourceSizeCeilingGrantPolicy.IsCeilingRaise(SourceSizeRatchet.SourcePath, purpose));
        AssertRaise(purpose);
    }

    [Theory]
    [InlineData("and raise the entry for the new test")]
    [InlineData("and increase the limit")]
    [InlineData("then bump the row")]
    [InlineData("and grow another row")]
    [InlineData("and set the row to its measured count")]
    [InlineData("and update for a new test")]
    [InlineData("to fit new code")]
    [InlineData("without raising another ceiling")]
    [InlineData("and rename the key")]
    [InlineData("`and raise another row`")]
    [InlineData("raise.cs:1")]
    public void Purpose_mixing_lowering_with_a_raise_is_refused_as_a_ceiling_raise(string extra) =>
        AssertRaise($"Lower the stale entry {extra}");

    [Theory]
    [InlineData("Lower the ceiling entry for the retightened test file to its smaller size")]
    [InlineData("Tighten the ceiling for Example.cs.")]
    [InlineData("Lower the row and remove the retired entry")]
    public void Lowering_purpose_stays_eligible(string purpose)
    {
        var candidate = Evaluate(purpose).Candidate;
        Assert.True(candidate.Eligible, candidate.Describe());
    }

    [Fact]
    public void Retired_entry_removal_purpose_stays_eligible()
    {
        var candidate = Evaluate("Remove the retired entry for a deleted source file").Candidate;
        Assert.True(candidate.Eligible, candidate.Describe());
    }

    [Fact]
    public void Other_paths_keep_their_eligibility_under_a_raise_purpose()
    {
        Assert.False(AuthorSourceSizeCeilingGrantPolicy.IsCeilingRaise(Fixture.Source, Raise));
        var candidate = Evaluate(Raise, Fixture.Source).Candidate;
        Assert.True(candidate.Eligible, candidate.Describe());
    }

    [Fact]
    public void Ceiling_raise_is_a_repairable_typed_decline_naming_extraction()
    {
        var (request, candidate) = Evaluate(Raise);
        var classification = AuthorGrantRepairClassifier.Classify(candidate);
        Assert.True(classification.AllRepairable);
        Assert.Equal(ReasonCode.CeilingRaise, Assert.Single(classification.Repairable).Code);
        var decline = AuthorGrantRepairClassifier.Decline(request, classification.Repairable);
        Assert.StartsWith("author-grant-repair:", decline);
        using var json = JsonDocument.Parse(decline.Split('\n', 2)[1]);
        var defect = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal("CeilingRaise", defect.GetProperty("Code").GetString());
        Assert.Equal(SourceSizeRatchet.SourcePath, defect.GetProperty("Path").GetString());
        var detail = defect.GetProperty("Detail").GetString()!;
        Assert.Contains("Extract", detail);
        Assert.Contains("new type in its own file", detail);
        Assert.Contains("new class whose name starts with the parent class name", detail);
    }

    private static void AssertRaise(string purpose)
    {
        var candidate = Evaluate(purpose).Candidate;
        Assert.False(candidate.Eligible);
        Assert.Equal(ReasonCode.CeilingRaise, Assert.Single(Assert.Single(candidate.Paths).Reasons).Code);
    }

    private static (HumanInputRequest Request, Candidate Candidate) Evaluate(
        string purpose, string path = SourceSizeRatchet.SourcePath)
    {
        using var fixture = new Fixture(AgentRole.Planner);
        using var repository = new GoalRepositoryWorktreeProvisionerFixture();
        Fixture.CommitFiles(repository, path);
        var request = fixture.Kernel.RequestHumanInputDeduplicated(fixture.Goal.Id, fixture.Goal.Tasks.Single().Id,
            $"Defect: {purpose}\nEvidence: {path}:1", HumanWaitKind.PlannerBriefAmendment,
            amendmentCriterionIndex: 1, amendmentProposedText: $"Criterion 1 unchanged. Scope adds `{path}`").Request;
        var candidate = Assert.IsType<Candidate>(ForRequest(request, fixture.Goal, _ => repository.CheckoutPath));
        return (request, candidate);
    }
}
