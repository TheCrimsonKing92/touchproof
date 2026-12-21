using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class MergeTrainHungLaneEvidenceTests
{
    private const string Lane = "fixture test lane";
    private const string Test = "Probe.HungTests.Waits";
    private const string Output = "waiting for the fixture gate";
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SilenceStoppedLane_ReplacedByPassingRerun_RetainsContentBoundHungLaneArtifactAfterCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        await Task.Run(() => MergeTrainPrefixBisectionTests.WithStore((workspace, fixture, store) =>
        {
            var root = workspace.OrchestratorDirectory;
            var prefix = Path.Combine(root, "attempt");
            var trx = fixture.WriteTrx((Test, "Passed"));
            var verifier = new RerunningVerifier(trx, cancellation.Token);
            var storage = new DotnetBuildStorageRoot(root);
            using var lease = AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(root);
            var saved = MergeTrainGateReceiptExecution.Run(verifier, root, fixture.Receipt.Identity, [], store, lease,
                ConductorAutonomyPolicy.Permissive, new Stopwatch(), () => DateTimeOffset.UnixEpoch,
                cancellation.Token, "train-gate-attempt", storage, new(ResultsPrefix: prefix));
            Assert.Equal(MergeTrainGateOutcome.Passed, saved.Outcome);

            Directory.Delete(prefix, recursive: true);
            Assert.False(File.Exists(verifier.HeartbeatPath));
            Assert.False(File.Exists(verifier.StdoutPath));
            Assert.False(File.Exists(verifier.StderrPath));

            var receipt = Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(saved.Identity.Value));
            var artifact = Assert.Single(receipt.GateEvidenceArtifacts, item => item.Kind == "hung-lane");
            Assert.Equal(Path.Combine(root, "merge-train-evidence", receipt.Identity.Value), Path.GetDirectoryName(artifact.Path));
            var bytes = File.ReadAllBytes(artifact.Path);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), artifact.Sha256);
            Assert.True(receipt.HasAuthoritativeLandingEvidence);
            using var document = JsonDocument.Parse(bytes);
            var record = document.RootElement;
            Assert.Equal(1, record.GetProperty("version").GetInt32());
            Assert.Equal(Lane, record.GetProperty("lane").GetString());
            Assert.StartsWith("attempt/", record.GetProperty("invocationId").GetString());
            Assert.Equal(Output, record.GetProperty("stdoutTail").GetString());
            var stop = record.GetProperty("stop");
            Assert.Equal("silence", stop.GetProperty("kind").GetString());
            Assert.Equal(verifier.Silence.TotalSeconds, stop.GetProperty("silenceSeconds").GetDouble());
            Assert.Equal(0d, stop.GetProperty("limitSeconds").GetDouble());
            var heartbeat = record.GetProperty("heartbeat");
            var expected = Assert.IsType<GateHeartbeatSnapshot>(verifier.LastHeartbeat);
            Assert.Equal("verification-check", heartbeat.GetProperty("phase").GetString());
            Assert.Equal(Lane, heartbeat.GetProperty("currentTarget").GetString());
            Assert.Equal(expected.PreStopProgressAt ?? expected.LastProgressAt, heartbeat.GetProperty("lastProgressAt").GetDateTimeOffset());
            Assert.Equal(Encoding.UTF8.GetByteCount(Output), heartbeat.GetProperty("outputBytes").GetInt64());
            Assert.Equal(Test, Assert.Single(record.GetProperty("testIdentity").GetProperty("tests").EnumerateArray()).GetString());
        }), cancellation.Token);
    }

    [Fact]
    public void StdoutTail_NeverExceedsMaxStdoutTailBytes()
    {
        var limit = MergeTrainHungLaneEvidence.MaxStdoutTailBytes;
        Assert.Equal(16384, limit);
        var emoji = string.Concat(Enumerable.Repeat("😀", limit / 4));
        Assert.Equal(emoji, AcceptanceHungLaneSnapshot.BoundStdoutTail(emoji));
        var tail = AcceptanceHungLaneSnapshot.BoundStdoutTail("discard me " + emoji + "x");
        Assert.Equal(emoji[2..] + "x", tail);
        Assert.InRange(Encoding.UTF8.GetByteCount(tail), limit - 3, limit);
        Assert.DoesNotContain("\uFFFD", tail);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tool-missing")]
    public void StackCaptureWithoutTest_RecordsTypedUnavailableReason(string? reason)
    {
        var record = MergeTrainHungLaneEvidence.Build(new(Lane, "invocation", null, null, TimeSpan.FromMinutes(1),
            "", null, null, "heartbeat-unavailable", [], reason));
        var identity = Assert.IsType<MergeTrainHungLaneEvidence.TestIdentity>(record.TestIdentity);
        Assert.Equal(reason is null ? MergeTrainHungLaneEvidence.TestUnavailable.StackCaptureNoTest
            : MergeTrainHungLaneEvidence.TestUnavailable.StackCaptureUnavailable, identity.UnavailableReason);
        Assert.Null(identity.Tests);
        Assert.Equal(reason, identity.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContentBoundEvidence_AcceptsHungLaneArtifactAndKeepsLegacyReceipts(bool hungLane)
    {
        MergeTrainPrefixBisectionTests.WithStore((_, fixture, store) =>
        {
            var payload = MergeTrainHungLaneEvidence.Serialize(MergeTrainHungLaneEvidence.Build(
                new(Lane, "invocation", null, null, TimeSpan.FromMinutes(1), Output, null, null,
                    "heartbeat-unavailable", [Test], null)));
            var saved = store.SaveGateReceipt(fixture.Receipt with { HungLaneEvidencePayloads = hungLane ? [payload] : [] });
            var receipt = Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(saved.Identity.Value));
            Assert.True(AcceptanceCohortGateEvidence.HasContentBoundEvidence(receipt.GateTestResultPaths, receipt.GateEvidenceArtifacts));
            Assert.Equal(hungLane ? new[] { "trx", "gate-verdict", "hung-lane" } : new[] { "trx", "gate-verdict" },
                receipt.GateEvidenceArtifacts.Select(artifact => artifact.Kind));
            if (hungLane)
            {
                File.AppendAllText(receipt.GateEvidenceArtifacts[2].Path, " ");
                Assert.False(AcceptanceCohortGateEvidence.HasContentBoundEvidence(receipt.GateTestResultPaths, receipt.GateEvidenceArtifacts));
            }
        });
    }

    [Fact]
    public void Documentation_NamesRetainedHungLaneEvidenceAsAttributionInput()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var inventory = doc.IndexOf("### M8 inventory", StringComparison.Ordinal);
        var gaps = doc.IndexOf("## Gaps", StringComparison.Ordinal);
        var section = doc[doc.IndexOf("## M8.", StringComparison.Ordinal)..inventory];
        Assert.Contains("For Inconclusive and Unavailable, the retained `hung-lane` artifacts are an attribution input.", section);
        Assert.Contains("Receipt `hung-lane` artifacts | Attribution input to Inconclusive and Unavailable", doc[inventory..gaps]);
        var gap = Assert.Single(doc[gaps..].Split('\n'), line => line.StartsWith("17. ", StringComparison.Ordinal));
        Assert.Contains("resolved", gap);
        Assert.Contains("absorbs 77d2a46b and 7ca1ee6b", gap);
        Assert.DoesNotContain("pending", gap, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RerunningVerifier(string trx, CancellationToken token) : IGoalAcceptanceVerifier
    {
        private static string PowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        internal string? HeartbeatPath { get; private set; }
        internal string? StdoutPath { get; private set; }
        internal string? StderrPath { get; private set; }
        internal TimeSpan Silence { get; private set; }
        internal GateHeartbeatSnapshot? LastHeartbeat { get; private set; }

        public async Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            var owner = Assert.IsType<AcceptanceAttemptExecutionOwner>(executionOwner);
            var prefix = Assert.IsType<string>(owner.ArtifactResultsPrefix);
            Directory.CreateDirectory(prefix);
            HeartbeatPath = Path.Combine(prefix, "first-heartbeat.json");
            var heartbeat = new GateHeartbeatContext(goalId?.Value, "verification-check", Lane, stableSlotIndex,
                HeartbeatPath, null, "", null) { CaptureTestHostStacks = true, AttemptIdentity = owner.Identity };
            var eventPrefix = "mcg-hung-lane-" + Guid.NewGuid().ToString("N");
            var stdoutReadyName = eventPrefix + "-stdout-ready";
            var releaseName = eventPrefix + "-release";
            using var stdoutReady = new EventWaitHandle(false, EventResetMode.ManualReset, stdoutReadyName);
            using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var registry = WorkerProcessJobs.UseRegistryScopeForTests(null);
            using var stalls = AcceptanceLaneStallMonitor.PushInputsForTests(TimeSpan.Zero, _ => { });
            using var tree = AcceptanceLaneStallTreeSnapshot.PushInputsForTests(new(Delay: (_, _) => Task.CompletedTask));
            using var stacks = AcceptanceLaneTimeoutStackCapture.PushInputsForTests(new(ResolveStack: () => PowerShell,
                ResolveDump: () => null, StackArguments: _ => Script($"""
                    [Console]::WriteLine('Thread (0x1):')
                    [Console]::WriteLine('  Probe!{Test}()')
                    [Console]::WriteLine('  xunit.v3.core!Xunit.v3.TestRunner.InvokeTest()')
                    """)[1..]));
            var stopped = await AcceptanceProcessRunner.RunProcessAsync(Script($"""
                $stdoutReady = [Threading.EventWaitHandle]::OpenExisting('{stdoutReadyName}')
                $release = [Threading.EventWaitHandle]::OpenExisting('{releaseName}')
                [Console]::Write('{Output}')
                [Console]::Out.Flush()
                [void]$stdoutReady.Set()
                [void]$release.WaitOne()
                """), worktreePath, TimeSpan.FromMinutes(5), false, stop.Token,
                cleanupObserver: observation =>
                {
                    if (observation.Stage != "started") return;
                    var signal = WaitHandle.WaitAny([stdoutReady, stop.Token.WaitHandle], HangGuard);
                    stop.Token.ThrowIfCancellationRequested();
                    if (signal == WaitHandle.WaitTimeout)
                        throw new TimeoutException("The blocked lane did not write its stdout marker.");
                },
                heartbeatContext: heartbeat,
                attemptResultsPrefix: prefix, gateInvocationId: owner.Identity.AttemptId,
                heartbeatInterval: TimeSpan.FromMilliseconds(25), keepCaptureFiles: false,
                captureObserver: (stdout, stderr, _) => (StdoutPath, StderrPath) = (stdout, stderr))
                .ConfigureAwait(false);
            Assert.True(stopped.TimedOut);
            Assert.Equal(TimeSpan.Zero, stopped.LaneStallLimit);
            Silence = Assert.IsType<TimeSpan>(stopped.LaneStallSilence);
            LastHeartbeat = GateHeartbeatArtifacts.TryReadSnapshot(HeartbeatPath);
            Assert.False(File.Exists(Assert.IsType<string>(StdoutPath)));
            Assert.False(File.Exists(Assert.IsType<string>(StderrPath)));

            var pass = await AcceptanceProcessRunner.RunProcessAsync(Script("exit 0"), worktreePath,
                HangGuard, false, stop.Token, keepCaptureFiles: false).ConfigureAwait(false);
            var first = new AcceptanceCheckResult(Lane, false, stopped.ExitCode, stopped.Output,
                CompletionDecision: new(false, AcceptanceShardCompletionPredicates.TimedOut, true, -1, null, null, "missing"));
            var rerun = new AcceptanceCheckResult(Lane, pass.ExitCode == 0, pass.ExitCode, pass.Output,
                TestResultPaths: [trx], CompletionDecision: new(true, null, false, 0, 1, 1, "passed"));
            var replacement = Assert.IsType<AcceptanceCheckResult>(AcceptanceTimedOutProbeEvidence.TryComposeRerunPass(
                first, rerun, "first", "rerun", new("growing", 0)));
            Assert.True(replacement.Passed);
            Assert.NotNull(replacement.LaneRerun);
            File.Delete(HeartbeatPath);
            return new(true, false, 0, null, Retried: true, Checks: [replacement], TestResultPaths: [trx]);
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new NotSupportedException();

        private static string[] Script(string script) =>
            [PowerShell, "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; " + script];
    }
}
