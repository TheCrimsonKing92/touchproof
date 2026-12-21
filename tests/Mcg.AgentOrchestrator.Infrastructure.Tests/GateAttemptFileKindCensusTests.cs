using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private temporary roots and an injected SSH transport.
public sealed class GateAttemptFileKindCensusTests
{
    [Fact]
    public async Task Census_EveryCatalogedKind_NamesConsumer()
    {
        await using var ssh = new FakeSshRemoteLaneTransport { FailStep = 1 };
        var request = FakeSshRemoteLaneTransport.Request;
        var tools = Path.Combine(ssh.Root, "scripts", "executor", "tools");
        Directory.CreateDirectory(tools);
        File.WriteAllText(Path.Combine(tools, "test-tool.ps1"), "echo census");
        var toolsManifest = JsonSerializer.Serialize(new { digest = ExecutorToolsDigest.Compute(tools) });
        var runnerState = JsonSerializer.Serialize(new
        {
            utc = ssh.Clock.GetUtcNow(), slots = 2, running = Array.Empty<string>(), queued = Array.Empty<string>()
        });
        var executor = new SshRemoteLaneExecutor(
            new([new("one", 60, "ssh", "runner", "admin", "C:/repo/bare.git", "C:/mcg-executor",
                OccupancyProbe: true, ToolsDigestCheck: true)], [request.Lane], null),
            ssh.Root, Path.Combine(ssh.Root, "attempt", "result"), ssh.Clock,
            async (args, directory, bound, token) =>
            {
                var contents = args[^1] switch
                {
                    ExecutorToolsDigest.ManifestFileName => toolsManifest,
                    "runner-state.json" => runnerState,
                    _ => null
                };
                if (contents is null)
                    return await ssh.Transport(args, directory, bound, token);
                await File.WriteAllTextAsync(Path.Combine(directory, args[^1]), contents, token);
                return new(0, "");
            }, ssh.Git, TimeSpan.Zero);
        var submission = await executor.SubmitAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal("job-copy-failed", submission.FailureReason);
        var stagingFiles = Directory.GetFiles(Path.Combine(ssh.Root, "attempt"), "*", SearchOption.AllDirectories);
        Assert.Contains(stagingFiles, path => Path.GetFileName(path) == "lane.json");
        Assert.Contains(stagingFiles, path => Path.GetFileName(path) == "job.json");
        Assert.Contains(stagingFiles, path => Path.GetFileName(path) == "tools-digest.json");
        Assert.Contains(stagingFiles, path => Path.GetFileName(path) == "runner-state.json");

        WithRun((root, trx, receipt) =>
        {
            var result = NormalizedGateResultStep.Apply(receipt, trx, NormalizedGateResultStep.TrxSourceLabel);
            Assert.Null(result.NormalizedTestResultWriteFailure);
            var attemptPrefix = Path.Combine(root, "attempt");
            var stderr = AcceptanceAttemptArtifactCustody.RetainRetryDiagnostic(
                attemptPrefix, null, "stderr", null, "retry-driving stderr", "{}");
            var decision = AcceptanceAttemptArtifactCustody.RetainRetryDiagnostic(
                attemptPrefix, null, "decision", null, null, "{}");
            Assert.True(File.Exists(stderr.Path));
            Assert.True(File.Exists(decision.Path));
            var writerPaths = new[]
            {
                LaneSlotTimingReader.PathFor(trx),
                NormalizedTestResultWriter.PathFor(trx),
                Path.ChangeExtension(trx, AcceptanceGateLanePlan.ArtifactSuffix),
                "nested-managed-projects/p-12345678/phases.jsonl",
                "nested-managed-projects/p-12345678/build.binlog",
                "nested-managed-projects/p-12345678/.mtp-run-ownership.json"
            };
            Assert.Empty(GateAttemptFileKinds.Census(GateAttemptFileKinds.Catalog,
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Concat(writerPaths).Concat(stagingFiles)));
        });
    }

    [Fact]
    public void SingleTrx_CollidingDisplayNames_PreservesHistoricalAndProjectedFailures()
    {
        WithRun((_, trx, receipt) =>
        {
            var document = XDocument.Load(trx);
            var failed = document.Descendants("UnitTestResult").Last();
            var secondFailure = new XElement(failed);
            secondFailure.SetAttributeValue("testId", "3");
            secondFailure.Descendants("Message").Single().Value = "Second failure.";
            failed.AddAfterSelf(secondFailure);
            var definition = document.Descendants("UnitTest").Last();
            var secondDefinition = new XElement(definition);
            secondDefinition.SetAttributeValue("id", "3");
            definition.AddAfterSelf(secondDefinition);
            document.Save(trx);

            var first = new AcceptanceTrxFailure("Sample.Tests.Fails", "Failed",
                "Expected true.", "at Sample.Tests.Fails()");
            var second = first with { Message = "Second failure." };
            var historical = JsonSerializer.Deserialize<AcceptanceCheckResult>(JsonSerializer.Serialize(receipt))!;
            Assert.Equal(new[] { first, second }, ReceiptTestFailureReader.Read(historical));

            var retained = NormalizedGateResultStep.Apply(receipt, trx, NormalizedGateResultStep.TrxSourceLabel);
            Assert.Null(retained.NormalizedTestResultWriteFailure);
            Assert.False(File.Exists(NormalizedTestResultWriter.PathFor(trx)));
            var roundTrip = JsonSerializer.Deserialize<AcceptanceCheckResult>(JsonSerializer.Serialize(retained))!;
            Assert.Equal(new[]
            {
                first with { TestName = "trx-native:v1:0:18:Sample.Tests.Fails1:2" },
                second with { TestName = "trx-native:v1:0:18:Sample.Tests.Fails1:3" }
            }, ReceiptTestFailureReader.Read(roundTrip));
        });
    }

    [Fact]
    public void Census_KindWithoutConsumer_Fails()
    {
        var kind = new GateAttemptFileKinds.Kind("consumerless.dat", GateAttemptFileKinds.Lifetime.RetainedEvidence);
        Assert.Equal("File kind 'consumerless.dat' has no named consumer.",
            Assert.Single(GateAttemptFileKinds.Census([.. GateAttemptFileKinds.Catalog, kind], ["consumerless.dat"])));
        Assert.Equal("Produced attempt file 'consumerless.dat' has no cataloged kind.",
            Assert.Single(GateAttemptFileKinds.Census(GateAttemptFileKinds.Catalog, ["consumerless.dat"])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalTrx_FailedTests_EqualPreChangeReceiptReaderList(bool duplicate)
    {
        WithRun((_, trx, receipt) =>
        {
            if (duplicate)
            {
                var document = XDocument.Load(trx);
                var failed = document.Descendants("UnitTestResult").Last();
                failed.AddAfterSelf(new XElement(failed));
                document.Save(trx);
            }

            var failure = new AcceptanceTrxFailure("Sample.Tests.Fails", "Failed",
                "Expected true.", "at Sample.Tests.Fails()");
            AcceptanceTrxFailure[] expected = duplicate ? [failure, failure] : [failure];
            Assert.False(File.Exists(NormalizedTestResultWriter.PathFor(trx)));
            var retained = NormalizedGateResultStep.Apply(receipt, trx, NormalizedGateResultStep.TrxSourceLabel);
            Assert.False(File.Exists(NormalizedTestResultWriter.PathFor(trx)));
            Assert.Equal(expected, ReceiptTestFailureReader.Read(retained));
        });
    }

    [Fact]
    public void RetainedRunFiles_KeepOneCanonicalTestResult()
    {
        WithRun((root, trx, receipt) =>
        {
            var invocation = AcceptanceLaneResultsDirectory.InvocationTrxPath(trx);
            var invocationDirectory = Path.GetDirectoryName(invocation)!;
            Directory.CreateDirectory(invocationDirectory);
            File.Move(trx, invocation);
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-completed.bin"), [1]);

            var sibling = AcceptanceLaneResultsDirectory.InvocationTrxPath(trx);
            var siblingDirectory = Path.GetDirectoryName(sibling)!;
            Directory.CreateDirectory(siblingDirectory);
            var siblingStream = Path.Combine(siblingDirectory, "trx-stream-active.bin");
            File.WriteAllBytes(siblingStream, [2]);

            Assert.NotNull(new TrxStreamProgressProbe(invocationDirectory).Sample());
            AcceptanceLaneResultsDirectory.CompleteInvocation(invocation, trx,
                new AcceptanceStreamCleanupLedger(Path.Combine(root, "stream-cleanup.db")), TimeProvider.System, _ => true);
            var retained = NormalizedGateResultStep.Apply(receipt, trx, NormalizedGateResultStep.TrxSourceLabel);
            Assert.Null(retained.NormalizedTestResultPaths);
            Assert.Null(retained.NormalizedTestResultWriteFailure);
            Assert.Equal(new[] { trx }, retained.TestResultPaths);
            Assert.Equal(new[] { trx, siblingStream }, Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal));
            Assert.Equal(NormalizedGateResultStepTests.Trx, File.ReadAllText(trx));
        });
    }

    private static void WithRun(Action<string, string, AcceptanceCheckResult> assertions)
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var trx = Path.Combine(root, "lane.trx");
            File.WriteAllText(trx, NormalizedGateResultStepTests.Trx);
            assertions(root, trx, new AcceptanceCheckResult("lane", false, 1, "Failed", TestResultPaths: [trx]));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }
}
