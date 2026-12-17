using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection("IsolatedProcessSpawning")]
public sealed class RemoteFirstFocusedEvidenceTests : RemoteFirstFocusedEvidenceFixture
{
    [Fact]
    public async Task SshStagingStaysInsidePathBudgetForConductorShapedRunId()
    {
        await using var fake = new FakeSshRemoteLaneTransport();
        using var scenario = CreateScenario();
        ConfigureSsh(scenario, fake);
        const string runId = "619be9fd-pre-review-20261022131924006-84312abfcad84b9bac9a397104fcf743";
        var attemptFolder = Path.Combine(scenario.Root, ".orchestrator", "pre-review-evidence-attempts", scenario.Goal.Value);
        var observedEntries = new ConcurrentQueue<string>();
        var workingDirectories = new ConcurrentQueue<string>();
        fake.FetchContents[FakeSshRemoteLaneTransport.RunnerTrxOne] = RemoteTrx();
        scenario.Overrides.RemoteLaneTransportRunnerForTests = Transport;

        var pending = scenario.DirectAsync([FocusedCheck()], runId: runId,
            resultsPrefix: Path.Combine(attemptFolder, runId + "-candidate"));
        await Event(pending, "remote SSH verdict returned");
        var result = Assert.Single((await pending).Results);
        Assert.True(result.Passed);
        Assert.Equal("remote-executor=fixture-executor", result.ResultSummary);
        Assert.Equal(3, result.ExecutedTestCount);
        Assert.Equal(0, scenario.LocalCalls);
        Assert.NotEmpty(workingDirectories);
        Assert.All(workingDirectories, directory => Assert.StartsWith(attemptFolder + Path.DirectorySeparatorChar, directory));
        var entries = observedEntries.Distinct().ToArray();
        Assert.Contains(entries, path => Path.GetFileName(path) == "status.json");
        foreach (var path in entries.Except(result.TestResultPaths!))
        {
            var representativeLength = SshRemoteLaneExecutor.RepresentativeAttemptFolderLength + 1 +
                Path.GetRelativePath(attemptFolder, path).Length + 4;
            Assert.True(representativeLength < SshRemoteLaneExecutor.StagingPathBudget,
                $"Staging entry exceeds path budget: {path} ({representativeLength})");
        }

        async Task<GoalAcceptanceVerifier.CommandResult> Transport(string[] args, string directory, TimeSpan bound, CancellationToken token)
        {
            workingDirectories.Enqueue(directory);
            if (args[3] == "job.json")
            {
                using var job = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "job.json")));
                var fields = new[] { "attemptId", "executorId", "lane", "filterHash", "mainSha", "manifestIdentity" }
                    .ToDictionary(name => name, name => (object?)job.RootElement.GetProperty(name).GetString());
                fields["commitSha"] = job.RootElement.GetProperty("sha").GetString();
                fields["treeSha"] = scenario.Tree;
                fields["state"] = "completed";
                fields["exitCode"] = 0;
                fields["trx"] = new[] { FakeSshRemoteLaneTransport.RunnerTrxOne };
                await fake.Polls.Writer.WriteAsync(new(fields), token);
            }
            var command = await fake.Transport(args, directory, bound, token);
            // Observe temporary fetch writes before the handle moves or deletes them.
            foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                observedEntries.Enqueue(path);
            return command;
        }
    }

    [Fact]
    public async Task SlowPollInFlightPastLease_CompletedResult_Accepted()
    {
        using var scenario = CreateScenario();
        await using var lane = new SshLeaseFixture(scenario);
        await lane.WaitForPollStart();
        await lane.Poll(new(new() { ["attemptId"] = lane.Request.AttemptId, ["state"] = "running" }, "b1"));
        await lane.DecideHealthy();

        await lane.WaitForPollStart();
        scenario.Clock.Advance(TimeSpan.FromSeconds(70));
        await lane.DecideHealthy();
        await lane.Poll(RemoteLaneLeaseFirstPollMissTests.CompletedPoll(lane.Request, "b1"));

        var result = Assert.Single((await lane.Finish()).Results);
        Assert.True(result.Passed);
        Assert.Equal("remote-executor=fixture-executor", result.ResultSummary);
        Assert.Equal(0, scenario.LocalCalls);
        Assert.Equal(RemoteLaneOutcomeCode.Accepted, Assert.Single(scenario.Health()).Outcome);
    }

    [Fact]
    public async Task LeaseExpiryAfterFailedPollsNamesLastPollError()
    {
        using var scenario = CreateScenario();
        await using var lane = new SshLeaseFixture(scenario);
        await lane.WaitForPollStart();
        await lane.Poll(new(null, Exit: 1, Stderr: "poll-1-x: No such file or directory"));
        await lane.DecideHealthy();

        await lane.WaitForPollStart();
        scenario.Clock.Advance(TimeSpan.FromSeconds(61));
        await lane.DecideHealthy();
        await lane.Poll(new(null, Exit: 1, Stderr: "poll-2-x: No such file or directory"));

        var result = Assert.Single((await lane.Finish()).Results);
        Assert.Equal("local-passed", result.OutputTail);
        Assert.Equal(1, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(RemoteLaneOutcomeCode.LeaseExpired, row.Outcome);
        Assert.StartsWith("remote-first-fallback: lease-expired failed-polls=", row.Reason);
        Assert.Contains("last-poll-error=poll-2-x: No such file or directory", row.Reason);
        var poll = row.Attempt!.LeaseDecision!.Snapshot!.Poll;
        Assert.Equal(2, poll.Count);
        Assert.Equal(30_500, poll.DurationP50Ms);
        Assert.Equal(61_000, poll.DurationMaxMs);
    }

    private sealed class SshLeaseFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly FakeSshRemoteLaneTransport _fake = new();
        private readonly Channel<bool> _starts = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _completions = Channel.CreateUnbounded<bool>();
        private readonly TaskCompletionSource<RemoteLaneGatedDecisionHandle> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FakeRemoteLaneExecutor _executor;
        private readonly Task<RemoteFirstFocusedEvidence.Outcome> _pending;
        internal RemoteLaneRequest Request => Assert.Single(_executor.Requests);

        internal SshLeaseFixture(Scenario scenario)
        {
            ConfigureSsh(scenario, _fake);
            _fake.FetchContents[FakeSshRemoteLaneTransport.RunnerTrxOne] = RemoteTrx();
            var ssh = new SshRemoteLaneExecutor(RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(scenario.ConfigurationPath),
                scenario.Root, scenario.Prefix, scenario.Clock, Transport, _fake.Git, TimeSpan.Zero,
                _ => _completions.Writer.TryWrite(true));
            _executor = new FakeRemoteLaneExecutor
            {
                Submit = async (request, token) =>
                {
                    var submission = await ssh.SubmitAsync(request, token);
                    var handle = Assert.IsType<SshRemoteLaneHandle>(submission.Handle);
                    _fake.Handle = handle;
                    var gate = new RemoteLaneGatedDecisionHandle(handle, _stop.Token);
                    _gate.SetResult(gate);
                    return submission with { Handle = new RemoteLaneLeaseFirstPollMissTests.EvidenceHandle(handle, gate) };
                }
            };
            scenario.Overrides.RemoteLaneExecutorForTests = _executor;
            var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck
            {
                Name = "reviewer focused evidence: AlphaTests", Type = "dotnet-test", Project = Project,
                Runner = "mtp", Arguments = ["--filter", "FullyQualifiedName~AlphaTests"], IsFocusedEvidenceSelection = true,
                TimeoutMinutes = 2,
                FocusedEvidenceSelections = [[new("AlphaTests", "AlphaTests", GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Class,
                    "AlphaTests", "AlphaTests")]]
            };
            _pending = scenario.DirectAsync([check], token: _stop.Token);
        }

        internal Task WaitForPollStart() => Event(_starts.Reader.ReadAsync(_stop.Token).AsTask(), "SSH status poll entered");

        internal async Task Poll(FakeSshRemoteLaneTransport.Poll poll)
        {
            await _fake.Polls.Writer.WriteAsync(poll, _stop.Token);
            await Event(_completions.Reader.ReadAsync(_stop.Token).AsTask(), "SSH status poll processed");
        }

        internal async Task DecideHealthy()
        {
            var gate = await PermitDecision();
            var decision = gate.Decisions.Reader.ReadAsync(_stop.Token).AsTask();
            var either = Task.WhenAny(decision, _pending);
            await Event(either, "focused lease decision or terminal outcome");
            if (await either == _pending)
            {
                var result = Assert.Single((await _pending).Results);
                Assert.Fail($"Focused lane finished during a pending poll with {result.ResultSummary ?? result.OutputTail}.");
            }
            await decision;
        }

        internal async Task<RemoteFirstFocusedEvidence.Outcome> Finish()
        {
            await PermitDecision();
            await Event(_pending, "focused verdict returned");
            return await _pending;
        }

        private async Task<RemoteLaneGatedDecisionHandle> PermitDecision()
        {
            await Event(_gate.Task, "focused SSH handle submitted");
            var gate = await _gate.Task;
            await gate.Permit.Writer.WriteAsync(true, _stop.Token);
            return gate;
        }

        private Task<GoalAcceptanceVerifier.CommandResult> Transport(string[] args, string directory,
            TimeSpan bound, CancellationToken token)
        {
            if (args[3].EndsWith("/status.json", StringComparison.Ordinal)) _starts.Writer.TryWrite(true);
            return _fake.Transport(args, directory, bound, token);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await Event(_pending, "focused run stopped during cleanup"); }
            catch (OperationCanceledException) { }
            finally
            {
                if (_fake.Handle is { } handle && handle.QueuedJobCancellation is { } cancellation)
                    await Event(cancellation, "focused queued cancellation completed");
                await _fake.DisposeAsync();
                _stop.Dispose();
            }
        }
    }

    private static void ConfigureSsh(Scenario scenario, FakeSshRemoteLaneTransport fake)
    {
        File.WriteAllText(scenario.ConfigurationPath, JsonSerializer.Serialize(new
        {
            executors = new[] { new { id = "fixture-executor", leaseSeconds = 60, slots = 1, transport = "ssh",
                runnerAlias = "runner", adminAlias = "admin", remoteRepository = "C:/repo/bare.git", runRoot = "C:/mcg-executor",
                pollSeconds = 1, occupancyProbe = false, toolsDigestCheck = false } },
            lanes = Array.Empty<string>(), machineLocalResourceKeys = new[] { "machine-local" },
            focusedEvidence = new { mode = "remote-first", sampleEvery = 9999, graceSeconds = 300 }
        }));
        scenario.Overrides.RemoteLaneExecutorForTests = null;
        scenario.Overrides.RemoteLaneTransportRunnerForTests = fake.Transport;
        scenario.Overrides.RemoteLaneGitRunnerForTests = fake.Git;
    }

    private static string RemoteTrx()
    {
        string[] identities = ["AlphaTests.Remote", "AlphaTests.Second", "AlphaTests.Third"];
        var definitions = identities.Select((identity, index) => new XElement("UnitTest",
            new XAttribute("id", "test-" + index), new XAttribute("name", identity),
            new XElement("TestMethod", new XAttribute("className", "AlphaTests"),
                new XAttribute("name", identity[(identity.LastIndexOf('.') + 1)..]))));
        var results = identities.Select((identity, index) => new XElement("UnitTestResult",
            new XAttribute("testId", "test-" + index), new XAttribute("testName", identity), new XAttribute("outcome", "Passed")));
        return new XDocument(new XElement("TestRun", new XElement("TestDefinitions", definitions), new XElement("Results", results),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("total", 3), new XAttribute("executed", 3), new XAttribute("passed", 3),
                new XAttribute("failed", 0), new XAttribute("notExecuted", 0))))).ToString();
    }

    [Fact]
    public async Task Accepted_BoundReceipt_ReturnsRemoteVerdictWithCustody()
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        var result = Assert.Single((await scenario.DirectAsync([FocusedCheck()])).Results);
        Assert.True(result.Passed);
        Assert.Equal("remote-executor=fixture-executor", result.ResultSummary);
        Assert.Equal(3, result.ExecutedTestCount);
        Assert.Equal("direct-attempt", result.TestResultAttemptId);
        Assert.Equal(0, scenario.LocalCalls);
        Assert.All(result.TestResultPaths!, path =>
        {
            Assert.True(File.Exists(path));
            Assert.StartsWith(Path.GetDirectoryName(scenario.Prefix)!, path);
        });
        var request = Assert.Single(fake.Requests);
        Assert.Equal(scenario.Head, request.VerifyingCommitSha);
        Assert.Equal(scenario.Tree, request.CandidateTreeSha);
        Assert.Equal(scenario.Head, request.MainSha);
        Assert.Equal(GoalAcceptanceVerifier.ShortHash(request.Filter), request.FilterHash);
        Assert.Equal(RemoteFocusedEvidenceShadow.ManifestIdentity(Project, request.Filter, "mtp"), request.ManifestIdentity);
        Assert.Equal(RemoteLaneOutcomeCode.Accepted, Assert.Single(scenario.Health()).Outcome);
        Assert.Null(Assert.Single(scenario.Health()).EvidenceShadow);
    }

    [Fact]
    public async Task RemoteRed_NamedTestFailure_ReturnsFailedVerdictWithoutLocalRun()
    {
        using var scenario = CreateScenario();
        scenario.CompletedExecutor(red: true);
        var result = Assert.Single((await scenario.DirectAsync([FocusedCheck()])).Results);
        Assert.False(result.Passed);
        Assert.Equal(["AlphaTests.RemoteFailure"], result.FailingTestIdentities);
        Assert.All(result.TestResultPaths!, path => Assert.True(File.Exists(path)));
        Assert.Equal(0, scenario.LocalCalls);
        Assert.Equal(RemoteLaneOutcomeCode.RemoteRed, Assert.Single(scenario.Health()).Outcome);
    }

    [Fact]
    public async Task RemoteRed_LongCheckName_ReportsNamedFailureNotMissing()
    {
        using var scenario = CreateScenario();
        scenario.CompletedExecutor(red: true);
        var focused = FocusedCheck();
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "reviewer focused evidence: infrastructure tests " + string.Join("|",
                Enumerable.Range(1, 40).Select(n => $"FullyQualifiedName~Class{n}Fixture")),
            Type = focused.Type, Project = focused.Project, Runner = focused.Runner,
            Arguments = focused.Arguments, IsFocusedEvidenceSelection = focused.IsFocusedEvidenceSelection,
            TimeoutMinutes = focused.TimeoutMinutes, ExclusiveResourceKeys = focused.ExclusiveResourceKeys,
            RequiresBuildSystemChange = focused.RequiresBuildSystemChange,
            FocusedEvidenceSelections = focused.FocusedEvidenceSelections
        };
        Assert.True(check.Name.Length >= 1000);

        var result = Assert.Single((await scenario.DirectAsync([check])).Results);

        Assert.False(result.Passed);
        Assert.StartsWith("remote-first verdict exit=1 failed=1 first=AlphaTests.RemoteFailure:", result.OutputTail);
        Assert.DoesNotContain("trx=missing", result.OutputTail);
        Assert.Equal(0, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(RemoteLaneOutcomeCode.RemoteRed, row.Outcome);
        Assert.Equal(result.OutputTail, row.Reason);
        var laneFolder = Path.GetDirectoryName(Assert.Single(result.TestResultPaths!))!;
        Assert.Empty(Directory.GetFiles(laneFolder, "remote-red-*.trx"));
    }

    [Theory]
    [InlineData("unreachable", "Unreachable")]
    [InlineData("transport-unavailable", "TransportUnavailable")]
    [InlineData("executor-busy", "ExecutorBusy")]
    [InlineData("commit", "BindingMismatchCommit")]
    [InlineData("tree", "BindingMismatchTree")]
    [InlineData("main", "BindingMismatchMain")]
    [InlineData("filter", "BindingMismatchFilter")]
    [InlineData("lane", "BindingMismatchFilter")]
    [InlineData("executor", "BindingMismatchExecutor")]
    [InlineData("manifest", "BindingMismatchManifest")]
    [InlineData("trx", "TrxIncomplete")]
    [InlineData("exception", "Unreachable")]
    public async Task RemoteFault_RejectsVerdictAndRecordsFallback(string fault, string expected)
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor(change: result => fault switch
        {
            "commit" => result with { VerifyingCommitSha = "wrong" },
            "tree" => result with { ObservedTreeSha = "wrong" },
            "main" => result with { MainSha = "wrong" },
            "filter" => result with { FilterHash = "wrong" },
            "lane" => result with { Lane = "wrong" },
            "executor" => result with { ExecutorId = "wrong" },
            "manifest" => result with { ManifestIdentity = "wrong" },
            "trx" => result with { TestResultPaths = [] },
            _ => result
        });
        if (fault is "unreachable" or "transport-unavailable" or "executor-busy")
            fake.Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(null, fault));
        if (fault == "exception") fake.Submit = (_, _) => throw new InvalidOperationException("fixture-submit-fault");
        var result = Assert.Single((await scenario.DirectAsync([FocusedCheck()])).Results);
        Assert.Equal("local-passed", result.OutputTail);
        Assert.Null(result.ResultSummary);
        Assert.Equal(1, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(Enum.Parse<RemoteLaneOutcomeCode>(expected), row.Outcome);
        Assert.StartsWith("remote-first-fallback", row.Reason);
        Assert.Contains(scenario.Progress, line => line.Contains("remote-first-fallback", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "LeaseExpired")]
    [InlineData(true, "LaneTimeout")]
    public async Task PendingLane_InjectedClock_RecordsTimeout(bool fresh, string expected)
    {
        using var scenario = CreateScenario();
        scenario.Configure(lease: fresh ? 600 : 5);
        var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
        var advanced = 0;
        handle.OnHeartbeatRead = () =>
        {
            if (Interlocked.Exchange(ref advanced, 1) == 0)
            {
                scenario.Clock.Advance(TimeSpan.FromSeconds(fresh ? 61 : 6));
                if (fresh) handle.Heartbeat(scenario.Clock.GetUtcNow());
            }
        };
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        { Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(handle)) };
        var result = Assert.Single((await scenario.DirectAsync([FocusedCheck()])).Results);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(Enum.Parse<RemoteLaneOutcomeCode>(expected), row.Outcome);
        if (fresh)
        {
            AssertTimeout(result, "lane-timeout", 61_000);
            Assert.Equal(0, scenario.LocalCalls);
            Assert.Equal("lane-timeout", row.Reason);
        }
        else
        {
            Assert.True(result.Passed);
            Assert.Equal("local-passed", result.OutputTail);
            Assert.Equal(1, scenario.LocalCalls);
            Assert.Equal("remote-first-fallback: lease-expired", row.Reason);
        }
        Assert.DoesNotContain(scenario.Progress, IsPhaseBoundLine);
        await Event(handle.Abandoned.Task, "timed out handle abandoned");
    }

    [Fact]
    public async Task NonCooperativeSubmit_GraceExpired_FailsWithTimeoutAndFencesLateResult()
    {
        using var scenario = CreateScenario();
        scenario.Configure(grace: 3);
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        { Submit = (_, _) => { submitted.TrySetResult(); return late.Task; } };
        var pending = scenario.DirectAsync([FocusedCheck()]);
        await Event(submitted.Task, "non-cooperative submission started with its grace timer armed");
        scenario.Clock.Advance(TimeSpan.FromSeconds(64));
        await Event(pending, "grace timeout completed");
        AssertTimeout(Assert.Single((await pending).Results), "cancelled-after-grace", 64_000);
        Assert.Equal(0, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(RemoteLaneOutcomeCode.CancelledAfterGrace, row.Outcome);
        Assert.Equal("cancelled-after-grace", row.Reason);
        Assert.DoesNotContain(scenario.Progress, IsPhaseBoundLine);
        var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
        late.SetResult(new(handle));
        await Event(handle.Abandoned.Task, "late handle abandoned");
        Assert.Single(scenario.Health());
    }

    [Fact]
    public async Task NeverCompletingSubmitAndBlockingRelease_PhaseBound_Returns()
    {
        using var scenario = CreateScenario();
        scenario.Configure(grace: 3);
        var submitted = new TaskCompletionSource<RemoteLaneRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeRemoteLaneExecutor
        { Submit = (request, _) => { submitted.TrySetResult(request); return never.Task; } };
        scenario.Overrides.RemoteLaneExecutorForTests = fake;
        var waitingCheck = FocusedCheck("BetaTests");
        var waitingLane = RemoteFocusedEvidenceShadow.LaneName(Project, waitingCheck.Arguments[1]);
        var waitingTimeoutRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phaseLine = WatchPhaseBound(scenario, waitingLane, waitingTimeoutRecorded);
        var checks = new FocusedEvidenceCheckPlan([FocusedCheck(), waitingCheck], new HeavyCheckHistory());
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localCalls = 0;
        var pending = RunDirectAsync(scenario, Local, checks, releaseExecutor: async (_, release) =>
        {
            releaseEntered.TrySetResult();
            await releaseGate.Task;
            release();
            released.TrySetResult();
        });
        try
        {
            await Event(submitted.Task, "non-cooperative submission started with its grace timer armed");
            var running = await submitted.Task;
            Assert.Equal("FullyQualifiedName~AlphaTests", running.Filter);
            scenario.Clock.Advance(TimeSpan.FromSeconds(64));
            await Event(releaseEntered.Task, "executor release entered after grace");
            // test-design-discipline: allow-negative-wait - the release gate is closed and the phase deadline has not been advanced.
            Assert.False(pending.IsCompleted);
            scenario.Clock.Advance(TimeSpan.FromSeconds(4));
            await Event(pending, "whole remote phase returned with executor release and a queued lane still pending");
            Assert.Collection((await pending).Results,
                result => AssertTimeout(result, "cancelled-after-grace", 64_000),
                result => AssertTimeout(result, "cancelled-after-grace", 68_000));
            Assert.Equal(0, localCalls);
            Assert.Single(fake.Requests);
            await Event(phaseLine.Task, "whole-phase deadline progress");
            await Event(waitingTimeoutRecorded.Task, "queued lane recorded its phase timeout");
            var rows = scenario.Health();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Equal(RemoteLaneOutcomeCode.CancelledAfterGrace, row.Outcome));
            var lanes = new[] { $"{running.Lane}:cleanup-pending", $"{waitingLane}:finalized" }.Order(StringComparer.Ordinal);
            Assert.Equal($"REMOTE_FIRST_FOCUSED_EVIDENCE_PHASE_BOUND elapsed_ms=68000 bound_ms=68000 lanes={string.Join(",", lanes)}",
                Assert.Single(scenario.Progress.Where(IsPhaseBoundLine)));
        }
        finally
        {
            releaseGate.TrySetResult();
            if (releaseEntered.Task.IsCompleted) await Event(released.Task, "background executor release finished");
        }

        Task<IReadOnlyList<AcceptanceCheckResult>> Local(IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> checks)
        {
            localCalls += checks.Count;
            return Task.FromResult<IReadOnlyList<AcceptanceCheckResult>>(checks.Select(check =>
                new AcceptanceCheckResult(check.Name, true, 0, "local-passed")).ToArray());
        }
    }

    [Fact]
    public async Task PhaseBound_FinalizesUnfinishedLaneAndNamesItInProgress()
    {
        using var scenario = CreateScenario();
        scenario.Configure(grace: 3);
        var fake = scenario.CompletedExecutor();
        var lane = RemoteFocusedEvidenceShadow.LaneName(Project, "FullyQualifiedName~AlphaTests");
        var timeoutRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phaseLine = WatchPhaseBound(scenario, lane, timeoutRecorded);
        var permitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var permitGate = new ManualResetEventSlim();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = RunDirectAsync(scenario, _ => throw new InvalidOperationException("Timed out lane ran locally"),
            releasePermit: () =>
            {
                permitEntered.SetResult();
                permitGate.Wait();
            },
            releaseExecutor: (_, release) =>
            {
                release();
                released.SetResult();
                return Task.CompletedTask;
            });
        try
        {
            await Event(permitEntered.Task, "claimed lane blocked before submission");
            scenario.Clock.Advance(TimeSpan.FromSeconds(68));
            await Event(pending, "phase bound finalized the lane before its submission");
            var result = Assert.Single((await pending).Results);
            AssertTimeout(result, "cancelled-after-grace", 68_000);
            await Event(phaseLine.Task, "progress named the force-finalized lane");
            Assert.Equal($"REMOTE_FIRST_FOCUSED_EVIDENCE_PHASE_BOUND elapsed_ms=68000 bound_ms=68000 lanes={lane}:finalized",
                Assert.Single(scenario.Progress.Where(IsPhaseBoundLine)));
            await Event(timeoutRecorded.Task, "force-finalized lane recorded its outcome");
            Assert.Equal(RemoteLaneOutcomeCode.CancelledAfterGrace, Assert.Single(scenario.Health()).Outcome);
        }
        finally
        {
            permitGate.Set();
            if (permitEntered.Task.IsCompleted) await Event(released.Task, "force-finalized lane released its claim");
        }
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("not-eligible", "NotEligibleExclusiveResource")]
    [InlineData("no-idle-executor", "ShadowSkippedNoExecutor")]
    [InlineData("fixture-unreachable", "Unreachable")]
    [InlineData("executor-busy", "ExecutorBusy")]
    [InlineData("executor-tools-mismatch", "ExecutorToolsMismatch")]
    public async Task FallbackReason_RunsLocalAndReturnsLocalVerdict(string reason, string expected)
    {
        using var scenario = CreateScenario();
        using var claim = reason == "no-idle-executor"
            ? RemoteExecutorOccupancy.TryClaimExclusive(AcceptancePartitionVerdictCache.ResolveHostStateRoot(scenario.Root), "fixture-executor")
            : null;
        if (reason == "no-idle-executor") Assert.NotNull(claim);
        var fake = new FakeRemoteLaneExecutor { Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(null, reason)) };
        scenario.Overrides.RemoteLaneExecutorForTests = fake;
        var check = reason == "not-eligible" ? FocusedCheck(keys: ["foreign-key"]) : FocusedCheck();
        var result = Assert.Single((await scenario.DirectAsync([check])).Results);
        Assert.True(result.Passed);
        Assert.Equal("local-passed", result.OutputTail);
        Assert.Equal(1, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(Enum.Parse<RemoteLaneOutcomeCode>(expected), row.Outcome);
        Assert.StartsWith("remote-first-fallback", row.Reason);
    }

    [Fact]
    public async Task LaneTimeoutAndGraceExpiryKeepBothChecksOutOfTheLocalRunner()
    {
        using var scenario = CreateScenario();
        scenario.Configure(slots: 2, lease: 600, grace: 3);
        var alpha = FocusedCheck();
        var beta = FocusedCheck("BetaTests");
        var alphaSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaSubmission = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var betaSubmission = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) =>
            {
                if (request.Filter == alpha.Arguments[1])
                {
                    alphaSubmitted.SetResult();
                    return alphaSubmission.Task;
                }
                betaSubmitted.SetResult();
                return betaSubmission.Task;
            }
        };

        try
        {
            var pending = scenario.DirectAsync([alpha, beta], keepGoing: true, token: TestContext.Current.CancellationToken);
            await Event(Task.WhenAll(alphaSubmitted.Task, betaSubmitted.Task), "both lane submissions started");
            scenario.Clock.Advance(TimeSpan.FromSeconds(61));
            alphaSubmission.SetResult(new(handle));
            await Event(handle.Abandoned.Task, "Alpha's lane timeout abandoned its handle");
            scenario.Clock.Advance(TimeSpan.FromSeconds(3));
            await Event(pending, "Beta's submission grace expired");

            Assert.Collection((await pending).Results, result => AssertTimeout(result, "lane-timeout", 61_000),
                result => AssertTimeout(result, "cancelled-after-grace", 64_000));
            Assert.Equal(0, scenario.LocalCalls);
            var health = scenario.Health();
            Assert.Contains(health, row => row.Outcome == RemoteLaneOutcomeCode.LaneTimeout);
            Assert.Contains(health, row => row.Outcome == RemoteLaneOutcomeCode.CancelledAfterGrace);
        }
        finally
        {
            alphaSubmission.TrySetResult(new(null, "fixture-cleanup"));
            betaSubmission.TrySetResult(new(null, "fixture-cleanup"));
        }
    }

    [Fact]
    public async Task TimeoutAndSubmissionFailure_ContinueAfterFailure_RunsOnlyFallbackLocally()
    {
        using var scenario = CreateScenario();
        scenario.Configure(slots: 2, lease: 600);
        var handle = new FakeRemoteLaneExecutor.Handle(scenario.Clock.GetUtcNow());
        handle.OnHeartbeatRead = () => scenario.Clock.Advance(TimeSpan.FromSeconds(61));
        var timeoutCheck = FocusedCheck();
        var fallbackCheck = FocusedCheck("BetaTests");
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) => Task.FromResult(request.Filter == timeoutCheck.Arguments[1]
                ? new RemoteLaneSubmission(handle)
                : new RemoteLaneSubmission(null, "fixture-unreachable"))
        };
        var pending = scenario.DirectAsync([timeoutCheck, fallbackCheck], keepGoing: true, local: checks =>
        {
            Assert.Same(fallbackCheck, Assert.Single(checks));
            return Task.FromResult<IReadOnlyList<AcceptanceCheckResult>>([new(fallbackCheck.Name, true, 0, "local-passed")]);
        });
        await Event(pending, "remote timeout returned alongside the local fallback verdict");
        var results = (await pending).Results;
        Assert.Collection(results, result => AssertTimeout(result, "lane-timeout", 61_000),
            result => Assert.Equal("local-passed", result.OutputTail));
        await Event(handle.Abandoned.Task, "mixed attempt abandoned the timed out handle");
    }

    private static bool IsPhaseBoundLine(string line) =>
        line.StartsWith("REMOTE_FIRST_FOCUSED_EVIDENCE_PHASE_BOUND ", StringComparison.Ordinal);

    private static TaskCompletionSource<string> WatchPhaseBound(Scenario scenario, string timeoutLane, TaskCompletionSource timeoutRecorded)
    {
        var phaseLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Overrides.OnRemoteLaneProgressLineForTests = line =>
        {
            scenario.Progress.Enqueue(line);
            if (IsPhaseBoundLine(line)) phaseLine.TrySetResult(line);
            if (line.StartsWith($"REMOTE_FIRST_FOCUSED_EVIDENCE lane={timeoutLane} outcome=cancelled-after-grace ", StringComparison.Ordinal))
                timeoutRecorded.TrySetResult();
        };
        return phaseLine;
    }

    private static async Task<RemoteFirstFocusedEvidence.Outcome> RunDirectAsync(Scenario scenario,
        Func<IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck>, Task<IReadOnlyList<AcceptanceCheckResult>>> local,
        IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck>? checks = null, Action? releasePermit = null,
        Func<string, Action, Task>? releaseExecutor = null)
    {
        await using var owner = AcceptanceExecutionOwners.CreateFocusedVerification(scenario.Root, scenario.Goal, null,
            options: new(RunId: "phase-bound", ResultsPrefix: scenario.Prefix));
        return await RemoteFirstFocusedEvidence.RunAsync(scenario.Overrides, scenario.Clock, scenario.Root,
            checks ?? [FocusedCheck()], scenario.Goal, (IAcceptanceRunExecutionContext)owner, true, local, TestContext.Current.CancellationToken,
            releasePermit, releaseExecutorForTests: releaseExecutor);
    }

    private sealed class HeavyCheckHistory : IClassDurationHistory
    {
        public double? PredictSeconds(string key) => 600;
    }

    private static void AssertTimeout(AcceptanceCheckResult result, string outcome, long elapsedMilliseconds)
    {
        Assert.False(result.Passed);
        Assert.StartsWith("acceptance-check-timeout:", result.Name);
        Assert.Equal(AcceptanceShardCompletionPredicates.TimedOut, result.FailureClassification);
        Assert.True(result.CompletionDecision?.TimedOut);
        Assert.Contains(outcome, result.OutputTail);
        Assert.Contains("elapsed=", result.OutputTail);
        Assert.Contains("budget=1m", result.OutputTail);
        Assert.Equal(elapsedMilliseconds, result.DurationMilliseconds);
    }

    [Fact]
    public async Task NoIdleExecutor_RunsLocalAndRecordsNoSlot()
    {
        using var scenario = CreateScenario();
        using var claim = RemoteExecutorOccupancy.TryClaimExclusive(
            AcceptancePartitionVerdictCache.ResolveHostStateRoot(scenario.Root), "fixture-executor");
        Assert.NotNull(claim);
        var fake = scenario.CompletedExecutor();
        await scenario.DirectAsync([FocusedCheck()]);
        Assert.Empty(fake.Requests);
        Assert.Equal(1, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(RemoteLaneOutcomeCode.ShadowSkippedNoExecutor, row.Outcome);
        Assert.StartsWith("remote-first-fallback", row.Reason);
    }

    [Theory]
    [InlineData("foreign-key", false, false)]
    [InlineData("machine-local", true, false)]
    [InlineData("machine-local", false, true)]
    public async Task ResourceKeys_OnlyEligibleMachineLocalLaneIsSubmitted(string key, bool build, bool remote)
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        await scenario.DirectAsync([FocusedCheck(keys: [key], buildChange: build)]);
        Assert.Equal(remote ? 1 : 0, fake.Requests.Count);
        Assert.Equal(remote ? 0 : 1, scenario.LocalCalls);
        var row = Assert.Single(scenario.Health());
        Assert.Equal(remote ? RemoteLaneOutcomeCode.Accepted : RemoteLaneOutcomeCode.NotEligibleExclusiveResource, row.Outcome);
        if (!remote) Assert.StartsWith("remote-first-fallback", row.Reason);
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(true, 3, 1)]
    public async Task RemoteFailure_ContinuePolicy_TruncatesInOriginalOrder(bool keepGoing, int count, int local)
    {
        using var scenario = CreateScenario();
        scenario.Configure(slots: 3);
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) => Task.FromResult(request.Filter.Contains("BetaTests", StringComparison.Ordinal)
                ? new RemoteLaneSubmission(null, "fixture-unreachable")
                : scenario.Completion(request, red: request.Filter.Contains("AlphaTests", StringComparison.Ordinal)))
        };
        var result = await scenario.DirectAsync([FocusedCheck(), FocusedCheck("BetaTests"), FocusedCheck("GammaTests")], keepGoing);
        Assert.Equal(count, result.Results.Count);
        Assert.False(result.Results[0].Passed);
        Assert.Equal(local, scenario.LocalCalls);
        if (keepGoing) Assert.Equal(["reviewer focused evidence: AlphaTests", "reviewer focused evidence: BetaTests", "reviewer focused evidence: GammaTests"],
            result.Results.Select(check => check.Name));
    }

    [Fact]
    public async Task LocalFailure_ContinueFalse_OmitsLaterRemoteVerdicts()
    {
        using var scenario = CreateScenario();
        scenario.CompletedExecutor();
        var localCheck = new GoalAcceptanceVerifier.AcceptanceManifestCheck { Name = "local" };
        var result = await scenario.DirectAsync([localCheck, FocusedCheck()], local: checks =>
        {
            Assert.Same(localCheck, Assert.Single(checks));
            return Task.FromResult<IReadOnlyList<AcceptanceCheckResult>>([new("local", false, 1, "local-red")]);
        });
        Assert.Equal("local", Assert.Single(result.Results).Name);
        Assert.False(result.Results[0].Passed);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesWithoutStartingLocalRun()
    {
        using var scenario = CreateScenario();
        using var cancellation = new CancellationTokenSource();
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        { Submit = async (_, token) => { submitted.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return new(null); } };
        var pending = scenario.DirectAsync([FocusedCheck()], token: cancellation.Token);
        await Event(submitted.Task, "submission before caller cancellation");
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, scenario.LocalCalls);
        Assert.StartsWith("remote-first-fallback", Assert.Single(scenario.Health()).Reason);
    }

    [Fact]
    public async Task NonCandidates_RunLocalWithoutRemoteRequestsOrLedgerRows()
    {
        using var scenario = CreateScenario();
        var fake = scenario.CompletedExecutor();
        GoalAcceptanceVerifier.AcceptanceManifestCheck[] checks =
        [
            new() { Name = "unfiltered", Project = Project, IsFocusedEvidenceSelection = true },
            new() { Name = "other-project", Project = "tests/Core.Tests/Core.Tests.csproj", IsFocusedEvidenceSelection = true,
                Arguments = ["--filter", "FullyQualifiedName~AlphaTests"] },
            new() { Name = "not-focused", Project = Project, Arguments = ["--filter", "FullyQualifiedName~AlphaTests"] }
        ];
        var result = await scenario.DirectAsync(checks, keepGoing: true);
        Assert.Equal(3, result.Results.Count);
        Assert.Equal(3, scenario.LocalCalls);
        Assert.Empty(fake.Requests);
        Assert.Empty(scenario.Health());
    }
}
