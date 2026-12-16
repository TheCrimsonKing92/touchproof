using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: unique evidence and attempt files, with deterministic liveness and no console changes.
public sealed class AcceptanceCohortVerificationClassifierTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClassifyTrx_ReportsFirstIncoherentFileWhenPresent(bool includeIncoherentFiles)
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var results = Directory.CreateDirectory(Path.Combine(root, "results")).FullName;
            var coherent = Path.Combine(results, "first-green.trx");
            File.WriteAllText(coherent, """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult outcome="Passed" /></Results>
                  <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
                </TestRun>
                """);
            var first = WriteIncoherentTrx(results, "retained.trx");
            var later = WriteIncoherentTrx(results, "z-other.trx");
            IReadOnlyList<string> paths = includeIncoherentFiles ? [later, first, coherent] : [coherent];
            var result = new AcceptanceVerificationResult(true, false, 0, "\r\n\t" + new string('x', 1000),
                TestResultPaths: paths);

            var classification = Classify(result, root);

            if (!includeIncoherentFiles)
            {
                Assert.Equal(AcceptanceCohortGateOutcome.Passed, classification.Outcome);
                Assert.Null(classification.InfrastructureReasonCode);
                Assert.Null(classification.InfrastructureDetail);
                return;
            }

            Assert.Equal(AcceptanceCohortGateOutcome.InfrastructureFailure, classification.Outcome);
            Assert.Equal(AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent,
                classification.InfrastructureReasonCode);
            var detail = Assert.IsType<string>(classification.InfrastructureDetail);
            Assert.StartsWith("retained.trx ", detail);
            Assert.Contains(Path.GetRelativePath(root, first), detail);
            Assert.DoesNotContain("first-green.trx", detail);
            Assert.DoesNotContain("z-other.trx", detail);
            Assert.Equal(256, detail.Length);
            Assert.DoesNotContain('\r', detail);
            Assert.DoesNotContain('\n', detail);
            Assert.DoesNotContain('\t', detail);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void InfrastructureFailureCompletionEventCarriesReasonCode()
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var path = WriteIncoherentTrx(root, "retained.trx");
            var classification = Classify(new(true, false, 0, "tail=\r\n\"quoted\"", TestResultPaths: [path]), root);
            var bindings = new[] { MergeTrainDropBacktestTests.Fixture.Member(1), MergeTrainDropBacktestTests.Fixture.Member(2) };
            var identity = MergeTrainIdentity.Create(bindings, new string('d', 40), new string('e', 40), "manifest");
            var verdict = MergeTrainTimeoutAttribution.ResolveGateOutcome(classification, [path], root, bindings);
            Assert.Equal(MergeTrainGateOutcome.InfrastructureFailure, verdict);
            var receipt = new MergeTrainReceipt("train-receipt", identity, verdict, DateTimeOffset.UnixEpoch, 1, [], 0, [path])
            {
                InfrastructureReasonCode = classification.InfrastructureReasonCode,
                InfrastructureDetail = classification.InfrastructureDetail
            };
            var attempt = new ConductorGroupedGateAttempt("attributed-event", "train",
                [new("first", "branch", "candidate", [], [], ChangeRiskTier.Behavior),
                 new("second", "branch", "candidate", [], [], ChangeRiskTier.Behavior)],
                identity.ObservedMainRevision, identity.TrainTreeRevision, identity.ManifestIdentity, identity.Value,
                DateTimeOffset.UnixEpoch, 0, 91001, Path.Combine(root, "attempt.json"), Path.Combine(root, "result.json"),
                Path.Combine(root, "exit"), Path.Combine(root, "out.log"), Path.Combine(root, "err.log"),
                root, ConductorAutonomyPolicy.Conservative.ToJson());
            ConductorGroupedGateAttemptCoordinator.Save(attempt);

            var run = new ConductorMergeTrainRunResult(null, new Dictionary<string, ConductorAdvanceResult>(), [],
                "outcome=InfrastructureFailure attempts=1 fallback=ordinary") { RecordedReceipt = receipt };
            Assert.Equal(0, ConductorGroupedGateAttemptHost.Run(attempt.MetadataPath,
                _ => MergeTrainChildOutcome.From(run), (_, _) => new NoopRestoration(), (_, _, _) => true));
            attempt = ConductorGroupedGateAttemptCoordinator.Read(attempt.MetadataPath);
            var events = new List<string>();
            var coordinator = new ConductorGroupedGateAttemptCoordinator(root, isProcessAlive: _ => false,
                utcNow: () => DateTimeOffset.UnixEpoch.AddHours(1), eventSink: events.Add);
            var reconciled = coordinator.TryReconcileDead(attempt, "child-result-published");

            Assert.Equal("Reconciled", reconciled.Outcome);
            var line = Assert.Single(events);
            Assert.StartsWith("ACCEPTANCE_COHORT_CHILD_COMPLETED kind=train ", line);
            Assert.Contains(" verdict=infrastructure-failure receipt=train-receipt reasonCode=trx-evidence-incoherent ", line);
            const string detailField = " detail=";
            var detailStart = line.IndexOf(detailField, StringComparison.Ordinal);
            Assert.True(detailStart >= 0, line);
            var rendered = line[(detailStart + detailField.Length)..];
            Assert.InRange(rendered.Length, 2, 512);
            Assert.Equal(classification.InfrastructureDetail, JsonSerializer.Deserialize<string>(rendered));
            Assert.Contains("retained.trx", rendered);
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain('\n', line);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static AcceptanceCohortGateClassification Classify(AcceptanceVerificationResult result, string root) =>
        AcceptanceCohortVerificationClassifier.ClassifyCohortVerificationResultWithPaths(
            result, allowNormalized: false, workspacePath: root).Classification;

    private static string WriteIncoherentTrx(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult outcome="Passed" /></Results>
            </TestRun>
            """);
        return path;
    }

    private sealed class NoopRestoration : IDisposable
    {
        public void Dispose() { }
    }
}
