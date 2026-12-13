using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MainFullVerificationConfirmationSlotWaitTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    private const string TestName = "Tests.Fixture.FailingTest";

    [Fact]
    public void ConclusionUsesRerunVerdictAfterSlotBecomesFree()
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        using var first = Hold(0);
        using var second = Hold(1);
        using var third = Hold(2);
        var clock = new RecordingTimeProvider();
        var logPath = Path.Combine(StorageRoot.RootPath, ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(logPath);
        var trxPath = Path.Combine(StorageRoot.RootPath, "test-results.trx");
        new XElement("TestRun", new XElement("Results", new XElement("UnitTestResult",
            new XAttribute("testId", "1"), new XAttribute("testName", TestName),
            new XAttribute("outcome", "Failed")))).Save(trxPath);
        var verification = new AcceptanceVerificationResult(false, false, 1, null,
            Checks: [new("tests", false, 1, null, TestResultPaths: [trxPath])]);
        var reruns = 0;
        var polls = 0;
        var started = clock.GetUtcNow();

        var result = MainFullVerificationRunner.Conclude(verification,
            tests => tests.Select(test => new MainFullVerificationFailure(test, "landing", "goal")).ToArray(),
            (test, token) => MainFullVerificationConfirmation.RunWithSlot(null, $"confirmation-rerun:run:{test}", StorageRoot,
                (lease, _) =>
                {
                    reruns++;
                    Assert.Equal(0, lease.Environment.BuildPermitIndex);
                    Assert.True(lease.IsExecutionLockHeld);
                    Assert.True(lease.RetainExecutionLockDuringVerification);
                    return new(MainFullVerificationRerunStatus.Confirmed);
                }, token, writer, clock, _ =>
                {
                    Assert.Equal(1, ++polls);
                    clock.Advance(TimeSpan.FromSeconds(2));
                    first.Dispose();
                }), CancellationToken.None);

        Assert.Equal(1, polls);
        Assert.Equal(1, reruns);
        Assert.Empty(new BuildPermitWaitQueue(StorageRoot, clock).Snapshot());
        var report = GateStatsSlotWaitsReport.Read(logPath, started, clock.GetUtcNow().AddTicks(1));
        var row = Assert.Single(report.Rows.Where(row => row.Kind == "confirmation-rerun" && row.Outcome == "all"));
        Assert.Equal(1, row.Count);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(TestName, Assert.Single(result.Failures!).Test);
        Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(0, StorageRoot));
        Assert.Equal(2000, row.P50Ms);
    }

    private DotnetBuildEnvironmentLease Hold(int slot) => DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
        DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: StorageRoot), timeout: TimeSpan.Zero);
}
