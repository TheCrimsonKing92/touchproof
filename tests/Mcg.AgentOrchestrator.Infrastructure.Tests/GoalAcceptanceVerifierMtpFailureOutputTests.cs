using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalAcceptanceVerifierMtpFailureOutputTests
{
    [Xunit.Fact]
    public void GreenReceiptReportsPostRunExitEvidence()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            1,
            """
            Test run summary: Passed! - Mcg.AgentOrchestrator.Infrastructure.Tests.dll (net10.0|x64)
              total: 373
              failed: 0
              succeeded: 373
            [FATAL ERROR] Foreground threads were left running, forcing process exit
            """);

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests(
            "infrastructure tests: Worker dispatch fixtures",
            result,
            [MtpFixturePath("mtp-xunit-v3-green-run.trx.xml")]);

        Assert.Contains("373 of 373 tests executed", output, StringComparison.Ordinal);
        Assert.Contains("the shard process exited 1 after the run completed", output, StringComparison.Ordinal);
        Assert.Contains("predicate=nonzero-exit", output, StringComparison.Ordinal);
        Assert.Contains("runner reported: \"[FATAL ERROR] Foreground threads were left running, forcing process exit\"", output, StringComparison.Ordinal);
        Assert.DoesNotContain("exited before tests ran", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void GreenReceiptDoesNotInventRunnerCause()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            1,
            "Test run summary: Passed! - Mcg.AgentOrchestrator.Infrastructure.Tests.dll");

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests(
            "infrastructure tests: Worker dispatch fixtures",
            result,
            [MtpFixturePath("mtp-xunit-v3-green-run.trx.xml")]);

        Assert.Contains("run summary reported Passed!", output, StringComparison.Ordinal);
        Assert.DoesNotContain("runner reported:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("foreground thread", output, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void TimedOutGreenReceiptDoesNotReportPostRunExit()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            1,
            "Test run summary: Passed! - Mcg.AgentOrchestrator.Infrastructure.Tests.dll",
            TimedOut: true,
            Timeout: TimeSpan.FromMinutes(5));

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests(
            "infrastructure tests: Worker dispatch fixtures",
            result,
            [MtpFixturePath("mtp-xunit-v3-green-run.trx.xml")]);

        Assert.Contains("predicate=timed-out", output, StringComparison.Ordinal);
        Assert.DoesNotContain("after the run completed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("exited before tests ran", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void AbortedReceiptAvoidsPreRunClaim()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(1, "Runner exited after reporting one test.");

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests(
            "infrastructure tests: Worker dispatch fixtures",
            result,
            [MtpFixturePath("mtp-xunit-v3-aborted-run.trx.xml")]);

        Assert.Contains("[FAIL] Mcg.AgentOrchestrator.Infrastructure.Tests.RepresentativeTests.Aborts: failure message unavailable", output, StringComparison.Ordinal);
        Assert.Contains("Runner exited after reporting one test.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("exited before tests ran", output, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void ZeroOrUnknownExecutedCountRetainsPreRunPossibility(bool includeZeroCounters)
    {
        var trxPath = Path.Combine(Path.GetTempPath(), $"mtp-empty-{Guid.NewGuid():N}.trx");
        try
        {
            File.WriteAllText(
                trxPath,
                includeZeroCounters
                    ? """
                      <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                        <ResultSummary outcome="Completed">
                          <Counters total="0" executed="0" passed="0" failed="0" notExecuted="0" />
                        </ResultSummary>
                      </TestRun>
                      """
                    : """
                      <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                        <ResultSummary outcome="Completed" />
                      </TestRun>
                      """);

            var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests(
                "infrastructure tests: empty shard",
                new GoalAcceptanceVerifier.CommandResult(1, "Runner exited without reporting a test."),
                [trxPath]);

            Assert.Contains(
                "TRX found but contained no failure records (process may have exited before tests ran)",
                output,
                StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(trxPath);
        }
    }

    [Xunit.Fact]
    public void NoTrxHostExitNamesCodeElapsedAndUnknownTest()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(3, string.Empty, Elapsed: TimeSpan.FromSeconds(45));

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests("guard", result, []);

        Assert.StartsWith("[FAIL] guard: failed — no TRX produced (shard was killed or crashed before reporter flushed)", output, StringComparison.Ordinal);
        Assert.Contains("reason: host-exited code=3", output, StringComparison.Ordinal);
        Assert.Contains("elapsed=45s", output, StringComparison.Ordinal);
        Assert.Contains("last started test unknown", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NoTrxStallNamesSilenceLimitAndLastStartedTest()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            124,
            """
            [Long Running Test] 'Ns.A.First', Elapsed: 00:02:00
            [Long Running Test] 'Ns.B.Second', Elapsed: 00:02:00
            passed Ns.C.Done (5ms)
            [Long Running Test] 'Incomplete
            """,
            TimedOut: true, Timeout: TimeSpan.FromMinutes(40), Elapsed: TimeSpan.FromMinutes(12),
            StdoutBytes: 6348, StderrBytes: 19,
            LaneStallSilence: TimeSpan.FromSeconds(605), LaneStallLimit: TimeSpan.FromSeconds(600));

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests("guard", result, []);

        Assert.Contains("Verification command timed out after", output, StringComparison.Ordinal);
        Assert.Contains("reason: stalled silent=605s limit=600s", output, StringComparison.Ordinal);
        Assert.Contains("elapsed=12m; stdout=6348 bytes; stderr=19 bytes", output, StringComparison.Ordinal);
        Assert.EndsWith("last started test Ns.B.Second", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NoTrxTimeoutNamesCause()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            124, string.Empty, TimedOut: true, Timeout: TimeSpan.FromMinutes(5));

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests("guard", result, []);

        Assert.Contains("reason: timed-out", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NoTrxCaptureLimitNamesCause()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(
            1, string.Empty, CaptureLimited: true, CaptureLimitBytes: 1048576);

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests("guard", result, []);

        Assert.Contains("reason: capture-limited", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NoTrxExitZeroNamesMissingReport()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(0, string.Empty);

        var output = AcceptanceMtpFailureOutput.BuildMtpFailureOutputForTests("guard", result, []);

        Assert.Contains("reason: host-exited code=0 without a TRX", output, StringComparison.Ordinal);
    }

    private static string MtpFixturePath(string fileName) =>
        Path.Combine(
            InfrastructureTestSupport.FindRepositoryRoot(),
            "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "TestData",
            "Fixtures",
            fileName);
}
