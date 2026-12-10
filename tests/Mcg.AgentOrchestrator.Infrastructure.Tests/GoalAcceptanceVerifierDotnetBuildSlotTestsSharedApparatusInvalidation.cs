using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text.Json;
using System.Text.Json.Nodes;

[Xunit.Collection(TestCollections.JobAccounting)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsSharedApparatusInvalidation
    : GoalAcceptanceVerifierDotnetBuildSlotTests
{
    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task CorrelatedLoss_CancelsInFlightShardAndStopsPendingShards()
    {
        TestOverrides.ResolveShardCoreBudgetForTests = () => 2;
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
        SetPartitionVerdictKeyHooks("shared-loss-tree", "shared-loss-main", "shared-loss-candidate");
        var root = CreateApparatusLossWorkspace();
        var attemptPrefix = Path.Combine(root, "attempt", "shared-loss-attempt");
        var receiptPath = TempRootApparatusLossReceiptStore.ResolvePath(attemptPrefix)!;
        var sharedRoot = Path.Combine(root, "owned-temp-parent");
        var firstStartedAt = DateTimeOffset.Parse("2026-09-02T14:00:00Z");
        var secondStartedAt = firstStartedAt.AddSeconds(1);
        var firstOriginalCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondOriginalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightShardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shardCalls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var shardOrdinal = 0;
        DotnetBuildEnvironmentLease? lease = null;
        DotnetBuildEnvironment? environment = null;
        try
        {
            async Task<GoalAcceptanceVerifier.CommandResult> RunAsync(
                string[] args,
                string _,
                CancellationToken cancellationToken)
            {
                if (TryWriteMtpBuildArtifacts(args, "shared apparatus batch fixture"))
                {
                    return new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded.");
                }

                var filterIndex = Array.IndexOf(args, "--filter-class");
                if (filterIndex < 0)
                {
                    filterIndex = Array.IndexOf(args, "--filter-not-class");
                }
                if (filterIndex < 0)
                {
                    return new GoalAcceptanceVerifier.CommandResult(0, string.Empty);
                }

                WriteMtpTrx(args);
                if (!IsMtpExecutableCall(args, "Mcg.AgentOrchestrator.Infrastructure.Tests"))
                {
                    return new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1");
                }

                var filter = args[filterIndex + 1];
                shardCalls.Enqueue(filter);
                var ordinal = Interlocked.Increment(ref shardOrdinal);
                if (ordinal == 1)
                {
                    await secondOriginalStarted.Task.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken);
                    firstOriginalCompleted.TrySetResult();
                    return FailedShard(5101, firstStartedAt, "first owner lost");
                }

                if (ordinal == 2)
                {
                    secondOriginalStarted.TrySetResult();
                    await firstOriginalCompleted.Task.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken);
                    TempRootApparatusLossReceiptStore.Append(
                        receiptPath,
                        new TempRootApparatusLossReceiptV1(
                            1,
                            "shared-loss-attempt",
                            "first-discriminating-receipt",
                            sharedRoot,
                            [
                                DestroyedOwner(sharedRoot, 5101, firstStartedAt),
                                DestroyedOwner(sharedRoot, 5102, secondStartedAt)
                            ],
                            firstStartedAt.AddMinutes(1)));
                    await inFlightShardStarted.Task.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken);
                    return FailedShard(5102, secondStartedAt, "second owner lost");
                }

                Xunit.Assert.Equal(3, ordinal);
                inFlightShardStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The in-flight retry was not cancelled.");
            }

            var verifier = new GoalAcceptanceVerifier(TestOverrides, RunAsync);
            lease = DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(
                TimeSpan.FromSeconds(2));
            environment = lease.Environment;
            var slot = StableSlotIndex(environment.ArtifactsPath);

            var result = await verifier.RunOwnedAsync(
                root,
                new GoalId("6f9ddf547adb404187dc00863bb749c1"),
                changedFiles: ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"],
                stableSlotIndex: slot,
                stableSlotLease: lease,
                cancellationToken: TestContext.Current.CancellationToken,
                executionOptions: new AcceptanceRunExecutionOptions(
                    RunId: Path.GetFileName(attemptPrefix),
                    ResultsPrefix: attemptPrefix));

            Xunit.Assert.False(result.Passed);
            Xunit.Assert.Equal(3, shardCalls.Count);
            Xunit.Assert.Equal(3, shardCalls.Distinct(StringComparer.Ordinal).Count());
            var invalidated = Xunit.Assert.Single(
                result.Checks!,
                check => check.FailureClassification ==
                    AcceptanceFailureClassifications.SharedGateApparatusInvalidated);
            Xunit.Assert.Contains(
                "receipt_id=first-discriminating-receipt",
                invalidated.FailureCauseEvidence?.Evidence,
                StringComparison.Ordinal);
            Xunit.Assert.Contains("affected_owners=", invalidated.FailureCauseEvidence?.Evidence);

            lease.Dispose();
            lease = null;
            Xunit.Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(slot));
        }
        finally
        {
            lease?.Dispose();
            if (environment is not null)
            {
                DotnetBuildEnvironmentManager.TryCleanupSuccessfulRun(environment);
            }
            TestOverrides.ResolveShardCoreBudgetForTests = null;
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task CorrelatedLoss_SequentialBatchStopsPendingShards()
    {
        TestOverrides.ResolveShardCoreBudgetForTests = () => 1;
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        SetPartitionVerdictKeyHooks("sequential-tree", "sequential-main", "sequential-candidate");
        var root = CreateApparatusLossWorkspace();
        var attemptPrefix = Path.Combine(root, "attempt", "sequential-loss-attempt");
        var receiptPath = TempRootApparatusLossReceiptStore.ResolvePath(attemptPrefix)!;
        var sharedRoot = Path.Combine(root, "owned-temp-parent");
        var firstStartedAt = DateTimeOffset.Parse("2026-09-02T14:00:00Z");
        var secondStartedAt = firstStartedAt.AddSeconds(1);
        var shardCalls = new List<string>();
        DotnetBuildEnvironmentLease? lease = null;
        DotnetBuildEnvironment? environment = null;
        try
        {
            Task<GoalAcceptanceVerifier.CommandResult> RunAsync(
                string[] args,
                string _,
                CancellationToken cancellationToken)
            {
                if (TryWriteMtpBuildArtifacts(args, "sequential shared apparatus fixture"))
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
                }

                var filterIndex = Array.IndexOf(args, "--filter-class");
                if (filterIndex < 0)
                {
                    filterIndex = Array.IndexOf(args, "--filter-not-class");
                }
                if (filterIndex < 0 || !IsMtpExecutableCall(args, "Mcg.AgentOrchestrator.Infrastructure.Tests"))
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
                }

                WriteMtpTrx(args);
                shardCalls.Add(args[filterIndex + 1]);
                return shardCalls.Count switch
                {
                    1 => Task.FromResult(FailedShard(6101, firstStartedAt, "first owner lost")),
                    2 => Task.FromResult(AppendReceiptAndFailSecond()),
                    _ => throw new InvalidOperationException("A pending sequential partition ran after shared apparatus invalidation.")
                };
            }

            GoalAcceptanceVerifier.CommandResult AppendReceiptAndFailSecond()
            {
                TempRootApparatusLossReceiptStore.Append(
                    receiptPath,
                    new TempRootApparatusLossReceiptV1(
                        1,
                        "sequential-loss-attempt",
                        "sequential-discriminating-receipt",
                        sharedRoot,
                        [
                            DestroyedOwner(sharedRoot, 6101, firstStartedAt),
                            DestroyedOwner(sharedRoot, 6102, secondStartedAt)
                        ],
                        firstStartedAt.AddMinutes(1)));
                return FailedShard(6102, secondStartedAt, "second owner lost");
            }

            var verifier = new GoalAcceptanceVerifier(TestOverrides, RunAsync);
            lease = DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(
                TimeSpan.FromSeconds(2));
            environment = lease.Environment;

            var result = await verifier.RunOwnedAsync(
                root,
                new GoalId("6f9ddf547adb404187dc00863bb749c1"),
                changedFiles: ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"],
                stableSlotIndex: StableSlotIndex(environment.ArtifactsPath),
                stableSlotLease: lease,
                cancellationToken: TestContext.Current.CancellationToken,
                executionOptions: new AcceptanceRunExecutionOptions(
                    RunId: Path.GetFileName(attemptPrefix),
                    ResultsPrefix: attemptPrefix));

            Xunit.Assert.False(result.Passed);
            Xunit.Assert.Equal(2, shardCalls.Count);
            var invalidated = Xunit.Assert.Single(
                result.Checks!,
                check => check.FailureClassification ==
                    AcceptanceFailureClassifications.SharedGateApparatusInvalidated);
            Xunit.Assert.Contains(
                "receipt_id=sequential-discriminating-receipt",
                invalidated.FailureCauseEvidence?.Evidence,
                StringComparison.Ordinal);
            Xunit.Assert.DoesNotContain(
                result.Checks!,
                check => !check.Passed &&
                    check.Name.StartsWith("infrastructure tests:", StringComparison.Ordinal) &&
                    check.FailureClassification != AcceptanceFailureClassifications.SharedGateApparatusInvalidated);
        }
        finally
        {
            lease?.Dispose();
            if (environment is not null)
            {
                DotnetBuildEnvironmentManager.TryCleanupSuccessfulRun(environment);
            }
            TestOverrides.ResolveShardCoreBudgetForTests = null;
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    private static string CreateApparatusLossWorkspace()
    {
        var root = CreateCheckedInManifestShapeWorkspace();
        var path = Path.Combine(root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        // Keep both admitted and pending shards available regardless of the shipped lane allocation.
        manifest["engine"]!["infrastructureTestLanes"] = JsonSerializer.SerializeToNode(
            Enumerable.Range(1, 4).Select(number => new
            {
                name = $"Apparatus shard {number}",
                filter = $"FullyQualifiedName=ApparatusShard{number}Tests"
            }));
        File.WriteAllText(path, manifest.ToJsonString());
        return root;
    }

    [Xunit.Fact(DisplayName = "RunProcessAsync Windows shell carries MTP test-host identity", Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task RunProcessAsync_WindowsShellCarriesMtpTestHostIdentity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "mcg-acceptance-owned-identity", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, AcceptanceOwnedIdentityProbe.ConfigFileName);
        var receiptPath = Path.Combine(root, "identity-receipt.json");
        var readyName = $"Local\\mcg-acceptance-owned-identity-ready-{Guid.NewGuid():N}";
        var releaseName = $"Local\\mcg-acceptance-owned-identity-release-{Guid.NewGuid():N}";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        var commandIdentityObserved = new TaskCompletionSource<SpawnProcessIdentity>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        File.WriteAllText(
            configPath,
            JsonSerializer.Serialize(new AcceptanceOwnedIdentityProbe(receiptPath, readyName, releaseName)));

        try
        {
            var runTask = AcceptanceProcessRunner.RunProcessForTestsAsync(
                [
                    InfrastructureTestSupport.ResolveDotnetHostPath(),
                    typeof(AcceptanceOwnedIdentityProbeChildTests).Assembly.Location,
                    "--filter-class",
                    "*AcceptanceOwnedIdentityProbeChildTests*"
                ],
                root,
                TimeSpan.FromSeconds(45),
                TestContext.Current.CancellationToken,
                commandIdentityObserver: identity => commandIdentityObserved.TrySetResult(identity));
            await AssemblyTempRedirectTests.WaitForSignalAsync(
                ready,
                TestContext.Current.CancellationToken);
            var expected = JsonSerializer.Deserialize<AcceptanceOwnedIdentityReceipt>(File.ReadAllText(receiptPath));
            Xunit.Assert.NotNull(expected);
            var observed = await commandIdentityObserved.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken);
            Xunit.Assert.Equal(expected.ProcessId, observed.ProcessId);
            Xunit.Assert.Equal(expected.StartedAt, observed.StartedAt);
            release.Set();

            var result = await runTask;

            Xunit.Assert.Equal(0, result.ExitCode);
            Xunit.Assert.Equal(expected.ProcessId, result.ChildProcessId);
            Xunit.Assert.Equal(expected.StartedAt, result.ChildProcessStartedAt);
        }
        finally
        {
            release.Set();
            DeleteDirectoryWithRetry(root);
        }
    }

    private static GoalAcceptanceVerifier.CommandResult FailedShard(
        int processId,
        DateTimeOffset startedAt,
        string output) =>
        new(
            7,
            output,
            ChildProcessId: processId,
            ChildProcessStartedAt: startedAt);

    private static TempRootApparatusDestroyedOwner DestroyedOwner(
        string sharedRoot,
        int processId,
        DateTimeOffset startedAt) =>
        new(processId, startedAt, TempRootJanitor.BuildOwnedRootPath(sharedRoot, processId));

    private static bool TryWriteMtpBuildArtifacts(string[] arguments, string content)
    {
        if (arguments.Length == 0 ||
            !arguments[0].Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            arguments.Length >= 2 && arguments[1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (arguments.Length >= 2 && arguments[1].Equals("build", StringComparison.OrdinalIgnoreCase))
        {
            var projectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
            var outputDirectory = Path.Combine(GetArtifactsPath(arguments), "bin", projectName, "debug");
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(
                Path.Combine(outputDirectory, projectName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty)),
                content);
            File.WriteAllText(Path.Combine(outputDirectory, $"{projectName}.dll"), content);
        }

        return true;
    }
}

internal sealed record AcceptanceOwnedIdentityProbe(
    string ReceiptPath,
    string ReadyEventName,
    string ReleaseEventName)
{
    internal const string ConfigFileName = ".acceptance-owned-identity-probe.json";
}

internal sealed record AcceptanceOwnedIdentityReceipt(int ProcessId, DateTimeOffset StartedAt);
