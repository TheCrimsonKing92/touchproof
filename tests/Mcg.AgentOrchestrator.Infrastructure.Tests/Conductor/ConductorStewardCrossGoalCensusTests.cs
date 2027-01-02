using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Policy = Mcg.AgentOrchestrator.App.Orchestration.ConductorStewardActionPolicy;

// Each case owns its attempts, goal and focused receipts.
public sealed class ConductorStewardCrossGoalCensusTests : IDisposable
{
    private const string Head = StewardCaseGHarness.Sha;
    private const string Candidate = "12345678";
    private const string Test = "Namespace.Tests.Fixture";
    private readonly StewardCaseGHarness _h = new();
    private string Attempts => Path.Combine(_h.Root, "acceptance-gate-attempts");

    [Fact]
    public void Detect_CrossGoalFailuresAndPass_RegatesWithDistinctGoals()
    {
        FailCandidate();
        QualifyingHistory();
        WriteAttempt("bbbbbbbb", 4, "Failed");
        var trigger = Detect();
        Assert.Contains("apparatus-gate=regate", trigger.EvidenceReferences);
        Assert.Contains("focused-evidence:focused-green", trigger.EvidenceReferences);
        Assert.Contains($"cross-goal-census={Test}|failed-goals=2|passed-goals=1", trigger.EvidenceReferences);
        var payload = Payload(trigger);
        var resolver = new AdjudicationEvidenceResolver(_h.Root);
        Assert.All(trigger.EvidenceReferences, reference =>
            Assert.True(resolver.TryResolve(reference, _h.Goal, payload, out _), reference));
        Assert.Null(ConductorStewardSubmitAdmission.Evaluate(_h.Goal, _h.Target, payload, _h.Clock.UtcNow, _ => 7));
    }

    [Fact]
    public void Classify_CensusRegateRequiresBranchHead()
    {
        FailCandidate();
        QualifyingHistory();
        var trigger = Detect();
        Assert.Contains("apparatus-gate=regate", trigger.EvidenceReferences);
        var payload = Payload(trigger);
        Assert.Equal(Policy.Apparatus, Policy.Classify(_h.Goal, _h.Target, payload, _h.Clock.UtcNow));
        var stripped = payload with
        {
            EvidenceReferences = trigger.EvidenceReferences.Where(r => !r.StartsWith("branch-head=", StringComparison.Ordinal)).ToArray()
        };
        Assert.Equal(Policy.OtherRegate, Policy.Classify(_h.Goal, _h.Target, stripped, _h.Clock.UtcNow));
    }

    [Theory]
    [InlineData("bbbbbbbb", "cccccccc", "NotExecuted")]
    [InlineData(Candidate, Candidate, "Passed")]
    [InlineData("bbbbbbbb", "bbbbbbbb", "Passed")]
    public void Detect_InsufficientDistinctOutcomes_Escalates(string first, string second, string outcome)
    {
        FailCandidate();
        WriteAttempt(first, 1, "Failed");
        WriteAttempt(second, 2, "Failed");
        WriteAttempt("dddddddd", 3, outcome);
        AssertEscalation();
    }

    [Theory]
    [InlineData(null, Head)]
    [InlineData(PreReviewEvidenceDisposition.Green, "older")]
    [InlineData(PreReviewEvidenceDisposition.Red, Head)]
    public void Detect_MissingStaleOrRedReceipt_Escalates(PreReviewEvidenceDisposition? disposition, string sha)
    {
        FailCandidate(disposition, sha);
        QualifyingHistory();
        AssertEscalation();
    }

    [Fact]
    public void Detect_PartialDiscovery_EscalatesDespiteQualifyingHistory()
    {
        FailCandidate();
        QualifyingHistory();
        File.WriteAllText(Path.Combine(Attempts, "bbbbbbbb-goal", "stray.trx"), "");
        AssertEscalation();
    }

    [Fact]
    public void Census_FileInsteadOfDirectory_ReportsUnreadableWindow()
    {
        File.WriteAllText(Attempts, "");
        var result = ConductorStewardCrossGoalFailureCensus.Evaluate(_h.Root, Candidate, [Test]);
        Assert.False(string.IsNullOrWhiteSpace(result.Unreadable));
        Assert.False(result.Positive);
        Assert.False(Assert.Single(result.Tests).Positive);
    }

    private ConductorStewardTrigger Detect() =>
        Assert.IsType<ConductorStewardTrigger>(new ConductorStewardApparatusGateDetector(_h.Root).Detect(_h.Goal));

    private void AssertEscalation()
    {
        var references = Detect().EvidenceReferences;
        Assert.Contains("apparatus-gate=escalate", references);
        Assert.Contains("apparatus-reason=candidate-attributed", references);
        Assert.DoesNotContain("apparatus-gate=regate", references);
    }

    private AdjudicateOperatorIntentPayload Payload(ConductorStewardTrigger trigger) =>
        new("reopen-regate", trigger.Evidence, trigger.EvidenceReferences, 7, _h.Root,
            Precedent: ConductorStewardApparatusGateDetector.PrecedentPrefix + trigger.Identity);

    private void FailCandidate(PreReviewEvidenceDisposition? disposition = PreReviewEvidenceDisposition.Green, string sha = Head)
    {
        var goal = _h.Goal;
        if (disposition is { } receipt)
        {
            var green = receipt == PreReviewEvidenceDisposition.Green;
            _h.Target.RecordPreReviewEvidence(new PreReviewEvidenceReceipt(goal.Id.Value, 1, sha,
                ["Fixture"], receipt, green ? 1 : 0, green ? 0 : 1, [], [], "focused", "focused-green", _h.Clock.UtcNow));
        }
        var checks = new[] { new AcceptanceCheckAttribution("alpha", AcceptanceFailureOrigin.Introduced, "candidate regression") };
        Assert.True(_h.Kernel.ReconcileGoalAcceptanceFailed(goal.Id, ["alpha"], "gate failed", Head, checkAttributions: checks));
        var id = WriteAttempt(Candidate, 5, "Failed");
        _h.Kernel.RecordAcceptanceFailure(goal.Id, ["alpha"], Head, checkAttributions: checks, attemptId: id);
    }

    private void QualifyingHistory()
    {
        WriteAttempt("bbbbbbbb", 1, "Failed");
        WriteAttempt("cccccccc", 2, "Failed");
        WriteAttempt("dddddddd", 3, "Passed");
    }

    private string WriteAttempt(string goal, int day, string outcome)
    {
        var id = $"{goal}-gate-2026122{day}000000000-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var folder = Directory.CreateDirectory(Path.Combine(Attempts, goal == Candidate ? _h.Goal.Id.Value : $"{goal}-goal"));
        var prefix = Path.Combine(folder.FullName, id);
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new { attemptId = id, executionProtocol = "in-process" }));
        var passed = outcome == "Passed";
        File.WriteAllText(prefix + ".result.json", JsonSerializer.Serialize(new
        {
            kind = "accepted",
            acceptance = new { passed, failedChecks = passed ? Array.Empty<string>() : new[] { "alpha" } }
        }));
        File.WriteAllText(prefix + ".out.log", "");
        File.WriteAllText($"{prefix}.{AcceptanceArtifactFileNames.Slug("alpha")}.trx", $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testId="1" testName="{Test}" outcome="{outcome}" duration="00:00:01"/></Results>
              <TestDefinitions><UnitTest id="1"><TestMethod className="Namespace.Tests" name="Fixture"/></UnitTest></TestDefinitions>
            </TestRun>
            """);
        return id;
    }

    public void Dispose() => _h.Dispose();
}
