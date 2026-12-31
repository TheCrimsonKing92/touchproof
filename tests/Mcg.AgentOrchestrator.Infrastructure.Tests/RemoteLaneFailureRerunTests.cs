using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecution.Scenario;

// Serializes the slot-pinned acceptance fixture with the other JobAccounting tests.
[Xunit.Collection(TestCollections.GoalAcceptanceRemoteExecutorSlots)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class RemoteLaneFailureRerunTests
{
    private const string Lane = "infrastructure tests: Lane 0";
    private const string FailingIdentity = "Lane0Tests.Executes";

    [Xunit.Fact]
    public Task AcceptedRemoteFailure_LocalRerunPasses_RecordsFlake() =>
        VerifyRerunAsync(rerunPasses: true, AcceptanceLaneRerunEvidence.Flake);

    [Xunit.Fact]
    public Task AcceptedRemoteFailure_LocalRerunFails_ConfirmsOnce() =>
        VerifyRerunAsync(rerunPasses: false, AcceptanceLaneRerunEvidence.ConfirmedFailure);

    [Xunit.Fact]
    public async Task RemoteRedWithoutIdentities_FallsBackToFullLocalLane()
    {
        using var scenario = CreateScenario();
        var executor = InstallRedExecutor(scenario, hasFailingIdentity: false);

        var (gate, console) = await CaptureGateAsync(scenario);

        Assert.Equal(Lane, Assert.Single(executor.Requests).Lane);
        var fallback = Assert.Single(scenario.Health(), row => row.Outcome == RemoteLaneOutcomeCode.RemoteRed);
        Assert.Equal("unattributed", fallback.FaultOwner);
        Assert.Single(scenario.LocalStarts, index => index == 0);
        var lane = Assert.Single(gate.Checks!, check => check.Name == Lane);
        Assert.True(lane.Passed, lane.ResultSummary);
        Assert.Null(lane.LaneRerun);
        Assert.True(gate.Passed);
        Assert.DoesNotContain(console.Split('\n'), line =>
            line.StartsWith("LANE_RERUN ", StringComparison.Ordinal) &&
            line.Contains("location=remote", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task AcceptedShapeWithoutIdentities_EmitsRemoteSkip()
    {
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck { Name = Lane, Type = "dotnet-test" };
        var first = new AcceptanceCheckResult(Lane, false, 1, null,
            CompletionDecision: new(false, AcceptanceShardCompletionPredicates.FailingTrx, false, 1, 1, 1, "Failed"),
            FailingTestIdentities: []);
        var lines = new List<string>();

        var result = await new AcceptanceLaneTestFailureRerun(emit: lines.Add).RunAsync(
            check, first, _ => throw new InvalidOperationException("A lane with no failing identities started a rerun."),
            _ => "first", location: "remote");

        Assert.Same(first, result);
        Assert.Equal($"LANE_RERUN_SKIPPED lane=\"{Lane}\" reason=no-failing-test-identities location=remote", Assert.Single(lines));
    }

    private static async Task VerifyRerunAsync(bool rerunPasses, string expectedOutcome)
    {
        using var scenario = CreateScenario();
        if (!rerunPasses)
        {
            scenario.RedLane = 0;
            scenario.LocalFailureTrxPath = Path.Combine(scenario.Root, "local-failure.trx");
        }
        var executor = InstallRedExecutor(scenario, hasFailingIdentity: true);

        var (gate, console) = await CaptureGateAsync(scenario);

        Assert.Equal(Lane, Assert.Single(executor.Requests).Lane);
        var lane = Assert.Single(gate.Checks!, check => check.Name == Lane);
        Assert.Equal(rerunPasses, lane.Passed);
        Assert.Equal(rerunPasses, gate.Passed);
        var evidence = Assert.IsType<AcceptanceLaneRerunEvidence>(lane.LaneRerun);
        Assert.Equal(expectedOutcome, evidence.Outcome);
        if (!rerunPasses)
        {
            var confirmed = Assert.Single(AcceptanceLaneRerunAttributionReader.ReadConfirmedFailures(
                lane, scenario.Goal.Value, "verifying-commit", "main-sha", Path.GetFileName(scenario.LastAttemptFolder)));
            Assert.Equal(FailingIdentity, confirmed.TestIdentity);
        }
        Assert.Equal(AcceptanceShardCompletionPredicates.FailingTrx, evidence.FirstPredicate);
        Assert.Equal(FailingIdentity, Assert.Single(evidence.FirstFailingTestIdentities));
        Assert.NotEqual(evidence.FirstInvocationId, evidence.RerunInvocationId);
        Assert.True(File.Exists(Assert.Single(evidence.RerunTestResultPaths)), "The local rerun TRX was not retained.");
        Assert.Single(scenario.LocalStarts, index => index == 0);
        var rerunLine = Assert.Single(console.Split('\n'), line =>
            line.StartsWith($"LANE_RERUN lane=\"{Lane}\" ", StringComparison.Ordinal));
        Assert.StartsWith($"LANE_RERUN lane=\"{Lane}\" outcome={expectedOutcome} ", rerunLine, StringComparison.Ordinal);
        Assert.EndsWith(" mode=failed-only location=remote", rerunLine.TrimEnd('\r'), StringComparison.Ordinal);
        var ledgerRow = Assert.Single(new AcceptanceLaneFlakeLedger(scenario.Root).Read(Lane));
        Assert.Equal(evidence.RerunInvocationId, ledgerRow.RerunInvocationId);
        var verdictRow = Assert.Single(scenario.Journal(), row =>
            row.PartitionId == "lane-0" && row.Operation == "acceptance:partition-verdict");
        Assert.Contains("verdict_source=remote_first_run", verdictRow.Detail);
    }

    private static Scenario CreateScenario()
    {
        var scenario = new GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecution().CreateScenario();
        scenario.Configure(0);
        scenario.Overrides.PartitionVerdictWithinAttemptRerunEnabled = true;
        return scenario;
    }

    private static FakeRemoteLaneExecutor InstallRedExecutor(Scenario scenario, bool hasFailingIdentity)
    {
        var fake = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) =>
            {
                var result = scenario.RemoteResult(request) with { ExitCode = 1 };
                if (hasFailingIdentity)
                {
                    var path = Assert.Single(result.TestResultPaths);
                    var trx = XDocument.Load(path);
                    trx.Descendants("UnitTestResult").Single().SetAttributeValue("outcome", "Failed");
                    trx.Descendants("ResultSummary").Single().SetAttributeValue("outcome", "Failed");
                    var counters = trx.Descendants("Counters").Single();
                    counters.SetAttributeValue("passed", 0);
                    counters.SetAttributeValue("failed", 1);
                    var run = trx.Root!;
                    run.SetAttributeValue("id", Guid.NewGuid());
                    trx.Save(path);
                    if (scenario.LocalFailureTrxPath is { } localPath)
                    {
                        run.SetAttributeValue("id", Guid.NewGuid());
                        trx.Save(localPath);
                    }
                }
                var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
                handle.Publish(result);
                return Task.FromResult(new RemoteLaneSubmission(handle));
            }
        };
        scenario.Overrides.RemoteLaneExecutorForTests = fake;
        return fake;
    }

    private static async Task<(AcceptanceVerificationResult Gate, string Console)> CaptureGateAsync(Scenario scenario)
    {
        AcceptanceVerificationResult? gate = null;
        var console = await AsyncLocalConsoleRouter.Out.CaptureLocalAsync(async () => { gate = await scenario.RunAsync(); });
        Assert.NotNull(gate);
        return (gate, console);
    }
}
