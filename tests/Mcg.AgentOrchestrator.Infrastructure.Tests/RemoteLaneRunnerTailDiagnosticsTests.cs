using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static AssemblyCleanupTrxFixture;

// Parallel-safe: each test owns its runner tail, receipts, ledger, occupancy root and clock.
public sealed class RemoteLaneRunnerTailDiagnosticsTests : IDisposable
{
    private const string ExecutorId = "mcg-exec-1";
    private const string Lane = "infrastructure tests: Process spawning";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "remote-runner-tail-" + Guid.NewGuid().ToString("N"));
    private string TailPath => Path.Combine(_root, "runner-tail.log");

    public RemoteLaneRunnerTailDiagnosticsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Read_CleanupFailureLine_ReturnsLineVerbatim()
    {
        var diagnostic = WriteCleanupDiagnostic();
        File.WriteAllLines(TailPath, ["runner started", " " + diagnostic, "Assembly-temp-cleanup wrong case", diagnostic]);

        var line = Assert.Single(RemoteLaneRunnerTailDiagnostics.Read(TailPath));
        Assert.Equal(diagnostic, line);
        Assert.Contains("message=\"fixture cleanup message\"", line);
    }

    [Theory]
    [InlineData(20, null)]
    [InlineData(23, "assembly-temp-cleanup: 3 additional matching lines omitted")]
    public void Read_MatchingLines_ReturnsFirstTwentyInFileOrder(int count, string? omittedLine)
    {
        var matches = Enumerable.Range(1, count).Reverse()
            .Select(index => $"assembly-temp-cleanup owner={index / 2}").ToArray();
        File.WriteAllLines(TailPath, matches.SelectMany(line => new[] { "runner output", line }));
        var expected = matches.Take(20).ToList();
        if (omittedLine is not null) expected.Add(omittedLine);

        Assert.Equal(expected, RemoteLaneRunnerTailDiagnostics.Read(TailPath));
    }

    [Fact]
    public void Read_MissingFile_ReturnsNoLines() => Assert.Empty(RemoteLaneRunnerTailDiagnostics.Read(TailPath));

    [Fact]
    public void Read_EmptyFile_ReturnsNoLines()
    {
        File.WriteAllText(TailPath, "");

        Assert.Empty(RemoteLaneRunnerTailDiagnostics.Read(TailPath));
    }

    [Fact]
    public void Read_LockedFile_ReturnsNoLines()
    {
        File.WriteAllText(TailPath, WriteCleanupDiagnostic());
        using var locked = new FileStream(TailPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Empty(RemoteLaneRunnerTailDiagnostics.Read(TailPath));
    }

    [Fact]
    public async Task RemoteRedFallback_CleanupOnlyTrxWithRunnerDiagnostic_AppendsDiagnosticToReason()
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        var trx = WriteCleanupReceipt(fixture);
        var diagnostic = WriteCleanupDiagnostic();
        File.WriteAllLines(TailPath, ["runner started", diagnostic]);
        var retainedReason = RetainerReason(trx);

        var row = await RunRemoteAsync(2, trx);

        Assert.Equal(RemoteLaneOutcomeCode.RemoteRed, row.Outcome);
        Assert.Equal($"{retainedReason}\nRunner tail diagnostics:\n{diagnostic}", row.Reason);
        Assert.Equal(TailPath, row.Attempt?.RunnerLogPath);
    }

    [Fact]
    public async Task RemoteRedFallback_RunnerTailWithoutDiagnostic_KeepsRetainerReason()
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        var trx = WriteCleanupReceipt(fixture);
        File.WriteAllText(TailPath, "runner finished");
        var retainedReason = RetainerReason(trx);

        var row = await RunRemoteAsync(2, trx);

        Assert.Equal(RemoteLaneOutcomeCode.RemoteRed, row.Outcome);
        Assert.Equal(retainedReason, row.Reason);
        Assert.Equal(TailPath, row.Attempt?.RunnerLogPath);
    }

    [Fact]
    public async Task TrxIncompleteFallback_RunnerDiagnostic_KeepsReasonUnchanged()
    {
        File.WriteAllText(TailPath, WriteCleanupDiagnostic());

        var row = await RunRemoteAsync(0, Path.Combine(_root, "missing.trx"));

        Assert.Equal(RemoteLaneOutcomeCode.TrxIncomplete, row.Outcome);
        Assert.Equal("exit=0 trx=missing", row.Reason);
        Assert.Equal(TailPath, row.Attempt?.RunnerLogPath);
    }

    private static string WriteCleanupDiagnostic()
    {
        using var writer = new StringWriter();
        AssemblyCleanupFailureDiagnostic.RunBestEffortStep("AssemblyTempRootCleanupFixture", "temp-root-release",
            () => throw new IOException("fixture cleanup message"), writer);
        return writer.ToString().TrimEnd('\r', '\n');
    }

    private static string WriteCleanupReceipt(AssemblyCleanupTrxFixture fixture) => fixture.WriteReceipt([
        Result("Tests.Passes", "Passed"),
        Result("[Test Assembly Cleanup Failure (Tests.Passes)]", "Failed")]);

    private string RetainerReason(string trx) => RemoteLaneRedEvidence.Retain([trx],
        Path.Combine(_root, "reference", "result"), ExecutorId, Lane, 2);

    private async Task<RemoteExecutorHealthRecord> RunRemoteAsync(int exitCode, string trx)
    {
        var entry = new RemoteLaneExecutorEntry(ExecutorId, 60);
        var check = new Check
        {
            Name = Lane,
            Type = "dotnet-test",
            Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
            Arguments = ["--filter", "FullyQualifiedName~RemoteTests"]
        };
        var executor = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) =>
            {
                var result = new RemoteLaneResult(request.ExecutorId, request.Lane, request.FilterHash,
                    request.VerifyingCommitSha, request.CandidateTreeSha, request.MainSha, request.ManifestIdentity,
                    exitCode, [trx], TestSettings: request.TestSettings, TestSettingsHost: request.TestSettingsHost);
                return Task.FromResult(new RemoteLaneSubmission(new DiagnosticHandle(result, TailPath)));
            }
        };
        using var coordinator = new RemoteLaneCoordinator(new([entry], [Lane], null),
            new RemoteLaneCandidateIdentity("attempt", "goal", "commit", "tree", "main", "manifest"),
            _root, Path.Combine(_root, "attempt", "result"), executor, new ManualRemoteLaneClock(),
            TimeSpan.FromSeconds(1), null);
        Assert.True(coordinator.IsEligible(check));
        Assert.Equal(entry, coordinator.TryClaimIdleExecutor());

        var outcome = await coordinator.RunRemoteAsync(check, entry, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5),
            TestContext.Current.CancellationToken);

        Assert.Null(outcome.Accepted);
        Assert.Single(executor.Requests);
        return Assert.Single(RemoteExecutorHealthLedger.ReadAll(RemoteExecutorHealthLedger.ResolveStorePath(_root)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class DiagnosticHandle(RemoteLaneResult result, string tailPath)
        : IRemoteLaneHandle, IRemoteLaneAttemptDiagnosticsSource
    {
        public DateTimeOffset? NewestHeartbeat => null;
        public RemoteLaneResult TryGetResult() => result;
        public void Abandon() { }
        public RemoteLaneHandleDiagnostics Snapshot() => new(new(1, 0, "completed", null, null), [], null);

        public Task<RemoteLaneRunnerLogCapture> CaptureRunnerLogAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteLaneRunnerLogCapture(tailPath));
    }
}
