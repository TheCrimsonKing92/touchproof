using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit.Sdk;
using static WorkflowDecisionCoverageRatchetTests;

// Parallel-safe: reads verified sources and uses in-memory fixtures and injected driver effects.
public sealed class WorkflowDecisionStageConventionTests
{
    private static readonly string[] StageScope =
    [
        "ConductorDriver.AcceptanceLanding.cs : ExecuteLanding",
        "ConductorDriver.AcceptanceLanding.cs : ExecuteVerifying",
        "ConductorDriver.LifecycleEntryDecisions.cs : ExecuteCreateWorkspace",
        "ConductorDriver.cs : ExecuteDispatchAndStart"
    ];

    private static readonly string[] StageAllowList =
    [
        "ConductorDriver.cs : ExecuteDispatchAndStart : Failed dispatch recovery still delegates to the undecided escalation factory."
    ];

    // Member keys alone cannot detect another undecided branch in an allowed member.
    // ExecuteDispatchAndStart: failed dispatch recovery, plus the call to
    // PostIntegrationFindingRerun.ReconcilePostIntegrationFindings. That helper's holds carry a
    // decision through HoldPostIntegrationFindingRerun, but the scanner classifies helpers by
    // their own body only, so it counts the call as undecided.
    private static readonly IReadOnlyDictionary<string, int> StageSiteCounts =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ConductorDriver.cs : ExecuteDispatchAndStart"] = 2
        };

    [Fact]
    public void StageExecutors_CurrentSources_EnforceDecisionContract()
    {
        var sources = ReadSources();
        foreach (var key in StageScope)
        {
            var parts = key.Split(" : ");
            var source = Assert.Single(sources.Where(s => s.FileName == parts[0]));
            Assert.True(Regex.IsMatch(source.Text,
                $@"\bConductorAdvanceResult\s+{Regex.Escape(parts[1])}\s*\("),
                $"Missing stage declaration: {key}");
        }
        AssertStageContract(sources, StageAllowList, AllowList, StageSiteCounts);
    }

    [Theory]
    [InlineData("ConductorDriver.LifecycleEntryDecisions.cs", "ExecuteCreateWorkspace", "Held")]
    [InlineData("ConductorDriver.LifecycleEntryDecisions.cs", "ExecuteCreateWorkspace", "Escalated")]
    [InlineData("ConductorDriver.cs", "ExecuteDispatchAndStart", "Held")]
    [InlineData("ConductorDriver.cs", "ExecuteDispatchAndStart", "Escalated")]
    [InlineData("ConductorDriver.AcceptanceLanding.cs", "ExecuteVerifying", "Held")]
    [InlineData("ConductorDriver.AcceptanceLanding.cs", "ExecuteVerifying", "Escalated")]
    [InlineData("ConductorDriver.AcceptanceLanding.cs", "ExecuteLanding", "Held")]
    [InlineData("ConductorDriver.AcceptanceLanding.cs", "ExecuteLanding", "Escalated")]
    public void StageMember_UndecidedOutcome_FailsAndNamesMember(
        string file, string member, string outcome)
    {
        var source = Fixture(member, $"return new ConductorAdvanceOutcome.{outcome}(state, \"x\");");
        var failure = Assert.Throws<XunitException>(() =>
            AssertStageContract([(file, source)], [], [], new Dictionary<string, int>()));
        Assert.Contains($"{file} : {member}", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteVerifying_AttachedDecision_Passes()
    {
        var source = Fixture("ExecuteVerifying",
            "return MakeResult(new ConductorAdvanceOutcome.Held(state, \"x\") { Decision = decision.ToRecord() });");
        AssertStageContract([("ConductorDriver.AcceptanceLanding.cs", source)],
            [], [], new Dictionary<string, int>());
    }

    [Fact]
    public void AllowList_RemovedMember_FailsAsStale()
    {
        const string key = "ConductorDriver.AcceptanceLanding.cs : ExecuteVerifying";
        var entries = new[] { $"{key} : Existing hold awaiting attribution." };
        var counts = new Dictionary<string, int> { [key] = 1 };
        var source = Fixture("ExecuteVerifying", "return new ConductorAdvanceOutcome.Held(state, \"x\");");
        AssertStageContract([("ConductorDriver.AcceptanceLanding.cs", source)], entries, entries, counts);
        var failure = Assert.Throws<XunitException>(() => AssertStageContract(
            [("ConductorDriver.AcceptanceLanding.cs", "partial class ConductorDriver { }")],
            entries, entries, counts));
        Assert.Contains("Stale allow-list entries", failure.Message, StringComparison.Ordinal);
        Assert.Contains(key, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowedMember_AdditionalUndecidedSite_FailsCount()
    {
        const string file = "ConductorDriver.cs";
        const string member = "ExecuteDispatchAndStart";
        const string key = $"{file} : {member}";
        var entries = new[] { $"{key} : Existing exception." };
        var source = Fixture(member, """
            var first = new ConductorAdvanceOutcome.Held(state, "x");
            return new ConductorAdvanceOutcome.Escalated(state, "y");
            """);
        var failure = Assert.ThrowsAny<XunitException>(() => AssertStageContract(
            [(file, source)], entries, entries, new Dictionary<string, int> { [key] = 1 }));
        Assert.Contains($"{key} sites=2 expected=1", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AllowList_EmptyReason_Fails(string reason)
    {
        var entries = new[] { $"ConductorDriver.cs : ExecuteDispatchAndStart : {reason}" };
        var failure = Assert.ThrowsAny<XunitException>(() => AssertStageContract(
            [], entries, AllowList, StageSiteCounts));
        Assert.Contains("Invalid stage allow-list entry", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowList_UnsortedKeys_Fails()
    {
        string[] entries =
        [
            "ConductorDriver.cs : ExecuteDispatchAndStart : Existing dispatch exception.",
            "ConductorDriver.AcceptanceLanding.cs : ExecuteLanding : Fixture landing exception."
        ];
        var failure = Assert.ThrowsAny<XunitException>(() => AssertStageContract(
            [], entries, entries, entries.ToDictionary(EntryKey, _ => 1)));
        Assert.Contains("Stage allow-list keys must be sorted", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowList_MissingRepositoryEntry_Fails()
    {
        var key = StageScope[^1];
        var entries = new[] { $"{key} : Existing exception." };
        var failure = Assert.ThrowsAny<XunitException>(() => AssertStageContract(
            [], entries, [], new Dictionary<string, int> { [key] = 1 }));
        Assert.Contains($"Stage entry absent from repository allow-list: {key}",
            failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LandingFactoryCallSites_PassDecisionArgument()
    {
        string[] members =
        [
            "ConductorDriver.LandingCompletion.cs : Escalate",
            "ConductorDriver.LandingCompletionDecisions.cs : EscalateOrBeginConflictIntegration",
            "ConductorDriver.LandingCompletionDecisions.cs : CreateLandingCompletionEscalation",
            "ConductorDriver.LandingCompletionDecisions.cs : CreateLandingResultCompletionOutcome",
            "ConductorDriver.ParallelAcceptance.cs : EscalateParallelLandingAcceptance"
        ];
        var undecided = ScanSites(ReadSources(), requireEscalationDecisionArgument: true);
        Assert.Empty(undecided.Intersect(members, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("landing-escalation")]
    [InlineData("landing-completion-escalation")]
    [InlineData("landing-result-escalation")]
    [InlineData("parallel-candidate")]
    [InlineData("parallel-goal")]
    public void LandingFactoryCallers_AttachComputedDecisionAtConstruction(string caller)
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        ConductorDriverTests.PassVerification(kernel, goal, goal.Tasks.Single());
        var policy = ConductorAutonomyPolicy.Conservative;
        var recorded = new List<(GoalLifecycleState State, string Reason)>();
        void RecordEscalation(Goal _, GoalLifecycleState state, string reason) => recorded.Add((state, reason));

        PolicyDecisionRecord expected;
        ConductorAdvanceResult result;
        switch (caller)
        {
            case "landing-escalation":
                var rebase = new GoalWorktreeRebaseResult(
                    GoalWorktreeRebaseStatus.Conflict, "goal/test", "conflicts", ["src/A.cs", "src/B.cs"], null);
                expected = LandingRebasePolicy.Evaluate(new(
                    "pre-merge", rebase.UpdatedBranch, rebase.Status.ToString(), rebase.ConflictFiles, rebase.Message, true)).ToRecord();
                var rebaseDriver = ConductorDriverTests.MakeDriver(
                    rebaseOntoMain: _ => rebase, writeEscalation: RecordEscalation);
                result = rebaseDriver.CompleteParallelLandingAcceptance(
                    ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/A.cs"], "branch", "main"),
                    policy, AcceptanceVerificationSummary.PassedWithNoUnmetCriteria, out var leaseHeld);
                Assert.False(leaseHeld);
                break;
            case "landing-completion-escalation":
                expected = LandingCompletionPolicy.Evaluate(new LandingCompletionFacts
                {
                    ApparatusRun = false, RunPassed = false, UnmetCriteriaCount = 0, TimedOut = false,
                    FailureTail = " Acceptance output tail: check failed"
                }).ToRecord();
                var completionDriver = ConductorDriverTests.MakeDriver(
                    runAcceptanceSummary: _ => new AcceptanceVerificationSummary(false, [], FailureDetail: "  check failed  "),
                    writeEscalation: RecordEscalation);
                result = completionDriver.AdvanceOnce(goal, policy);
                break;
            case "landing-result-escalation":
                const string landingReason = "integration->main conflict";
                expected = new PolicyDecisionRecord("landing", "Escalate", 11, "landing-conflict", landingReason,
                    [new("conflictFile", "src/A.cs")]);
                var landingDecision = new LandingDecision.Escalate(landingReason) { Decision = expected };
                var landingDriver = ConductorDriverTests.MakeDriver(
                    land: g => new LandingResult(g.Id.Value, g.Id.Value[..8], landingDecision, "integration", false, "Held"),
                    writeEscalation: RecordEscalation);
                result = landingDriver.AdvanceOnce(goal, policy);
                break;
            case "parallel-candidate":
            case "parallel-goal":
                const string parallelReason = "background acceptance failed";
                expected = new PolicyDecisionRecord("parallel-acceptance", "Escalate", 2, "background-failed", parallelReason,
                    [new("branch", "branch"), new("main", "main")]);
                var parallelDriver = ConductorDriverTests.MakeDriver(writeEscalation: RecordEscalation);
                result = caller == "parallel-candidate"
                    ? parallelDriver.EscalateParallelLandingAcceptance(
                        ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/A.cs"], "branch", "main"),
                        policy, parallelReason, expected)
                    : parallelDriver.EscalateParallelLandingAcceptance(goal, policy, parallelReason, expected);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caller), caller, "Unknown landing caller.");
        }

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal((GoalLifecycleState.Verified, outcome.Reason), Assert.Single(recorded));
        var decision = Assert.IsType<PolicyDecisionRecord>(outcome.Decision);
        Assert.Equal(expected.Rung, decision.Rung);
        Assert.Equal(expected.DiscriminatingEvidence, decision.DiscriminatingEvidence);
        Assert.Equal(expected.Facts.ToArray(), decision.Facts.ToArray());
    }

    private static void AssertStageContract(
        IEnumerable<(string FileName, string Text)> sources, string[] entries,
        string[] repositoryEntries, IReadOnlyDictionary<string, int> siteCounts)
    {
        foreach (var entry in entries)
        {
            var parts = entry.Split(" : ", 3, StringSplitOptions.None);
            Assert.True(parts.Length == 3 && parts.All(p => !string.IsNullOrWhiteSpace(p)),
                $"Invalid stage allow-list entry: {entry}");
        }
        var keys = entries.Select(EntryKey).ToArray();
        Assert.True(keys.SequenceEqual(keys.Order(StringComparer.Ordinal)),
            "Stage allow-list keys must be sorted ordinally.");
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys, siteCounts.Keys.Order(StringComparer.Ordinal).ToArray());
        var repositoryKeys = repositoryEntries.Select(EntryKey).ToHashSet(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            Assert.Contains(key, StageScope);
            Assert.True(repositoryKeys.Contains(key),
                $"Stage entry absent from repository allow-list: {key}");
        }
        var found = ScanSites(sources).Where(key => StageScope.Contains(key, StringComparer.Ordinal)).ToArray();
        AssertCoverage(found, entries);
        AssertNoStaleEntries(found, entries);
        foreach (var key in keys)
        {
            var count = found.Count(site => site == key);
            Assert.True(siteCounts[key] > 0 && count == siteCounts[key],
                $"{key} sites={count} expected={siteCounts[key]}");
        }
    }

    private static string Fixture(string member, string body) => $$"""
        partial class ConductorDriver
        {
            private ConductorAdvanceResult {{member}}()
            {
                {{body}}
            }
        }
        """;
}
