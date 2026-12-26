using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;

public sealed class DecisionContextHandoffKindsTests
{
    [Fact]
    public void DecisionsRoundTripOperatorAndOrderedEvidence()
    {
        AssertDecision("loop-handoff", "LOOP_HANDOFF_FAILED tick=4 goal=abcdef12 phase=handoff reason=timeout",
            [new("tick", "4"), new("goal", "abcdef12"), new("phase", "handoff"), new("reason", "timeout")]);
        AssertDecision("train-receipt-released", "TRAIN_RECEIPT_RELEASED train=t1 receipt=r1 reason=hold-limit",
            [new("train", "t1"), new("receipt", "r1"), new("reason", "hold-limit")]);
        AssertDecision("train-receipt-expired", "TRAIN_RECEIPT_EXPIRED train=t1 receipt=r1 invalidation=UnusedPassedExpired lastDecline=\"no decline recorded\"",
            [new("train", "t1"), new("receipt", "r1"), new("invalidation", "UnusedPassedExpired lastDecline=\"no decline recorded\"")]);
        AssertDecision("train-receipt-member-refused", "TRAIN_RECEIPT_MEMBER_REFUSED tick=7 train=t1 receipt=r1 goal=abcdef12 reason=stale",
            [new("tick", "7"), new("train", "t1"), new("receipt", "r1"), new("goal", "abcdef12"), new("reason", "stale")]);
        AssertDecision("cohort-attribution-retracted", "COHORT_ATTRIBUTION_RETRACTED goal=11111111 earlier=e later=l tests=3",
            [new("goal", "11111111"), new("earlier", "e"), new("later", "l"), new("tests", "3")]);
        AssertDecision("test-impact-headroom-low", "TEST_IMPACT_HEADROOM_LOW goal=abcdef12 candidate=c main=m bound=selection count=90 cap=100",
            [new("goal", "abcdef12"), new("candidate", "c"), new("main", "m"), new("bound", "selection"), new("count", "90"), new("cap", "100")]);
    }

    [Theory]
    [InlineData("rebase-automerge", "REBASE_CONFLICT_AUTOMERGE goal=g result=refused", "result", "refused",
        "REBASE_CONFLICT_AUTOMERGE goal=g result=merged")]
    [InlineData("main-full-verification", "MAIN_FULL_VERIFICATION_HOLD goal=g reason=failed", "reason", "failed",
        "MAIN_FULL_VERIFICATION result=passed commit=abc")]
    [InlineData("adopted-build-push", "ADOPTED_BUILD_PUSH_HELD goal=g reason=secret-scan", "reason", "secret-scan",
        "ADOPTED_BUILD_PUSHED commit=abc remote=origin added_lines=4")]
    public void OnlyDecisionsCarryContext(string kind, string decision, string key, string value, string outcome)
    {
        AssertDecision(kind, decision, [new("goal", "g"), new(key, value)]);
        Assert.Equal(ConductEventOperatorClassifier.Outcome, ConductEventOperatorClassifier.Classify(kind, outcome));
        Assert.Null(RoundTrip(kind, outcome, expectContext: false).DecisionContext);
    }

    [Fact]
    public void GoalProgressSuppressesContextForTheSameDecision()
    {
        const string kind = "train-receipt-held";
        const string detail = "TRAIN_RECEIPT_HELD tick=7 train=t1 receipt=r1 member=abcdef12 reason=landing-held heldTicks=3";
        AssertDecision(kind, detail, [new("tick", "7"), new("train", "t1"), new("receipt", "r1"),
            new("member", "abcdef12"), new("reason", "landing-held heldTicks=3")]);

        var progress = new GoalProgressEventFields(WaitsOn: "Author");
        var source = RoundTrip(kind, detail, expectContext: false, progress);
        Assert.Equal(progress, source.GoalProgress);
        Assert.Null(source.DecisionContext);
    }

    [Fact]
    public void AbandonedSupervisorHandoffRoundTripsDecodedStrings()
    {
        const string reason = "Cannot open file: \"handoff\" is locked";
        const string inboundPath = @"C:\state\handoff.json";
        var payload = JsonSerializer.Serialize(new { reason, inboundPath });
        AssertDecision("supervisor-handoff", "SUPERVISOR_HANDOFF_ABANDONED " + payload,
            [new("reason", reason), new("inboundPath", inboundPath)]);
    }

    [Fact]
    public void AbandonedSupervisorHandoffPreservesOrderedNonNullJsonTokens()
    {
        const string detail = """SUPERVISOR_HANDOFF_ABANDONED {"ratio":1.50,"retry":false,"note":null,"target":{"pid": 42},"tags":["a", "b"],"retry":true}""";
        AssertDecision("supervisor-handoff", detail,
            [new("ratio", "1.50"), new("retry", "false"), new("target", """{"pid": 42}"""),
             new("tags", """["a", "b"]"""), new("retry", "true")]);
    }

    [Theory]
    [InlineData("SUPERVISOR_HANDOFF_ABANDONED")]
    [InlineData("""SUPERVISOR_HANDOFF_ABANDONED {"reason":""")]
    [InlineData("SUPERVISOR_HANDOFF_ABANDONED [1]")]
    [InlineData("SUPERVISOR_HANDOFF_ABANDONED {} trailing")]
    [InlineData("SUPERVISOR_HANDOFF_ABANDONED reason=missing {}")]
    public void AbandonedSupervisorHandoffWithoutValidObjectKeepsEmptyContext(string detail)
    {
        AssertDecision("supervisor-handoff", detail, []);
    }

    [Fact]
    public void NonDecisionSupervisorHandoffOmitsContext()
    {
        const string detail = """SUPERVISOR_HANDOFF {"fromCommit":"abc","toCommit":"def"}""";
        Assert.Null(RoundTrip("supervisor-handoff", detail, expectContext: false).DecisionContext);
    }

    private static void AssertDecision(string kind, string detail, DecisionEvidenceEntry[] evidence)
    {
        var source = RoundTrip(kind, detail, expectContext: true);
        Assert.Equal(new DecisionEventContext("Operator", evidence), source.DecisionContext);
    }

    private static OwnerConductEvent RoundTrip(string kind, string detail, bool expectContext, GoalProgressEventFields? progress = null)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "conduct-events.log");
            var writer = new ConductEventLogWriter(path, utcNow: () => DateTimeOffset.UnixEpoch);
            if (progress is null)
                Assert.True(writer.AppendRequired(kind, "abcdef12", detail));
            else
                writer.AppendGoalProgress(kind, "abcdef12", detail, progress);

            var line = Assert.Single(File.ReadAllLines(path));
            using var document = JsonDocument.Parse(line);
            Assert.Equal(expectContext, document.RootElement.TryGetProperty("decisionContext", out _));
            Assert.True(ConductEventFileSource.TryParse(line, out var source));
            Assert.Equal(detail, source!.Detail);
            return source;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
