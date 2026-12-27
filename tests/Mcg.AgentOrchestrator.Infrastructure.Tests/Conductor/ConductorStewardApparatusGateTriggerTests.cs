using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Each test owns its goal, gate artifacts, SQLite store and conduct log.
public sealed class ConductorStewardApparatusGateTriggerTests : IDisposable
{
    private const string Head = StewardCaseGHarness.Sha;
    private const string Attempt = "12345678-gate-20261226000000000-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly StewardCaseGHarness _h = new();
    private readonly ConductorStewardHost _host;
    private readonly AdjudicationEvidenceResolver _resolver;

    public ConductorStewardApparatusGateTriggerTests()
    {
        _resolver = new AdjudicationEvidenceResolver(_h.Root);
        _host = new ConductorStewardHost(_h.Triggers,
            new ConductorStewardTriggerDetector(apparatusGate: new ConductorStewardApparatusGateDetector(_h.Root)),
            _h.Model, _h.Intents, _resolver, _ => 7, _ => _h.Root,
            new GoalLifecycleEventWriter(Path.Combine(_h.Root, "lifecycle")),
            new ConductEventLogWriter(_h.ConductPath), utcNow: () => _h.Clock.UtcNow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceTick_QualifiedLanes_SubmitsOneResolvableRegate(bool includeFlake)
    {
        FailGate(includeFlake ? [Environmental(), Unknown("beta")] : [Environmental()], flake: includeFlake);
        _host.ServiceTick(_h.Kernel);
        _host.ServiceTick(_h.Kernel);

        var intent = Assert.Single(await _h.Intents.ListForGoalAsync(_h.Goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("reopen-regate", payload.Shape);
        Assert.Equal("reversible-with-cost", payload.Reversibility);
        Assert.Contains($"acceptance-attempt:{Attempt}", payload.EvidenceReferences);
        Assert.Contains("focused-evidence:focused-green", payload.EvidenceReferences);
        Assert.Contains("lane-classification=alpha|apparatus-or-environment", payload.EvidenceReferences);
        Assert.Contains("lane-signature=alpha|Namespace.Tests.Fixture", payload.EvidenceReferences);
        Assert.StartsWith("steward-case=I trigger=", payload.Precedent);
        Assert.Equal(0, _h.Model.Calls);
        if (includeFlake) Assert.Contains("lane-classification=beta|flake-denied", payload.EvidenceReferences);
        Assert.All(payload.EvidenceReferences, reference =>
            Assert.True(_resolver.TryResolve(reference, _h.Goal, payload, out _), reference));
        Assert.Null(ConductorStewardSubmitAdmission.Evaluate(_h.Goal, _h.Target, payload, _h.Clock.UtcNow, _ => 7));
        Assert.False(ConductorStewardApparatusGateDetector.Admits(_h.Goal, payload with
        {
            EvidenceReferences = [.. payload.EvidenceReferences, "steward-case=G"]
        }));
        Assert.False(ConductorStewardApparatusGateDetector.Admits(_h.Goal, payload with
        {
            EvidenceReferences = ["steward-case=I", "branch-head=other"]
        }));

        var coordinator = new OperatorIntentCoordinator(_h.Intents, utcNow: () => _h.Clock.UtcNow,
            decisions: CollaborationItemStore.ForDirectory(_h.Root), goalStateVersionResolver: _ => 7,
            evidenceResolver: _resolver, hasLiveAcceptanceAttempt: _ => false, goalHeadResolver: _ => Head);
        Assert.True(coordinator.ExecutePending(_h.Kernel, _h.Goal).MutatedGoalState);
        coordinator.CompletePersisted([_h.Goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await _h.Intents.GetAsync(intent.Id))!.Status);
    }

    [Fact]
    public async Task ServiceTick_UnmatchedSignature_NamesLaneAndSignatureOnce()
    {
        FailGate([Unknown("gamma")]);
        await AssertEscalation("unmatched-signature", "lane=gamma cause=unattributed signature=Namespace.Tests.Fixture");
    }

    [Fact]
    public async Task ServiceTick_MixedCandidateAndApparatus_Escalates()
    {
        FailGate([Environmental(), new("beta", AcceptanceFailureOrigin.Introduced, "candidate regression")]);
        await AssertEscalation("mixed-candidate-apparatus", "lane=beta cause=candidate");
    }

    [Theory]
    [InlineData(PreReviewEvidenceDisposition.Red, Head, "focused-evidence-not-passed")]
    [InlineData(null, Head, "focused-evidence-missing")]
    [InlineData(PreReviewEvidenceDisposition.Green, "older", "focused-evidence-stale-head")]
    public async Task ServiceTick_WithoutPassingCandidateEvidence_Escalates(
        PreReviewEvidenceDisposition? disposition, string sha, string reason)
    {
        FailGate([Environmental()], disposition, sha);
        await AssertEscalation(reason, "lane=alpha cause=apparatus-or-environment");
    }

    [Fact]
    public async Task ServiceTick_Verifying_DoesNotTrigger()
    {
        FailGate([Environmental()], transitionToFailed: false);
        Assert.Equal(GoalStatus.Verifying, _h.Goal.Status);
        Assert.Equal(Attempt, _h.Goal.LatestAcceptanceFailure?.AttemptId);
        Assert.Null(new ConductorStewardApparatusGateDetector(_h.Root).Detect(_h.Goal));
        _host.ServiceTick(_h.Kernel);
        Assert.Empty(await _h.Intents.ListForGoalAsync(_h.Goal.Id.Value));
        Assert.Null(_h.Goal.CurrentHold);
        if (File.Exists(_h.ConductPath))
            Assert.DoesNotContain("goal-escalation", File.ReadAllText(_h.ConductPath));
    }

    [Fact]
    public async Task ServiceTick_MissingLatestAttempt_EscalatesDespiteEarlierMatch()
    {
        FailGate([Environmental()]);
        _h.Kernel.RecordAcceptanceFailure(_h.Goal.Id, ["alpha"], Head, attemptId: "missing");
        await AssertEscalation("attempt-unreadable", "attempt=missing");
    }

    [Fact]
    public void Detect_AlreadyObservedCollectionGuard_SuppressesApparatus()
    {
        FailGate([Environmental()]);
        var detector = new ConductorStewardTriggerDetector(
            apparatusGate: new ConductorStewardApparatusGateDetector(_h.Root));
        Assert.Contains(detector.Detect(_h.Goal), t => t.Kind == ConductorStewardTriggerKind.AcceptanceApparatusGateFailure);
        var subsequent = detector.Detect(_h.Goal, (kind, _, _) =>
            kind != ConductorStewardTriggerKind.AcceptanceCollectionGuardClass);
        Assert.DoesNotContain(subsequent, t => t.Kind == ConductorStewardTriggerKind.AcceptanceApparatusGateFailure);
    }

    [Fact]
    public async Task ServiceTick_UnresolvableAttemptReceipt_Escalates()
    {
        FailGate([Environmental()]);
        File.WriteAllText(Path.Combine(_h.Root, "acceptance-gate-attempts", _h.Goal.Id.Value, Attempt + ".attempt.json"),
            """{"attemptId":"different","executionProtocol":"in-process"}""");
        await AssertEscalation("evidence-reference-unresolved", $"acceptance-attempt:{Attempt}");
    }

    private async Task AssertEscalation(string reason, string detail)
    {
        _host.ServiceTick(_h.Kernel);
        _host.ServiceTick(_h.Kernel);
        Assert.Empty(await _h.Intents.ListForGoalAsync(_h.Goal.Id.Value));
        Assert.NotNull(_h.Goal.CurrentHold);
        var blocker = _h.Goal.CurrentHold.Blocker;
        Assert.Contains("steward-owner-question case=I", blocker);
        Assert.Contains(reason, blocker);
        Assert.Contains(detail, blocker);
        Assert.Single(File.ReadLines(_h.ConductPath), line => line.Contains("goal-escalation"));
    }

    private static AcceptanceCheckAttribution Environmental() =>
        new("alpha", AcceptanceFailureOrigin.Unattributed, "agent failed", AcceptanceFailureCause.EnvironmentalApparatus);

    private static AcceptanceCheckAttribution Unknown(string name) =>
        new(name, AcceptanceFailureOrigin.Unattributed, "unrecognized");

    private void FailGate(AcceptanceCheckAttribution[] checks,
        PreReviewEvidenceDisposition? disposition = PreReviewEvidenceDisposition.Green,
        string sha = Head, bool flake = false, bool transitionToFailed = true)
    {
        var goal = _h.Goal;
        if (disposition is { } result)
        {
            var green = result == PreReviewEvidenceDisposition.Green;
            _h.Target.RecordPreReviewEvidence(new PreReviewEvidenceReceipt(goal.Id.Value, 1, sha,
                ["Fixture"], result, green ? 1 : 0, green ? 0 : 1, [], [], "focused",
                "focused-green", _h.Clock.UtcNow));
        }
        var lanes = checks.Select(c => c.CheckName).ToArray();
        if (transitionToFailed)
        {
            Assert.True(_h.Kernel.ReconcileGoalAcceptanceFailed(goal.Id, lanes, "gate failed", Head,
                checkAttributions: checks));
        }
        _h.Kernel.RecordAcceptanceFailure(goal.Id, lanes, Head, checkAttributions: checks, attemptId: Attempt);
        var directory = Directory.CreateDirectory(Path.Combine(_h.Root, "acceptance-gate-attempts", goal.Id.Value));
        var prefix = Path.Combine(directory.FullName, Attempt);
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new { attemptId = Attempt, executionProtocol = "in-process" }));
        File.WriteAllText(prefix + ".result.json", JsonSerializer.Serialize(new
        {
            kind = "accepted",
            acceptance = new
            {
                passed = false, failedChecks = lanes,
                checkAttributions = checks.Select(c => new { checkName = c.CheckName, origin = (int)c.Origin,
                    cause = (int)c.Cause, evidence = c.Evidence })
            }
        }));
        File.WriteAllText(prefix + ".out.log", flake
            ? "LANE_RERUN lane=\"beta\" outcome=flake\nLANE_RERUN_CREDIT_DENIED lane=\"beta\" reason=no-cross-goal-history\n"
            : "");
        foreach (var lane in lanes)
            File.WriteAllText($"{prefix}.{lane}.trx", """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult testId="1" testName="Namespace.Tests.Fixture" outcome="Failed" duration="00:00:01"/></Results>
                  <TestDefinitions><UnitTest id="1"><TestMethod className="Namespace.Tests" name="Fixture"/></UnitTest></TestDefinitions>
                </TestRun>
                """);
    }

    public void Dispose()
    {
        _host.Stop();
        _h.Dispose();
    }
}
