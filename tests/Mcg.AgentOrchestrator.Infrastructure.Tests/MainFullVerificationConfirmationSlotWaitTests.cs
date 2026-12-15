using System.Diagnostics.CodeAnalysis;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MainFullVerificationConfirmationSlotWaitTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    private static readonly string[] TestNames = ["Tests.Fixture.First", "Tests.Fixture.Second", "Tests.Fixture.Third"];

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
        var failures = TestNames.Select(test => new MainFullVerificationFailure(test, "landing", "goal")).ToArray();
        var reruns = new List<string[]>();
        var aggregated = new List<string>();
        const string key = "confirmation-rerun:run";
        var polls = 0;
        var started = clock.GetUtcNow();

        var result = MainFullVerificationConfirmation.RunWithSlot(null, key, StorageRoot, failures,
            (lease, tests, _) =>
            {
                reruns.Add(tests.ToArray());
                Assert.Equal(0, lease.Environment.BuildPermitIndex);
                Assert.True(lease.IsExecutionLockHeld);
                Assert.True(lease.RetainExecutionLockDuringVerification);
                return new LockCheckingResults(tests, lease, aggregated);
            }, CancellationToken.None, writer, clock, _ =>
            {
                Assert.Equal(1, ++polls);
                Assert.Equal(key, Assert.Single(new BuildPermitWaitQueue(StorageRoot, clock).Snapshot()).Key);
                clock.Advance(TimeSpan.FromSeconds(2));
                first.Dispose();
            });

        Assert.Equal(1, polls);
        Assert.Equal(TestNames, Assert.Single(reruns));
        Assert.Equal(TestNames, aggregated);
        Assert.Empty(new BuildPermitWaitQueue(StorageRoot, clock).Snapshot());
        var report = GateStatsSlotWaitsReport.Read(logPath, started, clock.GetUtcNow().AddTicks(1));
        var row = Assert.Single(report.Rows.Where(row => row.Kind == "confirmation-rerun" && row.Outcome == "all"));
        Assert.Equal(1, row.Count);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(TestNames, result.Failures!.Select(failure => failure.Test));
        Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(0, StorageRoot));
        Assert.Equal(2000, row.P50Ms);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FallbackSlotIsReleasedWhenTheRerunThrows(bool cancelled)
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        var failures = TestNames.Select(test => new MainFullVerificationFailure(test)).ToArray();
        DotnetBuildEnvironmentLease? usedLease = null;

        MainFullVerificationResult Confirm() =>
            MainFullVerificationConfirmation.RunWithSlot(null, "confirmation-rerun:exception", StorageRoot, failures,
                (lease, _, _) =>
                {
                    usedLease = lease;
                    throw cancelled ? new OperationCanceledException() : new IOException();
                }, CancellationToken.None);

        if (cancelled)
            Assert.Throws<OperationCanceledException>(() => Confirm());
        else
            Assert.Equal("incomplete", Confirm().Outcome);

        var fallback = Assert.IsType<DotnetBuildEnvironmentLease>(usedLease);
        Assert.False(fallback.IsExecutionLockHeld);
        var slot = Assert.IsType<int>(fallback.Environment.BuildPermitIndex);
        Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(slot, StorageRoot));
    }

    [Fact]
    public void ReservedUnshardedRunKeepsItsExecutionLockThroughConfirmation()
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace with { IntegrationBranch = "main" };
        var root = workspace.ExecutionDirectory;
        Git(root, "init", "-b", "main");
        Git(root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "--no-verify", "--no-gpg-sign", "-m", "main under verification");
        var commit = Git(root, "rev-parse", "HEAD");
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", executionDirectory: root, buildStorageRoot: StorageRoot);
        var verification = FailedVerification();
        var verifier = new MainFullVerificationConfirmationTests.RecordingVerifier(
            request => new(request, true, false, "focused", verification.Checks!),
            lease =>
            {
                // Mirror the verifier's release after prebuild.
                if (!lease.RetainExecutionLockDuringVerification)
                    lease.ReleaseExecutionLock();
                return verification;
            });
        var runner = new MainFullVerificationRunner(workspace, verifier, acceptance, new(events), new(events));

        var run = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(commit, CancellationToken.None));
        var lease = Assert.IsType<DotnetBuildEnvironmentLease>(run.Lease);
        int slot;
        using (lease)
        {
            slot = Assert.IsType<int>(lease.Environment.BuildPermitIndex);
            Assert.Null(run.ShardExecutions);
            var result = run.Execute(null, CancellationToken.None);

            Assert.Equal("failed", result.Outcome);
            Assert.Equal(TestNames, result.Failures!.Select(failure => failure.Test));
            var call = Assert.Single(verifier.FocusedCalls);
            Assert.Same(lease, call.Lease);
            Assert.True(call.LockHeld);
            Assert.True(lease.RetainExecutionLockDuringVerification);
            Assert.True(lease.IsExecutionLockHeld);
        }

        Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(slot, StorageRoot));
        Assert.Empty(new BuildPermitWaitQueue(StorageRoot, TimeProvider.System).Snapshot());
    }

    private AcceptanceVerificationResult FailedVerification()
    {
        var trxPath = Path.Combine(StorageRoot.RootPath, "test-results.trx");
        new XElement("TestRun", new XElement("Results", TestNames.Select((test, i) => new XElement("UnitTestResult",
            new XAttribute("testId", i), new XAttribute("testName", test), new XAttribute("outcome", "Failed"))))).Save(trxPath);
        return new(false, false, 1, null,
            Checks: [new("tests", false, 1, null, TestResultPaths: [trxPath], ExecutedTestCount: TestNames.Length)]);
    }

    private static string Git(string root, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private DotnetBuildEnvironmentLease Hold(int slot) => DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
        DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: StorageRoot), timeout: TimeSpan.Zero);

    private sealed class LockCheckingResults(IEnumerable<string> tests, DotnetBuildEnvironmentLease lease,
        List<string> aggregated)
        : Dictionary<string, MainFullVerificationRerun>(tests.ToDictionary(
            test => test, _ => new MainFullVerificationRerun(MainFullVerificationRerunStatus.Confirmed))),
            IReadOnlyDictionary<string, MainFullVerificationRerun>
    {
        bool IReadOnlyDictionary<string, MainFullVerificationRerun>.TryGetValue(
            string key, [MaybeNullWhen(false)] out MainFullVerificationRerun value)
        {
            Assert.True(lease.IsExecutionLockHeld);
            aggregated.Add(key);
            return TryGetValue(key, out value);
        }
    }
}
