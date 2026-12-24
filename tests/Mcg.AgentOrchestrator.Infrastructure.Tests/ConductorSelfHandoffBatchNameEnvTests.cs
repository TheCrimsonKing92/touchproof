using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorSelfHandoffPolicyTests;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Xunit.Collection(TestCollections.EnvMutation)]
[Xunit.Trait("Isolation", "EnvMutation")]
public sealed class ConductorSelfHandoffBatchNameEnvTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_launches_successor_with_incremented_batch_fresh_logs_and_renewal_arg")]
    public void ConductorLoopHandoffLaunchesSuccessorWithIncrementedBatchFreshLogsAndRenewalArg()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-happy-handoff");
        var previousName = Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME");
        try
        {
            Environment.SetEnvironmentVariable("MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME", "batch25");
            var released = false;
            ConductLoopLaunchRequest? launchRequest = null;
            var result = ConductorLoopHandoff.TryStartSuccessor(
                HandoffOptions(
                    root,
                    args: ["conduct", "--loop", "--watch", "--max-duration", "14400", ConductorLoopHandoff.RenewalCountFlag, "4"],
                    renewalCount: 4,
                    release: () => released = true),
                new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                request =>
                {
                    launchRequest = request;
                    return new ConductLoopLaunchResult(4567, request.StdoutPath, request.StderrPath);
                },
                (_, _) =>
                {
                    File.WriteAllText(launchRequest!.StdoutPath, "LOOP_START");
                    return new ConductLoopHandoffVerification(true, true, true, "processAlive=true stdoutLogExists=true loopStartJournaled=true");
                });

            Assert.True(result.Started);
            Assert.True(released);
            Assert.Equal("batch26", launchRequest!.Name);
            Assert.Contains("operator-batch26-", Path.GetFileName(launchRequest.StdoutPath), StringComparison.Ordinal);
            Assert.DoesNotContain(ConductorLoopHandoff.RenewalCountFlag, launchRequest.Args);
            Assert.Equal(5, launchRequest.RenewalCount);
            Assert.Equal(4567, result.ProcessId);
            Assert.Contains("guard=incumbent-held-until-successor-ready", result.VerificationOutcome, StringComparison.Ordinal);
            Assert.Contains("spawnPath=injected", result.VerificationOutcome, StringComparison.Ordinal);
            Assert.Contains("loopStartJournaled=true", result.VerificationOutcome, StringComparison.Ordinal);

            var records = new SqliteRunEventStore(Path.Combine(root, ".orchestrator", "run-events.db"))
                .ReadSinceAsync()
                .GetAwaiter()
                .GetResult();
            var handoffEvent = Assert.Single(records.Where(record => record.Operation == "LOOP_HANDOFF"));
            Assert.Equal("Started", handoffEvent.Status);
            Assert.Contains(Path.GetFullPath(launchRequest.StdoutPath), handoffEvent.Detail, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(launchRequest.StderrPath), handoffEvent.Detail, StringComparison.Ordinal);
            Assert.Contains("guard=incumbent-held-until-successor-ready", handoffEvent.Detail, StringComparison.Ordinal);
            Assert.Contains("spawnPath=injected", handoffEvent.Detail, StringComparison.Ordinal);
            Assert.Contains("loopStartJournaled=true", handoffEvent.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCG_ORCHESTRATOR_CONDUCT_BATCH_NAME", previousName);
            TryDeleteDirectory(root);
        }
    }
}
