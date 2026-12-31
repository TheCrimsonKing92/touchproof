using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

// Parallel-safe: each run owns its TRX and summary directory.
public sealed class TrxOutcomeRoutingTests
{
    [Fact]
    public async Task AllReadersReportEveryFatalIdentity()
    {
        var directory = Directory.CreateTempSubdirectory("trx-routing-");
        try
        {
            const string file = "results.trx";
            var path = Path.Combine(directory.FullName, file);
            string[] expected = ["Sample.Tests.FailedRow", "Sample.Tests.ErrorRow", "Sample.Tests.TimeoutRow",
                "Sample.Tests.AbortedRow", "Sample.Tests.NotRunnableRow"];
            await File.WriteAllTextAsync(path, """
                <TestRun>
                  <Results>
                    <UnitTestResult testName="Sample.Tests.FailedRow" outcome="Failed" />
                    <UnitTestResult testName="Sample.Tests.ErrorRow" outcome="Error" />
                    <UnitTestResult testName="Sample.Tests.TimeoutRow" outcome="Timeout" />
                    <UnitTestResult testName="Sample.Tests.AbortedRow" outcome="Aborted" />
                    <UnitTestResult testName="Sample.Tests.NotRunnableRow" outcome="NotRunnable" />
                  </Results>
                  <ResultSummary>
                    <Counters total="5" executed="5" failed="1" error="1" timeout="1" aborted="1" notRunnable="1" />
                  </ResultSummary>
                </TestRun>
                """);

            Assert.Equal(expected, OwnerConsoleGateTrxOutcomes.Read(path).FailureTestNames);

            // Recovery precedes eligibility. A passed first run exposes the identities before history or confirmation.
            var check = AcceptanceManifestCheck.DefaultDotnetTest;
            var first = new AcceptanceCheckResult(check.Name, true, 0, null,
                TestResultPaths: [path], FailingTestIdentities: []);
            var decision = await AcceptanceProbeRerunCredit.EvaluateAsync(check, first, first,
                "goal", [], _ => [], () => [], directory.FullName, _ => throw new InvalidOperationException(),
                CancellationToken.None);
            Assert.Equal(expected, decision.Identities);

            Assert.True(FinishedAttemptEvidenceSummary.TryEnsure(directory.FullName, "attempt", [path],
                out var error) is not null, error);
            var view = Assert.IsType<FinishedAttemptSummaryReader.AttemptView>(
                FinishedAttemptSummaryReader.TryRead(directory.FullName, "attempt"));
            Assert.Equal(expected, view.Trx[file].FailingTests.Select(test => test.Name));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExtractorReportsEveryFatalOutcomeInFileOrder()
    {
        var directory = Directory.CreateTempSubdirectory("trx-routing-");
        try
        {
            var path = Path.Combine(directory.FullName, "results.trx");
            string[] outcomes = ["Failed", "Error", "Passed", "Timeout", "NotExecuted", "Aborted", "NotRunnable"];
            var rows = outcomes.Select(outcome => $"""
                <UnitTestResult testName="Sample.Tests.{outcome}Row" outcome="{outcome}">
                  <Output><ErrorInfo>
                    <Message>{outcome} message</Message>
                    <StackTrace>at Sample.Tests.{outcome}Row() in {outcome}Row.cs:line 7
                    at Sample.Tests.Run()</StackTrace>
                  </ErrorInfo></Output>
                </UnitTestResult>
                """);
            await File.WriteAllTextAsync(path, $"<TestRun><Results>{string.Concat(rows)}</Results></TestRun>");

            var evidence = GoalAcceptanceVerifier.ExtractTrxFailureEvidence(path);
            Assert.Equal(
                [
                    "[FAIL] Sample.Tests.FailedRow: Failed message",
                    "[FAIL] Sample.Tests.ErrorRow: Error message",
                    "[FAIL] Sample.Tests.TimeoutRow: Timeout message",
                    "[FAIL] Sample.Tests.AbortedRow: Aborted message",
                    "[FAIL] Sample.Tests.NotRunnableRow: NotRunnable message"
                ],
                evidence);
            Assert.DoesNotContain(evidence, line => line.Contains("PassedRow", StringComparison.Ordinal));
            Assert.DoesNotContain(evidence, line => line.Contains("NotExecutedRow", StringComparison.Ordinal));

            using var stream = File.OpenRead(path);
            var timeout = AcceptanceTrxOutcomeTaxonomy.ExtractTrxFailureEvidence(
                stream, includeFirstStackFrame: true, testNameSubstring: "TimeoutRow");
            Assert.Equal("[FAIL] Sample.Tests.TimeoutRow: Timeout message | at Sample.Tests.TimeoutRow() in TimeoutRow.cs:line 7",
                Assert.Single(timeout));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
