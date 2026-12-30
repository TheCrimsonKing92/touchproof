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
}
