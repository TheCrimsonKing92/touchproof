using Mcg.AgentOrchestrator.Infrastructure;
using static RemoteLaneTakeoverGateFixture;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierTestsRemoteLaneOverdueTakeoverTests
{
    [Fact]
    public async Task SilentAssignment_TakesIdleSlotAtManifestDeadline()
    {
        using var scenario = Create(out var clock);
        var handle = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(handle))
        };
        using var stop = new CancellationTokenSource();
        var gate = scenario.RunAsync(stop.Token);
        try
        {
            await Event(handle.Polled.Task, "accepted remote handle polled");
            Assert.DoesNotContain(0, scenario.LocalStarts);
            clock.Advance(800);
            var verdict = await Gate(gate);
            Assert.True(verdict.Passed);
            var check = Assert.Single(verdict.Checks!, check => check.Name == Lane);
            Assert.DoesNotContain("remote-executor=", check.ResultSummary ?? "");
            Assert.Equal(1, scenario.LocalStarts.Count(index => index == 0));
            Assert.Contains(scenario.Progress, line => line.Contains("decision=offer") &&
                line.Contains("DeadlineSeconds=800 CheckTimeoutSeconds=2400"));
            await Event(handle.Abandoned.Task, "silent losing handle abandoned");
        }
        finally { await stop.CancelAsync(); await Drain(gate); }
    }
}
