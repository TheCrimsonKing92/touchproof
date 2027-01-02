using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private repositories, executor occupancy, build storage and event databases.
public sealed class MainVerificationRemoteShardTests
{
    private const string Green = "Example.GreenTests";
    private const string Red = "Example.RedTests";
    private const string Other = "Example.OtherTests";
    private const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string Executor = "shard-executor";
    private const string Goal = "landing-goal";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GreenShardRunsRemotelyWithoutAnyLocalLease(bool allSlotsBusy)
    {
        using var fixture = new Fixture();
        using var slots = fixture.HoldSlots(allSlotsBusy);
        fixture.Fake.Submit = (request, _) =>
        {
            Assert.All(SlotIndices, slot => Assert.Equal(!allSlotsBusy, fixture.IsSlotFree(slot)));
            Assert.Equal("MainVerification", Assert.Single(fixture.Markers()).Class);
            return fixture.SubmitResult(request, (Green, true), (Other, true));
        };

        var completed = fixture.Run([Green, Other]);

        Assert.Equal("passed", completed.Outcome);
        Assert.Equal(new[] { Green, Other }, Assert.Single(completed.Shards!).ExecutedClasses);
        Assert.Equal(new[] { Green, Other }, fixture.CoveredClasses);
        var request = Assert.Single(fixture.Fake.Requests);
        Assert.Equal("(FullyQualifiedName=Example.GreenTests|FullyQualifiedName=Example.OtherTests)&Category!=HostIntegration", request.Filter);
        Assert.Equal(fixture.Commit, request.VerifyingCommitSha);
        Assert.Equal(fixture.Commit, request.MainSha);
        Assert.Equal(Git(fixture.Root, "rev-parse", $"{fixture.Commit}^{{tree}}"), request.CandidateTreeSha);
        Assert.NotEqual(fixture.Commit, Git(fixture.Root, "rev-parse", "HEAD"));
        Assert.Equal(Project, request.Project);
        Assert.Empty(fixture.Verifier.PrimaryCalls);
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.Empty(fixture.VerificationLeaseHolds());
        Assert.Empty(fixture.Markers());
        Assert.All(SlotIndices, slot => Assert.Equal(!allSlotsBusy, fixture.IsSlotFree(slot)));
    }

    [Theory]
    [InlineData("no-idle", "no-idle-executor")]
    [InlineData("gate-demand", "yield-to-gate")]
    [InlineData("refused", "executor-busy")]
    [InlineData("abandoned", "lease-expired")]
    [InlineData("misbound", "BindingMismatchTree")]
    [InlineData("no-trx", "remote-trx-incomplete")]
    public async Task RemoteShardWithoutExecutionProofFallsBackOnce(string remote, string reason)
    {
        using var fixture = new Fixture();
        using var gate = fixture.GateCoordinator();
        using var demand = new RemoteExecutorSlotArbiter(fixture.Root, "waiting-gate", RemoteExecutorClaimClass.Gate, fixture.Clock);
        if (remote == "no-idle") Assert.Equal(Executor, gate.TryClaimIdleExecutor()?.Id);
        if (remote == "gate-demand") demand.WriteDemand([Executor]);

        var handle = new FakeRemoteLaneExecutor.Handle(fixture.Clock.GetUtcNow());
        var polls = 0;
        handle.OnPolled = () =>
        {
            Assert.Equal(1, ++polls);
            fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        };
        fixture.Fake.Submit = (request, _) => remote switch
        {
            "refused" => Task.FromResult(new RemoteLaneSubmission(null, "executor-busy")),
            "abandoned" => Task.FromResult(new RemoteLaneSubmission(handle)),
            "misbound" => fixture.SubmitResult(fixture.Result(request, (Green, true)) with { ObservedTreeSha = "wrong-tree" }),
            "no-trx" => fixture.SubmitResult(fixture.Result(request) with { TestResultPaths = [] }),
            _ => throw new InvalidOperationException("The gate must prevent submission.")
        };
        fixture.Verifier.Verify = owner =>
        {
            Assert.DoesNotContain(fixture.Markers(), marker => marker.Class == "MainVerification");
            if (remote == "abandoned")
            {
                Assert.True(handle.IsAbandoned);
                handle.Publish(fixture.Result(Assert.Single(fixture.Fake.Requests), (Green, false)));
            }
            return Verification(owner, (Green, true));
        };

        var completed = fixture.Run([Green]);

        Assert.Equal("passed", completed.Outcome);
        Assert.Equal(Green, Assert.Single(Assert.Single(completed.Shards!).ExecutedClasses!));
        Assert.Equal(Green, Assert.Single(fixture.CoveredClasses));
        Assert.Equal(Green, Assert.Single(Assert.Single(fixture.Verifier.PrimaryCalls)));
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.Empty(fixture.Holds);
        Assert.Empty(await fixture.Ledger.ReadEntriesAsync(Goal));
        Assert.Equal(remote is "no-idle" or "gate-demand" ? 0 : 1, fixture.Fake.Requests.Count);
        Assert.Equal(remote == "abandoned" ? 1 : 0, polls);
        Assert.Contains($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason={reason}", fixture.Diagnostics);
    }

    [Theory]
    [InlineData("executor-busy")]
    [InlineData("shard-execution-unproven")]
    public void RemoteShardFallbackRetriesWhenLocalSlotBecomesFree(string reason)
    {
        using var fixture = new Fixture();
        using var otherSlots = fixture.HoldSlots(holdAll: false, keepFree: 0);
        using var releasedSlot = fixture.HoldSlot(0);
        fixture.Fake.Submit = (request, _) => reason == "executor-busy"
            ? Task.FromResult(new RemoteLaneSubmission(null, reason))
            : fixture.SubmitResult(request, (Green, true));
        fixture.Verifier.Verify = owner => Verification(owner, (Green, true), (Other, true));
        var retries = 0;

        var completed = fixture.Run([Green, Other], waitForFallbackSlotRetry: token =>
        {
            Assert.False(token.IsCancellationRequested);
            Assert.Equal(1, ++retries);
            Assert.All(SlotIndices, slot => Assert.False(fixture.IsSlotFree(slot)));
            Assert.Empty(fixture.Verifier.PrimaryCalls);
            Assert.Empty(fixture.Markers());
            releasedSlot.Dispose();
            Assert.True(fixture.IsSlotFree(0));
        });

        Assert.Equal(1, retries);
        Assert.Single(fixture.Fake.Requests);
        Assert.Contains($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason={reason}", fixture.Diagnostics);
        Assert.Equal("passed", completed.Outcome);
        Assert.Equal(new[] { Green, Other }, Assert.Single(completed.Shards!).ExecutedClasses);
        Assert.Equal(new[] { Green, Other }, fixture.CoveredClasses);
        Assert.Equal(new[] { Green, Other }, Assert.Single(fixture.Verifier.PrimaryCalls).Order(StringComparer.Ordinal));
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.True(fixture.IsSlotFree(0));
    }

    [Theory]
    [InlineData("executor-busy")]
    [InlineData("shard-execution-unproven")]
    public void RemoteShardFallbackWithBusyLocalSlotsReportsSlotUnavailable(string reason)
    {
        using var fixture = new Fixture();
        using var slots = fixture.HoldSlots(holdAll: true);
        using var attempt = new CancellationTokenSource();
        fixture.Fake.Submit = (request, _) => reason == "executor-busy"
            ? Task.FromResult(new RemoteLaneSubmission(null, reason))
            : fixture.SubmitResult(request, (Green, true));

        var completed = fixture.Run([Green, Other], waitForFallbackSlotRetry: _ => attempt.Cancel(), token: attempt.Token);

        Assert.Single(fixture.Fake.Requests);
        Assert.Contains($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason={reason}", fixture.Diagnostics);
        Assert.Equal("incomplete", completed.Outcome);
        Assert.Equal("slot-unavailable", completed.Detail);
        Assert.True(completed.FromRunException);
        var shard = Assert.Single(completed.Shards!);
        Assert.Equal(("incomplete", "slot-unavailable"), (shard.Outcome, shard.Detail));
        Assert.Null(shard.ExecutedClasses);
        Assert.Empty(fixture.Verifier.PrimaryCalls);
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.Empty(fixture.CoveredClasses);
        Assert.Empty(fixture.Holds);
        Assert.Empty(fixture.Markers());
    }

    [Theory]
    [InlineData(Other, "shard-scope-exceeded")]
    [InlineData(Green, "shard-execution-unproven")]
    public void MismatchedRemoteClassesContributeNoIntervalCoverage(string executed, string reason)
    {
        using var fixture = new Fixture();
        fixture.Fake.Submit = (request, _) => fixture.SubmitResult(request, (executed, true));
        fixture.Verifier.Verify = _ => new(false, false, 1, AcceptanceSelectedExecutionSession.MainShardSelectionUnavailable);

        var completed = fixture.Run([Green, Red]);

        Assert.Single(fixture.Fake.Requests);
        Assert.Contains($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason={reason}", fixture.Diagnostics);
        Assert.Equal(new[] { Green, Red }, Assert.Single(fixture.Verifier.PrimaryCalls).Order(StringComparer.Ordinal));
        Assert.Equal("incomplete", completed.Outcome);
        Assert.Equal(AcceptanceSelectedExecutionSession.MainShardSelectionUnavailable, completed.Detail);
        Assert.Null(Assert.Single(completed.Shards!).ExecutedClasses);
        Assert.Empty(fixture.CoveredClasses);
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.Empty(fixture.Holds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedShardPublishesSameHoldAndMissWithConfirmationLease(bool remote)
    {
        using var fixture = new Fixture();
        await fixture.RecordLanding();
        using var slots = fixture.HoldSlots(holdAll: false, keepFree: 0);
        fixture.Fake.Submit = (request, _) =>
        {
            Assert.True(fixture.IsSlotFree(0));
            Assert.All(SlotIndices.Skip(1), slot => Assert.False(fixture.IsSlotFree(slot)));
            return fixture.SubmitResult(request, (Red, false));
        };
        fixture.Verifier.Verify = owner => Verification(owner, (Red, false));

        var completed = fixture.Run([Red], remote);

        Assert.Equal("failed", completed.Outcome);
        Assert.Equal(Red, Assert.Single(Assert.Single(completed.Shards!).ExecutedClasses!));
        Assert.Equal(new MainFullVerificationFailure(Red + ".Runs", fixture.Landing, Goal), Assert.Single(completed.Failures!));
        Assert.Equal(remote ? 1 : 0, fixture.Fake.Requests.Count);
        Assert.Equal(remote ? 0 : 1, fixture.Verifier.PrimaryCalls.Count);
        var confirmation = Assert.Single(fixture.Verifier.ConfirmationCalls);
        Assert.Equal(0, confirmation.Lease.Environment.BuildPermitIndex);
        Assert.Equal(remote ? "main-full-verification:confirmation-rerun" : $"main-full-verification:{fixture.Commit[..12]}",
            confirmation.Lease.Environment.HolderLabel);
        Assert.Contains(Red + ".Runs", confirmation.Filter, StringComparison.Ordinal);
        Assert.False(confirmation.Lease.IsExecutionLockHeld);
        Assert.True(fixture.IsSlotFree(0));
        if (remote)
            Assert.StartsWith("holder=main-full-verification:confirmation-rerun", Assert.Single(fixture.VerificationLeaseHolds()));
        Assert.Empty(fixture.CoveredClasses);

        Assert.Equal($"{MainFullVerificationCoordinator.HoldEvent} commit={fixture.Commit} test={Red}.Runs " +
            $"landing={fixture.Landing} landingGoal={Goal} revert=withheld reason=confirmed-by-rerun shardClasses={Red}",
            Assert.Single(fixture.Holds));
        var miss = Assert.Single(await fixture.Ledger.ReadEntriesAsync(Goal));
        Assert.Equal((Goal, Red + ".Runs", fixture.Landing, MainFullVerificationEscapedFailureRecorder.MissId(fixture.Commit)),
            (miss.GoalId, miss.TestIdentity, miss.LandingCommit, miss.MissId));
    }

    [Fact]
    public async Task RedShardWithBusyConfirmationSlotsReportsIncomplete()
    {
        using var fixture = new Fixture();
        await fixture.RecordLanding();
        using var slots = fixture.HoldSlots(holdAll: true);
        fixture.Fake.Submit = (request, _) => fixture.SubmitResult(request, (Red, false));

        var completed = fixture.Run([Red]);

        Assert.Single(fixture.Fake.Requests);
        Assert.Equal("incomplete", completed.Outcome);
        Assert.StartsWith($"confirmation-unavailable: {Red}.Runs (slot-wait-timeout", completed.Detail);
        Assert.Equal(Red, Assert.Single(Assert.Single(completed.Shards!).ExecutedClasses!));
        Assert.Empty(fixture.Verifier.PrimaryCalls);
        Assert.Empty(fixture.Verifier.ConfirmationCalls);
        Assert.Empty(fixture.CoveredClasses);
        Assert.Empty(fixture.Holds);
        Assert.Empty(await fixture.Ledger.ReadEntriesAsync(Goal));
    }

    [Fact]
    public void MainVerificationClaimRespectsGateAndHasDistinctOccupancy()
    {
        using var fixture = new Fixture();
        using var gate = fixture.GateCoordinator();
        Assert.Equal(Executor, gate.TryClaimIdleExecutor()?.Id);
        Assert.Null(fixture.Remote.TryClaim(fixture.Commit, CancellationToken.None, out var reason));
        Assert.Equal("no-idle-executor", reason);
        Assert.Equal(1, Assert.Single(RemoteExecutorOccupancyCensus.Take(fixture.Root, [(Executor, "enabled")])).Gate);
        gate.Release(Executor);

        using (var claim = Assert.IsType<MainVerificationRemoteShardRunner.Claim>(
            fixture.Remote.TryClaim(fixture.Commit, CancellationToken.None, out _)))
        {
            Assert.Equal("MainVerification", Assert.Single(fixture.Markers()).Class);
            var census = RemoteExecutorOccupancyCensus.Take(fixture.Root, [(Executor, "enabled")]);
            Assert.Equal(new RemoteExecutorOccupancyEntry(Executor, 0, 0, 0, 0, 0, "enabled") { MainVerification = 1 },
                Assert.Single(census));
            Assert.Contains("main-verification:1,", RemoteExecutorOccupancyCensus.Reason(census));
            Assert.Equal(0, Assert.Single(RemoteExecutorOccupancyCensus.TakeGateFreeSlots(fixture.Root, [(Executor, 1)])));
        }
        Assert.Empty(fixture.Markers());
        Assert.Equal(Executor, gate.TryClaimIdleExecutor()?.Id);
    }

    private static IEnumerable<int> SlotIndices => Enumerable.Range(0, DotnetBuildEnvironmentManager.StableSlotCount);

    private static string Git(string root, params string[] args)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private static string Commit(string root, string message)
    {
        Git(root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "--no-verify", "--no-gpg-sign", "-m", message);
        return Git(root, "rev-parse", "HEAD");
    }

    private static AcceptanceVerificationResult Verification(AcceptanceAttemptExecutionOwner owner, params (string Class, bool Passed)[] tests)
    {
        var attemptId = owner.Identity.AttemptId;
        var lanePlan = owner.ResultsPrefix + AcceptanceGateLanePlan.ArtifactSuffix;
        File.WriteAllText(lanePlan,
            new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attemptId, ["tests"], []).ToJson());
        var trx = WriteTrx(owner.ResultsPrefix + ".trx", tests);
        var check = Check(trx, tests);
        return new(check.Passed, false, check.ExitCode, null, Checks: [check], TestResultPaths: [trx])
        {
            AttemptId = attemptId, GateLanePlanPath = lanePlan, RequiredTestCheckNames = ["tests"]
        };
    }

    private static AcceptanceCheckResult Check(string trx, (string Class, bool Passed)[] tests)
    {
        var passed = tests.All(test => test.Passed);
        return new("tests", passed, passed ? 0 : 1, null, TestResultPaths: [trx], ExecutedTestCount: tests.Length,
            TestProjectPath: Project, FailingTestIdentities: tests.Where(test => !test.Passed).Select(test => test.Class + ".Runs").ToArray());
    }

    private static string WriteTrx(string path, (string Class, bool Passed)[] tests)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        new XElement("TestRun",
            new XElement("TestDefinitions", tests.Select((test, index) => new XElement("UnitTest",
                new XAttribute("id", index), new XElement("TestMethod", new XAttribute("className", test.Class),
                    new XAttribute("name", "Runs"))))),
            new XElement("Results", tests.Select((test, index) => new XElement("UnitTestResult",
                new XAttribute("testId", index), new XAttribute("testName", test.Class + ".Runs"),
                new XAttribute("outcome", test.Passed ? "Passed" : "Failed")))),
            new XElement("ResultSummary", new XElement("Counters",
                new XAttribute("total", tests.Length), new XAttribute("executed", tests.Length)))).Save(path);
        return path;
    }

    [Fact]
    public void LaterShardStaysOnPinnedExecutorWhenOtherHoldsFewerSlots()
    {
        using var fixture = new Fixture();
        RemoteLaneExecutorConfiguration configuration = new([new("exec-b", 60), new("exec-a", 60, Slots: 2)], ["tests"], null);
        using var gate = fixture.GateFor(new("exec-b", 60));
        Assert.Equal("exec-b", gate.TryClaimIdleExecutor()?.Id);
        using var extra = fixture.GateFor(new("exec-a", 60, Slots: 2));
        fixture.RunShards(configuration, [Green, Other], name =>
        {
            if (name != Other) return;
            gate.Release("exec-b");
            Assert.Equal("exec-a", extra.TryClaimIdleExecutor()?.Id);
        });

        Assert.Equal(new[] { ("exec-a", Green), ("exec-a", Other) }, fixture.RemoteAssignments());
        Assert.Empty(fixture.Verifier.PrimaryCalls);
    }

    [Fact]
    public void RefusedPinnedExecutorFallsToOtherExecutorThenHost()
    {
        using var fixture = new Fixture();
        fixture.RunFallbackSequence();

        Assert.Equal(new[] { ("exec-a", Green), ("exec-b", Other) }, fixture.RemoteAssignments());
        Assert.Equal(new[] { Red }, fixture.Verifier.PrimaryCalls.SelectMany(classes => classes));
        Assert.Contains($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason=no-idle-executor",
            fixture.Diagnostics);
    }

    [Fact]
    public void EveryClaimDecisionIsRecordedAsConductEvent()
    {
        using var fixture = new Fixture();
        fixture.RunFallbackSequence();

        var prefix = $"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={fixture.Commit} reason=";
        var reasons = fixture.Diagnostics.Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Select(line => line[prefix.Length..]).ToArray();
        Assert.All(reasons, reason => Assert.Equal("no-idle-executor", reason));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var decisions = File.ReadLines(fixture.EventPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, options)!)
            .Where(record => record.EventKind == "MAIN_VERIFICATION_REMOTE_CLAIM")
            .Select(record => record.Detail).ToArray();
        var commit = $"commit={fixture.Commit}";
        Assert.Equal(new[]
        {
            $"{commit} decision=claimed executor=exec-a pinned=true",
            $"{commit} decision=refused tier=pinned reason=no-idle-executor",
            $"{commit} decision=claimed executor=exec-b pinned=false",
            $"{commit} decision=refused tier=pinned reason=no-idle-executor",
            $"{commit} decision=refused tier=alternate reason=no-idle-executor",
            $"{commit} decision=host-fallback"
        }, decisions);
        Assert.Equal(reasons, decisions.Where(detail => detail.Contains("decision=refused", StringComparison.Ordinal))
            .Select(detail => detail.Split("reason=")[1]));
    }

    [Fact]
    public void InitiallyRefusedRunReusesHeldLeaseWhenLaterRemoteShardLacksProof()
    {
        using var fixture = new Fixture();
        using var otherSlots = fixture.HoldSlots(holdAll: false, keepFree: 0);
        using var gate = fixture.GateCoordinator();
        Assert.Equal(Executor, gate.TryClaimIdleExecutor()?.Id);
        RemoteLaneExecutorConfiguration configuration = new([new(Executor, 60)], ["tests"], null);
        fixture.Verifier.Verify = owner => Verification(owner, (Assert.Single(owner.MainShardClasses!), true));
        fixture.RunShards(configuration, [Green, Other], name =>
        {
            Assert.False(fixture.IsSlotFree(0));
            if (name != Other) return;
            gate.Release(Executor);
            fixture.Fake.Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(null, "executor-busy"));
        });

        Assert.Equal(new[] { (Executor, Other) }, fixture.RemoteAssignments());
        Assert.Equal(new[] { Green, Other }, fixture.Verifier.PrimaryCalls.SelectMany(classes => classes));
        Assert.True(fixture.IsSlotFree(0));
        Assert.Contains(File.ReadLines(fixture.EventPath), line =>
            line.Contains("decision=host-fallback reason=executor-busy", StringComparison.Ordinal));
    }

    private sealed class Fixture : IDisposable
    {
        internal string EventPath => _workspace.Workspace.ConductEventsLogPath;

        internal RemoteLaneCoordinator GateFor(RemoteLaneExecutorEntry entry) =>
            new(new RemoteLaneExecutorConfiguration([entry], ["tests"], null),
                new RemoteLaneCandidateIdentity(Guid.NewGuid().ToString("N"), Goal, Commit, "", Commit, ""),
                Root, attemptPrefix: null, Fake, Clock, TimeSpan.FromSeconds(1), onOutcome: null);

        internal IEnumerable<(string ExecutorId, string Class)> RemoteAssignments() =>
            Fake.Requests.Select(request => (request.ExecutorId, new[] { Green, Other, Red }
                .Single(name => request.Filter.Contains(name, StringComparison.Ordinal))));

        internal void RunFallbackSequence()
        {
            RemoteLaneExecutorConfiguration configuration = new([new("exec-a", 60), new("exec-b", 60)], ["tests"], null);
            using var gate = GateFor(new("exec-a", 60));
            using var alternate = GateFor(new("exec-b", 60));
            Verifier.Verify = owner => Verification(owner, (Red, true));
            RunShards(configuration, [Green, Other, Red], name =>
            {
                if (name == Other) Assert.Equal("exec-a", gate.TryClaimIdleExecutor()?.Id);
                if (name == Red) Assert.Equal("exec-b", alternate.TryClaimIdleExecutor()?.Id);
            });
        }

        internal void RunShards(RemoteLaneExecutorConfiguration configuration, string[] classes, Action<string> beforeShard)
        {
            var workspace = _workspace.Workspace;
            var remote = new MainVerificationRemoteShardRunner(workspace, configuration, _ => Fake, Clock, TimeSpan.FromMilliseconds(1));
            Fake.Submit = (request, _) => SubmitResult(request,
                (classes.Single(name => request.Filter.Contains(name, StringComparison.Ordinal)), true));
            var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
                "main", executionDirectory: Root, buildStorageRoot: _storage);
            var runner = new MainFullVerificationRunner(workspace, Verifier, acceptance, _landings, Ledger, Diagnostics.Enqueue,
                remoteShards: () => remote, conductEvents: new ConductEventLogWriter(EventPath));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var plan = classes.Select(name => new MainVerificationShard([name], 1)).ToArray();
            var run = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(Commit, timeout.Token, plan));
            using var lease = run.Lease;
            foreach (var (name, execute) in classes.Zip(run.ShardExecutions!))
            {
                beforeShard(name);
                var result = execute(_base, timeout.Token);
                Assert.Equal("passed", result.Outcome);
            }
        }

        private readonly ConductorStartSupport.Fixture _workspace = new();
        private readonly IsolatedBuildSlotGridScope _grid;
        private readonly DotnetBuildStorageRoot _storage;
        private readonly MainFullVerificationStore _store;
        private readonly SqliteRunEventStore _events;
        private readonly SelectedExecutionBackstopStore _landings;
        private readonly string _base;
        private readonly ConcurrentQueue<string> _progress = new();
        private readonly RemoteLaneExecutorConfiguration _configuration = new([new(Executor, 60)], ["tests"], null);

        internal string Root => _workspace.Workspace.ExecutionDirectory;
        internal string Commit { get; }
        internal string Landing { get; }
        internal FakeRemoteLaneExecutor Fake { get; } = new();
        internal ManualRemoteLaneClock Clock { get; } = new();
        internal MainVerificationRemoteShardRunner Remote { get; }
        internal RecordingVerifier Verifier { get; }
        internal EscapedFailureLedger Ledger { get; }
        internal ConcurrentQueue<string> Diagnostics { get; } = new();
        internal IEnumerable<string> Holds => _progress.Where(line => line.StartsWith(MainFullVerificationCoordinator.HoldEvent + " ", StringComparison.Ordinal));
        internal IReadOnlyList<string> CoveredClasses => Assert.IsType<MainVerificationRollingAdmission.Interval>(
            new MainVerificationRollingAdmission(_events).ReadInterval()).CoveredClasses;

        internal Fixture()
        {
            var workspace = _workspace.Workspace;
            _storage = new(Path.Combine(Root, "build-slots"));
            _grid = new(_storage);
            Git(Root, "init", "-b", "main");
            var projectDirectory = Directory.CreateDirectory(Path.Combine(Root, Path.GetDirectoryName(Project)!)).FullName;
            File.WriteAllText(Path.Combine(Root, Project), """<Project Sdk="Microsoft.NET.Sdk" />""");
            foreach (var name in new[] { "GreenTests", "RedTests", "OtherTests" })
                File.WriteAllText(Path.Combine(projectDirectory, name + ".cs"),
                    $"namespace Example; public sealed class {name} {{ [Xunit.Fact] public void Runs() => Xunit.Assert.True(ShardDependency.IsReady); }}");
            var dependency = Path.Combine(projectDirectory, "ShardDependency.cs");
            File.WriteAllText(dependency, "namespace Example; internal static class ShardDependency { public static bool IsReady => true; }");
            Directory.CreateDirectory(Path.Combine(Root, "config"));
            File.WriteAllText(Path.Combine(Root, "config", "acceptance-manifest.json"), $$"""
                { "checks": [{ "name": "tests", "type": "dotnet-test", "runner": "mtp", "project": "{{Project}}" }] }
                """);
            Git(Root, "add", "--", "config", "tests");
            _base = MainVerificationRemoteShardTests.Commit(Root, "verified base");
            File.WriteAllText(dependency, "namespace Example; internal static class ShardDependency { public static bool IsReady => false; }");
            Git(Root, "add", "--", Path.GetRelativePath(Root, dependency));
            Landing = MainVerificationRemoteShardTests.Commit(Root, "land failing dependency");
            Commit = MainVerificationRemoteShardTests.Commit(Root, "pinned main");
            MainVerificationRemoteShardTests.Commit(Root, "newer main");
            _events = new(workspace.RunEventStorePath);
            _store = new(workspace.RunEventStorePath);
            _store.Write("completed", new(_base, Now.AddHours(-1), 1, CompletedAt: Now.AddHours(-1), Result: new("passed")), Now.AddHours(-1));
            _landings = new(_events);
            Ledger = new(_events);
            Remote = new(workspace, _configuration, _ => Fake, Clock, TimeSpan.FromMilliseconds(1));
            Verifier = new(workspace.OrchestratorDirectory);
        }

        internal MainFullVerificationResult Run(string[] classes, bool useRemote = true,
            Action<CancellationToken>? waitForFallbackSlotRetry = null, CancellationToken token = default)
        {
            var workspace = _workspace.Workspace;
            var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
                "main", executionDirectory: Root, buildStorageRoot: _storage);
            var runner = new MainFullVerificationRunner(workspace, Verifier, acceptance, _landings, Ledger, Diagnostics.Enqueue,
                remoteShards: () => useRemote ? Remote : null, confirmationStorageRoot: _storage,
                confirmationSleep: _ => Clock.Advance(BuildPermitWaitQueue.ConfirmationWaitLimit),
                waitForFallbackSlotRetry: waitForFallbackSlotRetry);
            MainVerificationShard[] plan = [new(classes, 1)];
            var launches = new List<(string Path, Guid Id)>();
            var owner = new SpawnProcessIdentity(4242, Now, Path.Combine(Root, "dotnet.exe"));
            var attempts = new MainFullVerificationAttemptCoordinator(workspace, () => Now,
                (path, id) =>
                {
                    Assert.DoesNotContain(Markers(), marker => marker.Class == "MainVerification");
                    launches.Add((path, id));
                    return owner.ProcessId;
                }, _ => throw new InvalidOperationException("The fixture publishes the owned result before polling."));
            using var coordinator = MainFullVerificationCoordinator.CreateForOwnedAttempts(_store,
                CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), 1, () => Commit,
                runner, () => Now, _progress.Enqueue, attempts, _events, _ => plan);

            Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
            var (path, id) = Assert.Single(launches);
            var claimed = Assert.IsType<MainFullVerificationAttempt>(
                MainFullVerificationAttemptCoordinator.Claim(path, id, owner, () => Now));
            Assert.Equal(Commit, claimed.Commit);
            Assert.Equal(classes, Assert.Single(claimed.ShardPlan!).Classes);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var run = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(claimed.Commit, timeout.Token, claimed.ShardPlan));
            var result = MainFullVerificationAttemptCoordinator.ExecuteOwnedRun(path, claimed, run, _store, timeout.Token,
                () => throw new InvalidOperationException("Expected exactly one shard."));
            Assert.True(MainFullVerificationAttemptCoordinator.Publish(path, claimed, result, Now));
            coordinator.Poll();
            return Assert.IsType<MainFullVerificationResult>(_store.Read(Assert.IsType<MainFullVerificationRecord>(_store.Latest("admitted")), "completed")?.Result);
        }

        internal Task RecordLanding() =>
            _landings.AppendLandingAsync(_base, new(1, Goal, Landing, true) { SkippedClasses = [Red] }, Now);

        internal RemoteLaneCoordinator GateCoordinator() =>
            new(_configuration, new RemoteLaneCandidateIdentity("gate", Goal, Commit, "", Commit, ""),
                Root, attemptPrefix: null, Fake, Clock, TimeSpan.FromSeconds(1), onOutcome: null);

        internal IReadOnlyList<(string Attempt, string? Class)> Markers() => RemoteExecutorOccupancy.LiveMarkers(Root, Executor);

        internal RemoteLaneResult Result(RemoteLaneRequest request, params (string Class, bool Passed)[] tests)
        {
            var trx = WriteTrx(Path.Combine(_workspace.Workspace.OrchestratorDirectory, Guid.NewGuid() + ".trx"), tests);
            return new(request.ExecutorId, request.Lane, request.FilterHash, request.VerifyingCommitSha, request.CandidateTreeSha,
                request.MainSha, request.ManifestIdentity, tests.All(test => test.Passed) ? 0 : 1, [trx], TestSettings: request.TestSettings);
        }

        internal Task<RemoteLaneSubmission> SubmitResult(RemoteLaneRequest request, params (string Class, bool Passed)[] tests) =>
            SubmitResult(Result(request, tests));

        internal Task<RemoteLaneSubmission> SubmitResult(RemoteLaneResult result)
        {
            var handle = new FakeRemoteLaneExecutor.Handle(Clock.GetUtcNow());
            handle.Publish(result);
            return Task.FromResult(new RemoteLaneSubmission(handle));
        }

        internal IDisposable HoldSlots(bool holdAll, int? keepFree = null) =>
            new HeldSlots(SlotIndices.Where(slot => holdAll || keepFree is { } except && slot != except)
                .Select(HoldSlot).ToArray());

        internal DotnetBuildEnvironmentLease HoldSlot(int slot) => DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
            DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: _storage), timeout: TimeSpan.Zero);

        internal bool IsSlotFree(int slot) => DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(slot, _storage);

        internal IEnumerable<string> VerificationLeaseHolds()
        {
            if (!Directory.Exists(_storage.RootPath)) yield break;
            foreach (var journal in Directory.EnumerateFiles(_storage.RootPath, BuildSlotHoldRecord.JournalFileName, SearchOption.AllDirectories))
            {
                foreach (var line in File.ReadLines(journal))
                {
                    using var entry = JsonDocument.Parse(line);
                    if (entry.RootElement.GetProperty("reason").GetString() is { } reason &&
                        reason.StartsWith("holder=main-full-verification:", StringComparison.Ordinal))
                        yield return reason;
                }
            }
        }

        public void Dispose()
        {
            _grid.Dispose();
            _workspace.Dispose();
        }
    }

    private sealed class HeldSlots(DotnetBuildEnvironmentLease[] slots) : IDisposable
    {
        public void Dispose()
        {
            foreach (var slot in slots) slot.Dispose();
        }
    }

    private sealed class RecordingVerifier(string artifacts) : IGoalAcceptanceVerifier
    {
        internal List<IReadOnlySet<string>> PrimaryCalls { get; } = [];
        internal List<(string Filter, DotnetBuildEnvironmentLease Lease)> ConfirmationCalls { get; } = [];
        internal Func<AcceptanceAttemptExecutionOwner, AcceptanceVerificationResult> Verify { get; set; } =
            _ => throw new InvalidOperationException("Unexpected local primary verification.");

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            Assert.True(Assert.IsType<DotnetBuildEnvironmentLease>(stableSlotLease).IsExecutionLockHeld);
            var owner = Assert.IsType<AcceptanceAttemptExecutionOwner>(executionOwner);
            PrimaryCalls.Add(Assert.IsAssignableFrom<IReadOnlySet<string>>(owner.MainShardClasses));
            return Task.FromResult(Verify(owner));
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            var lease = Assert.IsType<DotnetBuildEnvironmentLease>(stableSlotLease);
            Assert.True(lease.IsExecutionLockHeld);
            Assert.True(lease.RetainExecutionLockDuringVerification);
            ConfirmationCalls.Add((request, lease));
            (string Class, bool Passed)[] tests = [(Red, false)];
            var trx = WriteTrx(Path.Combine(artifacts, "confirmation.trx"), tests);
            return Task.FromResult(new FocusedEvidenceRunResult(request, true, false, "focused", [Check(trx, tests)]));
        }
    }
}
