using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

public sealed class LocalAdmissionOrderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-admission-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void KeyedShortCheck_IsFirstInLocalAdmissionOrder()
    {
        var checks = Enumerable.Range(0, 5).Select(index => Lane("Long" + index, 1000 + index * 25))
            .Append(Lane("Short", 37, ["host:unserved"])).ToArray();

        var order = LocalAdmissionOrder.Order(checks, []).Select(shard => shard.Index).ToArray();

        Assert.Equal([5, 4, 3, 2, 1, 0], order);
        Assert.Equal(5, RemoteLaneEarlyOffer.Order(checks).Last().Index);
    }

    [Fact]
    public void NoRemoteConfigured_OrderEqualsLongestFirst()
    {
        Check[] checks = [Lane("Keyed", 1, ["host:unserved"]), Lane("Build", 800, buildChange: true),
            Lane("Plain", 900), Lane("Tie", 800)];
        Seed(checks[0], 1000, 1100, 1200);
        using var scope = AcceptanceLaneDurationStore.PushRecordingScope(_root);
        Assert.Equal(1100d, AcceptanceLaneDurationStore.ResolveSortSeconds(checks[0]));
        Assert.All(checks, check => Assert.False(LocalAdmissionOrder.IsLocalBound(check, null)));

        var order = LocalAdmissionOrder.Order(checks, null).Select(shard => shard.Index).ToArray();

        Assert.Equal([0, 2, 1, 3], order);
        Assert.Equal(RemoteLaneEarlyOffer.Order(checks).Select(shard => shard.Index), order);
    }

    [Fact]
    public void FullGateLanes_OrderByPackerWallOverNameSamples()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Tests.Big", null), new("Tests.Small", null)];
        var medians = new Dictionary<string, double> { ["Tests.Big"] = 1000, ["Tests.Small"] = 100 };
        var modelInputs = medians.ToDictionary(item => item.Key,
            item => new AcceptanceLaneWallModel.Input(item.Value, SlotHeldSeconds: item.Value / 2, SlotCount: 4));
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 2 };
        var expansion = AcceptanceBalancedLaneExpander.Expand([], classes, medians, settings, modelInputs);
        var broadCheck = new Check
        {
            Name = "infrastructure tests",
            Type = "dotnet-test",
            Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"
        };
        var checks = expansion.Lanes.Where(lane => lane.Name != settings.ResidualLaneName).Reverse()
            .Select(lane => GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broadCheck, lane)).ToArray();
        Assert.Equal([100d, 1000d], checks.Select(check => check.EstimatedSerialSeconds));
        Assert.All(checks, check => Assert.Null(check.SelectedCosts));
        Seed(Lane("Balanced 1", 0), 5, 6, 7);
        Seed(Lane("Balanced 2", 0), 500, 600, 700);

        using var scope = AcceptanceLaneDurationStore.PushRecordingScope(_root);
        Assert.Equal((600d, 3), AcceptanceLaneDurationStore.ResolveLocalEstimate(checks[0]));
        Assert.Equal((6d, 3), AcceptanceLaneDurationStore.ResolveLocalEstimate(checks[1]));
        Assert.Equal([1, 0], LocalAdmissionOrder.Order(checks, null).Select(shard => shard.Index));
        Assert.Equal([1, 0], RemoteLaneEarlyOffer.Order(checks).Select(shard => shard.Index));
    }

    [Fact]
    public void LocalBoundGroup_UsesObservedMedianThenSeedAndIndex()
    {
        Check[] checks = [Lane("Observed", 2000, ["host:a"]), Lane("Seed", 700, ["host:b"]),
            Lane("Tie", 700, ["host:c"]), Lane("Pool", 3000)];
        Seed(checks[0], 20, 30, 1000);
        using var scope = AcceptanceLaneDurationStore.PushRecordingScope(_root);
        Assert.Equal(30d, AcceptanceLaneDurationStore.ResolveSortSeconds(checks[0]));
        Assert.Equal(700d, AcceptanceLaneDurationStore.ResolveSortSeconds(checks[1]));

        Assert.Equal([1, 2, 0, 3], LocalAdmissionOrder.Order(checks, []).Select(shard => shard.Index));
    }

    [Fact]
    public void RemoteOfferOrder_RemainsLongestFirstForEligibleChecks()
    {
        Check[] checks = [Lane("Short", 37, ["host:unserved"]), Lane("Pool", 1100),
            Lane("MachineLocal", 1000, ["machine"]), Lane("Serialized", 900, ["serialized"])];
        var configuration = new RemoteLaneExecutorConfiguration([new("fixture", 60)], checks.Select(check => check.Name).ToArray(), null)
        {
            MachineLocalResourceKeys = ["machine"], ExecutorSerializedResourceKeys = ["serialized"]
        };
        using var coordinator = Coordinator(configuration);
        var eligible = checks.Where(coordinator.IsEligible).ToArray();
        Assert.Equal(checks.Skip(1), eligible);
        Assert.Equal([1, 2, 3, 0], RemoteLaneEarlyOffer.Order(checks).Select(shard => shard.Index));
        Assert.Equal(eligible, RemoteLaneEarlyOffer.Order(eligible).Select(shard => shard.Check));
        Assert.Equal(eligible, LocalAdmissionOrder.Order(checks, coordinator.RemoteEligibleResourceKeys)
            .Select(shard => shard.Check).Where(check => eligible.Contains(check)));
    }

    [Fact]
    public void IsLocalBound_RecordsNoOutcome()
    {
        var check = Lane("Short", 37, ["host:unserved"]);
        var outcomes = new List<RemoteLaneOutcomeCode>();
        var configuration = new RemoteLaneExecutorConfiguration([new("fixture", 60)], [check.Name], null);
        using var coordinator = Coordinator(configuration, (_, code) => outcomes.Add(code));
        var ledger = RemoteExecutorHealthLedger.ResolveStorePath(_root);
        Assert.False(File.Exists(ledger));

        for (var index = 0; index < 3; index++)
            Assert.True(LocalAdmissionOrder.IsLocalBound(check, coordinator.RemoteEligibleResourceKeys));
        _ = LocalAdmissionOrder.Order([check], coordinator.RemoteEligibleResourceKeys).ToArray();

        Assert.Empty(outcomes);
        Assert.False(File.Exists(ledger));
        Assert.False(coordinator.IsEligible(check));
        Assert.Equal([RemoteLaneOutcomeCode.NotEligibleExclusiveResource], outcomes);
        Assert.True(File.Exists(ledger));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    public void IsLocalBound_UsesConfigurationKeysOrBuildChange(
        bool remoteConfigured, bool excludedKey, bool buildChange, bool expected)
    {
        var check = Lane("Check", 1, excludedKey ? ["unserved"] : [], buildChange);
        Assert.Equal(expected, LocalAdmissionOrder.IsLocalBound(check, remoteConfigured ? [] : null));
        Assert.False(LocalAdmissionOrder.IsLocalBound(Lane("Served", 1, ["machine", "serialized"]), ["machine", "serialized"]));
    }

    [Theory]
    [InlineData("X,PoolMiddle,PoolShort", new[] { 2, 0, 4, 1, 3, 5 })]
    [InlineData("PoolMiddle,PoolShort", new[] { 0, 4, 2, 3, 1, 5 })]
    [InlineData("LocalLong,X,PoolShort", new[] { 0, 4, 2, 1, 3, 5 })]
    public void PriorFailure_PromotesOnlyFirstMatchWithinItsGroup(string lanes, int[] expected)
    {
        Check[] checks = [Lane("LocalLong", 900, ["host:a"]), Lane("PoolLong", 1000),
            Lane("X", 50, ["host:x"]), Lane("PoolMiddle", 800), Lane("LocalMiddle", 700, ["host:b"]),
            Lane("PoolShort", 100)];
        var prior = lanes.Split(',').Select(name => "infrastructure tests: " + name).ToArray();

        var order = LocalAdmissionOrder.Order(checks, [], prior).Select(shard => shard.Index).ToArray();

        Assert.Equal(expected, order);
        Assert.Equal(Enumerable.Range(0, checks.Length), order.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoSelectedPriorFailure_PreservesBaselineOrder(bool remoteConfigured)
    {
        Check[] checks = [Lane("Local", 50, ["host:a"]), Lane("Pool", 900), Lane("Tie", 900)];
        IReadOnlyList<string>? keys = remoteConfigured ? [] : null;
        var expected = remoteConfigured ? new[] { 0, 1, 2 } : new[] { 1, 2, 0 };

        Assert.Equal(expected, LocalAdmissionOrder.Order(checks, keys).Select(shard => shard.Index));
        foreach (var prior in new IReadOnlyCollection<string>?[] { null, [], ["unselected"], ["infrastructure tests: local"] })
            Assert.Equal(expected, LocalAdmissionOrder.Order(checks, keys, prior).Select(shard => shard.Index));
    }

    [Fact]
    public void Resolve_UsesLatestFailedGateAndItsStoredIdentities()
    {
        var start = DateTimeOffset.UnixEpoch;
        var current = Path.Combine(_root, "goal", "current");
        // Deliberately reverse the two failed attempt names relative to their persisted times.
        WriteAttempt(Path.Combine(_root, "goal", "z-older"), start, [FailedLane("older", "Older.Test")]);
        WriteAttempt(Path.Combine(_root, "goal", "a-latest"), start.AddMinutes(1),
            [FailedLane("L1", "L1.Test"), FailedLane("L1", "L1.OtherTest"), FailedLane("L2", "L2.Test"),
                FailedLane("no identities"), FailedLane("blank identity", " "),
                new("passed check", true, 0, null, FailingTestIdentities: ["Unexpected.Test"])], metadataKind: null);
        WriteAttempt(Path.Combine(_root, "goal", "passed"), start.AddMinutes(2), [], passed: true);
        WriteAttempt(Path.Combine(_root, "goal", "focused-metadata"), start.AddMinutes(3),
            [FailedLane("focused metadata", "Focused.Test")], metadataKind: "pre-review-evidence");
        WriteAttempt(Path.Combine(_root, "goal", "focused-result"), start.AddMinutes(4),
            [FailedLane("focused result", "Focused.Test")], dispatchKind: "pre-review-evidence");
        WriteAttempt(Path.Combine(_root, "goal", "fault"), start.AddMinutes(5),
            [FailedLane("fault", "Unexpected.Test")], resultKind: "fault");
        WriteAttempt(current, start.AddMinutes(6), [FailedLane("current", "Current.Test")]);
        WriteAttempt(Path.Combine(_root, "other-goal", "other"), start.AddMinutes(7), [FailedLane("other", "Other.Test")]);

        Assert.Equal(["L1", "L2"], PriorFailureLaneResolver.Resolve(current).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Resolve_LatestFailureWithoutIdentities_DoesNotUseOlderFailure()
    {
        var start = DateTimeOffset.UnixEpoch;
        WriteAttempt(Path.Combine(_root, "older"), start, [FailedLane("older", "Older.Test")]);
        WriteAttempt(Path.Combine(_root, "latest"), start.AddMinutes(1), [FailedLane("latest")]);

        Assert.Empty(PriorFailureLaneResolver.Resolve(Path.Combine(_root, "current")));
    }

    [Fact]
    public void Resolve_NoFailedGate_ReturnsEmpty()
    {
        WriteAttempt(Path.Combine(_root, "passed"), DateTimeOffset.UnixEpoch, [], passed: true);
        File.WriteAllText(Path.Combine(_root, "corrupt.attempt.json"), "{");

        Assert.Empty(PriorFailureLaneResolver.Resolve(null));
        Assert.Empty(PriorFailureLaneResolver.Resolve(Path.Combine(_root, "missing", "current")));
        Assert.Empty(PriorFailureLaneResolver.Resolve(Path.Combine(_root, "current")));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"engine\":{}}", false)]
    [InlineData("{\"engine\":{\"priorFailureLaneFirstEnabled\":false}}", false)]
    [InlineData("{\"engine\":{\"priorFailureLaneFirstEnabled\":true}}", true)]
    public void PriorFailureSetting_ParsesAndControlsHistoryInput(string manifest, bool enabled)
    {
        var settings = AcceptanceGateEngineSettings.Parse(manifest);
        Assert.Equal(enabled, settings.PriorFailureLaneFirstEnabled);
        WriteAttempt(Path.Combine(_root, "prior"), DateTimeOffset.UnixEpoch, [FailedLane("lane", "Lane.Test")]);

        var lanes = PriorFailureLaneResolver.ForAdmission(settings, Path.Combine(_root, "current"));

        if (enabled)
        {
            Assert.NotNull(lanes);
            Assert.Equal(["lane"], lanes);
        }
        else
            Assert.Null(lanes);
    }

    private static AcceptanceCheckResult FailedLane(string lane, params string[] failingIdentities) =>
        new(lane, false, 1, null, FailingTestIdentities: failingIdentities);

    private static void WriteAttempt(string prefix, DateTimeOffset startedAt, AcceptanceCheckResult[] checks,
        bool passed = false, string? metadataKind = AcceptanceAttemptResultRecord.GateDispatchKind,
        string dispatchKind = AcceptanceAttemptResultRecord.GateDispatchKind, string resultKind = "accepted")
    {
        var result = AcceptanceAttemptResultRecord.ForVerification(new(passed, false, passed ? 0 : 1, null, Checks: checks), null, null);
        AcceptanceAttemptResultRecord.Write(prefix + ".result.json", result with
        {
            Kind = resultKind, DispatchKind = dispatchKind, Acceptance = result.Acceptance! with { UnmetCriteria = checks }
        });
        object metadata = metadataKind is null ? new { startedAt } : new { startedAt, kind = metadataKind };
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(metadata));
    }

    private RemoteLaneCoordinator Coordinator(RemoteLaneExecutorConfiguration configuration,
        Action<string, RemoteLaneOutcomeCode>? outcome = null) => new(configuration,
        new RemoteLaneCandidateIdentity("attempt", "goal", "commit", "tree", "main", "manifest"),
        _root, null, new FakeRemoteLaneExecutor(), TimeProvider.System, TimeSpan.FromSeconds(1), outcome);

    private void Seed(Check check, params double[] seconds)
    {
        using var scope = AcceptanceLaneDurationStore.PushRecordingScope(_root);
        foreach (var value in seconds)
            AcceptanceLaneDurationStore.Record(check, new AcceptanceCheckResult(check.Name, true, 0, null), TimeSpan.FromSeconds(value));
        AcceptanceLaneDurationStore.Flush();
    }

    private static Check Lane(string name, double seconds, string[]? keys = null, bool buildChange = false) => new()
    {
        Name = "infrastructure tests: " + name, Type = "dotnet-test",
        Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
        Arguments = ["--filter", "FullyQualifiedName~" + name + "Tests"],
        EstimatedSerialSeconds = seconds, ExclusiveResourceKeys = keys ?? [], RequiresBuildSystemChange = buildChange
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Xunit.Collection(TestCollections.GoalAcceptanceLaneScheduling)]
    [Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
    public sealed class GoalAcceptanceVerifierLocalAdmissionOrderGateTests
    {
        private static string LaneName(int index) => $"infrastructure tests: Lane {index}";

        [Fact]
        public async Task PassingGate_SettingChangesFirstWaveButPreservesPassObligations()
        {
            var scenario = new PassingGateScenario();
            scenario.TestOverrides.ResolveShardCoreBudgetForTests = () => 2;
            var (off, offStarts) = await scenario.RunPassingGateAsync(false);
            var (on, onStarts) = await scenario.RunPassingGateAsync(true);

            Assert.True(off.Passed, off.OutputTail);
            Assert.True(on.Passed, on.OutputTail);
            Assert.Equal([LaneName(0), LaneName(1)], offStarts.Take(2).Order(StringComparer.Ordinal));
            Assert.Equal([LaneName(0), LaneName(2)], onStarts.Take(2).Order(StringComparer.Ordinal));
            string[] expected = [LaneName(0), LaneName(1), LaneName(2)];
            Assert.Equal(expected, offStarts.Order(StringComparer.Ordinal));
            Assert.Equal(expected, onStarts.Order(StringComparer.Ordinal));
            Assert.NotNull(off.Checks);
            Assert.NotNull(on.Checks);
            foreach (var lane in expected)
                Assert.True(Assert.Single(off.Checks, check => check.Name == lane).Passed);
            Assert.Equal(off.Checks.Select(check => (check.Name, check.Passed)), on.Checks.Select(check => (check.Name, check.Passed)));
            Assert.NotEmpty(off.RequiredTestCheckNames);
            Assert.Equal(off.RequiredTestCheckNames.Order(StringComparer.Ordinal), on.RequiredTestCheckNames.Order(StringComparer.Ordinal));
            Assert.Equal(off.RequiredCrosswalkChecks, on.RequiredCrosswalkChecks);
        }

        [Xunit.Collection(TestCollections.GoalAcceptanceLaneScheduling)]
        private sealed class PassingGateScenario : GoalAcceptanceVerifierDotnetBuildSlotTests
        {
            private const string Project = "Mcg.AgentOrchestrator.Infrastructure.Tests";

            public async Task<(AcceptanceVerificationResult Result, string[] Starts)> RunPassingGateAsync(bool enabled)
            {
                var root = CreateShardWorkspace(enabled);
                try
                {
                    var history = Path.Combine(root, ".orchestrator", "acceptance-gate-attempts", "test-goal");
                    var prefix = Path.Combine(history, "current");
                    WriteAttempt(Path.Combine(history, "prior"), DateTimeOffset.UnixEpoch, [FailedLane(LaneName(2), "Lane2Tests.Executes")]);
                    using var lease = DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(TimeSpan.FromSeconds(30));
                    var slot = StableSlotIndex(lease.Environment.ArtifactsPath);
                    await using var owner = new AcceptanceAttemptExecutionOwner(
                        new AcceptanceAttemptIdentity("current", "test-goal", root, "tree", "main", "commit", prefix, slot, Environment.ProcessId, null),
                        AcceptanceGateEngineSettings.Load(root));
                    var starts = new ConcurrentQueue<string>();
                    var firstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var started = 0;
                    var verifier = new GoalAcceptanceVerifier(TestOverrides, RunCommandAsync);
                    var result = await verifier.RunOwnedAsync(root, null, null, slot, lease, owner);
                    return (result, starts.ToArray());

                    async Task<GoalAcceptanceVerifier.CommandResult> RunCommandAsync(string[] args, string directory, CancellationToken token)
                    {
                        if (IsMtpExecutableCall(args, Project))
                        {
                            var index = Enumerable.Range(0, 3).Single(index => args.Any(argument =>
                                argument.Contains(TestClass(index), StringComparison.Ordinal)));
                            starts.Enqueue(LaneName(index));
                            if (Interlocked.Increment(ref started) == 2)
                                firstWaveStarted.SetResult();
                            // Hold both initial executions until the second local admission is observable.
                            try { await firstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), token); }
                            catch (TimeoutException ex) { throw new TimeoutException("The second local lane did not start.", ex); }
                            WriteMtpTrx(args, 1, [TestClass(index) + ".Executes"]);
                            return new(0, "Passed: 1");
                        }

                        if (args.Length > 1 && args[0] == "dotnet" && args[1] == "build")
                        {
                            var output = Path.Combine(GetArtifactsPath(args), "bin", Project, "debug");
                            Directory.CreateDirectory(output);
                            File.WriteAllText(Path.Combine(output, Project + ".dll"), "deterministic fixture");
                            File.WriteAllText(Path.Combine(output, Project + ".exe"), "deterministic fixture");
                        }
                        return new(0, "Build succeeded.");
                    }
                }
                finally
                {
                    DeleteDirectoryWithRetry(root);
                }
            }

            private static string TestClass(int index) => $"Lane{index}Tests";

            private static string CreateShardWorkspace(bool enabled)
            {
                var lanes = new[] { 900, 800, 50 }.Select((estimate, index) => new
                {
                    name = $"Lane {index}", filter = "FullyQualifiedName~" + TestClass(index), estimatedSerialSeconds = estimate
                });
                var root = CreateManifestWorkspace($$"""
                    {
                      "version": 1,
                      "engine": {
                        "maxConcurrentShards": 2,
                        "priorFailureLaneFirstEnabled": {{JsonSerializer.Serialize(enabled)}},
                        "infrastructureTestLanes": {{JsonSerializer.Serialize(lanes)}},
                        "mtpInvocations": [{
                          "project": "tests/{{Project}}/{{Project}}.csproj",
                          "executablePathTemplate": "bin/{projectName}/{configuration}/{projectName}{executableExtension}",
                          "firewallExecutablePathTemplate": "bin/{projectName}/{configuration}/{projectName}.exe",
                          "arguments": ["{executable}", "--results-directory", "{resultsDirectory}", "--report-trx-filename", "{trxFileName}"]
                        }]
                      },
                      "checks": [{
                        "name": "infrastructure tests", "type": "dotnet-test", "runner": "mtp",
                        "project": "tests/{{Project}}/{{Project}}.csproj", "timeoutMinutes": 2
                      }],
                      "forbiddenChangedPathGlobs": []
                    }
                    """);
                var source = Path.Combine(root, "tests", Project);
                Directory.CreateDirectory(source);
                foreach (var index in Enumerable.Range(0, 3))
                    File.WriteAllText(Path.Combine(source, TestClass(index) + ".cs"),
                        $"public class {TestClass(index)} {{ [Xunit.Fact] public void Executes() {{ }} }}");
                return root;
            }
        }
    }
}
