using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

[Xunit.Collection(TestCollections.GoalAcceptanceBaselineWorktrees)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsVerdictAndBuildCache : GoalAcceptanceVerifierDotnetBuildSlotTests
{
    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_reuses_green_partitions_on_reroll")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheReusesGreenPartitionsOnReroll()
    {
        var root = CreateTwoLanePartitionVerdictManifestWorkspace();
        var remainderLaneFilter = ResolveLaneFilter(root, "Remainder");
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        var remainderRuns = 0;
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (IsInfrastructurePartitionTestCall(args) && args.Contains(remainderLaneFilter))
                {
                    remainderRuns++;
                    return Task.FromResult(remainderRuns < 3
                        ? new GoalAcceptanceVerifier.CommandResult(1, "Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1.")
                        : CreatePassingVstestResult(args, "RemainderPartition.Passes"));
                }

                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            var first = await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-one");
            Assert.False(first.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));
            Assert.False(File.Exists(Path.Combine(root, ".orchestrator", "acceptance-partition-verdicts.json")));
            var sharedJournal = GoalOperationJournal.Read(root, goalId);
            Assert.Contains(sharedJournal.Entries, entry =>
                entry.GoalId == goalId &&
                entry.Operation == "acceptance:partition-verdict" &&
                entry.PartitionId == "cli");

            var second = await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-two");
            Assert.False(second.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count + 1, CountInfrastructurePartitionTestCalls(calls));
            var secondReceipt = Assert.Single(second.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("source_attempt_id=attempt-one", secondReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("{partition_id=remainder,verdict=RED}", secondReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("aggregate_verdict=RED", secondReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("verifying_commit_sha=commit-a", secondReceipt.ResultSummary, StringComparison.Ordinal);

            var third = await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-three");
            Assert.True(third.Passed);
            Assert.Equal(
                AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count + 2,
                CountInfrastructurePartitionTestCalls(calls));
            var thirdReceipt = Assert.Single(third.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("{partition_id=remainder,verdict=GREEN}", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("aggregate_verdict=GREEN", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("reused_lanes=1", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("executed_lanes=1", thirdReceipt.ResultSummary, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_records_later_partitions_after_early_failure")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheRecordsLaterPartitionsAfterEarlyFailure()
    {
        var root = CreateStaticPartitionVerdictManifestWorkspace();
        var cliLaneFilter = ResolveLaneFilter(root, "Cli");
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (IsInfrastructurePartitionTestCall(args) &&
                    args.Contains(cliLaneFilter))
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(
                        1,
                        "Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1."));
                }

                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            var result = await verifier.RunAsync(root, goalId);

            Assert.False(result.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));
            var receipt = Assert.Single(result.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("{partition_id=cli,verdict=RED}", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("{partition_id=remainder,verdict=GREEN}", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("aggregate_verdict=RED", receipt.ResultSummary, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_within_attempt_probe_keeps_first_run_timeout_red")]
    public async Task GoalAcceptanceVerifierWithinAttemptProbeKeepsFirstRunTimeoutRed()
    {
        var root = CreateStaticPartitionVerdictManifestWorkspace();
        var cliLaneFilter = ResolveLaneFilter(root, "Cli");
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        var cliRuns = 0;
        var attemptPrefix = Path.Combine(root, ".orchestrator", "attempt-flaky");
        SetPartitionVerdictKeyHooks("tree-b", "main-b", "commit-b");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (IsInfrastructurePartitionTestCall(args) &&
                    args.Contains(cliLaneFilter))
                {
                    cliRuns++;
                    // Classification probe: time out first, then pass without changing the verdict.
                    if (cliRuns == 2)
                    {
                        WriteVstestTrx(args, "CliPartition.Passes");
                    }

                    return Task.FromResult(cliRuns < 2
                        ? CreateFailedResultWithHeartbeat(
                            goalId,
                            root,
                            "infrastructure tests: Cli",
                            "retry-driving stderr from the original Cli partition",
                            attemptPrefix,
                            timedOut: true)
                        : new GoalAcceptanceVerifier.CommandResult(0, "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1."));
                }

                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args, "UnrelatedPartition.Passes")
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            var result = await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-flaky");

            Assert.False(result.Passed);
            Assert.True(result.Retried);
            Assert.Equal(2, cliRuns);
            var failedPartition = Assert.Single(
                result.Checks!,
                check => check.CompletionDecision?.FailedPredicate == AcceptanceShardCompletionPredicates.TimedOut);
            Assert.False(failedPartition.Passed);
            Assert.Equal(AcceptanceShardCompletionPredicates.TimedOut, failedPartition.CompletionDecision?.FailedPredicate);
            var verdictReceipt = Assert.Single(
                result.Checks!,
                check => check.Name.Equals("infrastructure partition verdict cache", StringComparison.Ordinal));
            Assert.Contains("{partition_id=cli,verdict=RED}", verdictReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("verdict_source=first_run", verdictReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("probe_ran=true", verdictReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("flake_confirmed=true", verdictReceipt.ResultSummary, StringComparison.Ordinal);
            var unrelatedPartitionCommands = calls
                .Where(IsInfrastructurePartitionTestCall)
                .Where(arguments => !arguments.Contains(cliLaneFilter))
                .Select(arguments => string.Join('\u001f', arguments))
                .ToArray();
            Assert.Equal(
                unrelatedPartitionCommands.Length,
                unrelatedPartitionCommands.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_within_attempt_probe_keeps_first_run_nonzero_exit_red")]
    public async Task GoalAcceptanceVerifierWithinAttemptProbeKeepsFirstRunNonzeroExitRed()
    {
        var root = CreateManifestWorkspace("""
            {
              "version": 1,
              "checks": [
                { "name": "infrastructure tests: Cli", "type": "dotnet-test", "runner": "mtp", "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "arguments": ["--verbosity", "minimal", "--filter", "FullyQualifiedName~CliCommandTests"] }
              ],
              "forbiddenChangedPathGlobs": []
            }
            """);
        var goalId = new GoalId("dddddddddddddddddddddddddddddddd");
        var calls = new List<string[]>();
        var mtpRuns = 0;
        var attemptPrefix = Path.Combine(root, ".orchestrator", "attempt-mtp");
        SetPartitionVerdictKeyHooks("tree-mtp", "main-mtp", "commit-mtp");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (IsMtpExecutableCall(args, "Mcg.AgentOrchestrator.Infrastructure.Tests"))
                {
                    mtpRuns++;
                    if (mtpRuns == 1)
                    {
                        return Task.FromResult(CreateFailedResultWithHeartbeat(
                            goalId,
                            root,
                            "infrastructure tests: Cli",
                            "retry-driving stderr from the original MTP Cli partition",
                            attemptPrefix));
                    }

                    WriteMtpTrx(args, 1, ["CliPartition.Passes"]);
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1."));
                }

                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
            });

            var result = await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-mtp");

            Assert.False(result.Passed);
            Assert.True(result.Retried);
            Assert.Equal(2, mtpRuns);
            var partition = Assert.Single(
                result.Checks!,
                check => check.Name.Equals("infrastructure tests: Cli", StringComparison.Ordinal));
            Assert.Equal(0, partition.TestResultRunOrdinal);
            Assert.False(string.IsNullOrWhiteSpace(partition.TestResultAttemptId));
            Assert.DoesNotContain(calls, call =>
                call.Length >= 3 &&
                call[0] == "dotnet" &&
                call[1] == "test" &&
                call[2] == "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj");
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(goalId);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_exit_zero_cleanup_retains_retry_diagnostic_bytes")]
    public async Task GoalAcceptanceVerifierExitZeroCleanupRetainsRetryDiagnosticBytes()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-acceptance-retry-diagnostic", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = await AcceptanceProcessRunner.RunProcessForTestsAsync(
                ["powershell", "-NoProfile", "-Command", "[Console]::Error.Write('retry-driving stderr')"],
                root,
                TimeSpan.FromSeconds(30));

            Assert.Equal(0, result.ExitCode);
            Assert.False(File.Exists(result.StderrPath));
            Assert.Equal("retry-driving stderr", result.Stderr);

            var retained = AcceptanceAttemptArtifactCustody.RetainRetryDiagnostic(
                Path.Combine(root, "attempt", "acceptance"),
                fallbackArtifactsPath: null,
                "exit-zero-run-0",
                result.StderrPath,
                result.Stderr,
                "{\"fallback\":true}");
            Assert.True(File.Exists(retained.Path));
            Assert.Equal("retry-driving stderr", File.ReadAllText(retained.Path));
            Assert.Equal(
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(retained.Path))),
                retained.Sha256);
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_aggregate_ignores_unrelated_check_failures")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheAggregateIgnoresUnrelatedCheckFailures()
    {
        var root = CreateStaticPartitionVerdictManifestWorkspace("""
            {
              "version": 1,
              "checks": [
                { "name": "infrastructure tests", "type": "dotnet-test", "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "arguments": ["--verbosity", "minimal"] },
                { "name": "post partition command", "type": "command", "command": "git", "arguments": ["diff", "--check"] }
              ],
              "forbiddenChangedPathGlobs": []
            }
            """);
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (args.Length > 1 && args[0] == "git" && args[1] == "diff")
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(1, "unrelated failure"));
                }

                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            var result = await verifier.RunAsync(root, goalId);

            Assert.False(result.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));
            var receipt = Assert.Single(result.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("aggregate_verdict=GREEN", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("{partition_id=cli,verdict=GREEN}", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("post partition command", result.Checks!.Single(check => !check.Passed).Name, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_invalidates_on_candidate_or_main_sha_change")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheInvalidatesOnCandidateOrMainShaChange()
    {
        var root = CreateTwoLanePartitionVerdictManifestWorkspace();
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            Task<GoalAcceptanceVerifier.CommandResult> Runner(string[] args, string _, CancellationToken __)
            {
                calls.Add(args);
                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            }

            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, Runner);

            Assert.True((await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-tree-a-main-a")).Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));

            SetPartitionVerdictKeyHooks("tree-b", "main-a", "commit-b");
            verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, Runner);
            Assert.True((await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-tree-b-main-a")).Passed);
            Assert.Equal(
                AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count * 2,
                CountInfrastructurePartitionTestCalls(calls));

            SetPartitionVerdictKeyHooks("tree-b", "main-b", "commit-c");
            verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, Runner);
            Assert.True((await RunOwnedAttemptAsync(verifier, root, goalId, "attempt-tree-b-main-b")).Passed);
            Assert.Equal(
                AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count * 3,
                CountInfrastructurePartitionTestCalls(calls));
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact]
    public async Task PartitionCache_ManifestChange_RerunsAllPartitions()
    {
        var root = CreateTwoLanePartitionVerdictManifestWorkspace();
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            Assert.True((await verifier.RunAsync(root, goalId)).Passed);
            var laneCount = AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count;
            Assert.Equal(laneCount, CountInfrastructurePartitionTestCalls(calls));

            var manifestPath = Path.Combine(root, "config", "acceptance-manifest.json");
            var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            var infrastructureCheck = manifest["checks"]!.AsArray()
                .Select(node => node!.AsObject())
                .Single(check => check["name"]!.GetValue<string>() == "infrastructure tests");
            infrastructureCheck["timeoutMinutes"] = 2;
            File.WriteAllText(manifestPath, manifest.ToJsonString());

            Assert.True((await verifier.RunAsync(root, goalId)).Passed);
            Assert.Equal(laneCount * 2, CountInfrastructurePartitionTestCalls(calls));
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_filter_hash_change_runs_only_changed_partition")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheFilterHashChangeRunsOnlyChangedPartition()
    {
        var root = CreateStaticPartitionVerdictManifestWorkspace();
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            Assert.True((await verifier.RunAsync(root, goalId)).Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));
            CorruptPartitionCacheKey(root, "cli");

            var second = await verifier.RunAsync(root, goalId);
            Assert.True(second.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count + 1, CountInfrastructurePartitionTestCalls(calls));
            var receipt = Assert.Single(second.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("{partition_id=cli,verdict=GREEN}", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.DoesNotContain("{partition_id=goal-acceptance-verifier,verdict=GREEN}", receipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("partition_id=goal-acceptance-verifier,source_attempt_id=", receipt.ResultSummary, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_partition_verdict_cache_backstop_forces_full_rerun")]
    public async Task GoalAcceptanceVerifierPartitionVerdictCacheBackstopForcesFullRerun()
    {
        var root = CreateTwoLanePartitionVerdictManifestWorkspace();
        var cliLaneFilter = ResolveLaneFilter(root, "Cli");
        var goalId = new GoalId("12345678123456781234567812345678");
        var calls = new List<string[]>();
        var failFirstPartitionOnForcedRerun = false;
        var manifestPath = Path.Combine(root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["engine"]!["partitionVerdictFullRerunEveryN"] = 2;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        SetPartitionVerdictKeyHooks("tree-a", "main-a", "commit-a");
        TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = false;
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (failFirstPartitionOnForcedRerun &&
                    IsInfrastructurePartitionTestCall(args) &&
                    args.Contains(cliLaneFilter))
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(
                        1,
                        "Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1."));
                }

                return Task.FromResult(IsVstestCall(args)
                    ? CreatePassingVstestResult(args)
                    : new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            Assert.True((await verifier.RunAsync(root, goalId)).Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));

            var second = await verifier.RunAsync(root, goalId);
            Assert.True(second.Passed);
            Assert.Equal(AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count, CountInfrastructurePartitionTestCalls(calls));
            Assert.Contains("reroll_attempt_count=1", second.Checks!.Single(check => check.Name == "infrastructure partition verdict cache").ResultSummary, StringComparison.Ordinal);

            failFirstPartitionOnForcedRerun = true;
            var third = await verifier.RunAsync(root, goalId);
            Assert.False(third.Passed);
            Assert.Equal(
                AcceptanceGateEngineSettings.Load(root).InfrastructureTestLanes.Count * 2,
                CountInfrastructurePartitionTestCalls(calls));
            var thirdReceipt = Assert.Single(third.Checks!, check => check.Name == "infrastructure partition verdict cache");
            Assert.Contains("forced_full_rerun=true", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("reroll_attempt_count=0", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("{partition_id=cli,verdict=RED}", thirdReceipt.ResultSummary, StringComparison.Ordinal);
            Assert.Contains("aggregate_verdict=RED", thirdReceipt.ResultSummary, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            ResetPartitionVerdictKeyHooks();
            DeleteDirectoryWithRetry(root);
        }
    }

    private static void EnableBaseBuildCache(string root)
    {
        var manifestPath = Path.Combine(root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["engine"]!["baseBuildCacheEnabled"] = true;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
    }

    private void UseWorkspaceBuildStorageRoot(string root)
    {
        TestOverrides.BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(root, ".orchestrator", "test-dotnet"));
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_slot_gate_skips_base_build_cache_when_switch_is_off")]
    public async Task GoalAcceptanceVerifierSlotGateSkipsBaseBuildCacheWhenSwitchIsOff()
    {
        await RunSlotGateBaseBuildCacheSwitchScenarioAsync(switchOn: false, (result, buildCalls, output, mainShaCalls, identityCalls) =>
        {
            Assert.NotNull(result);
            Assert.True(result!.Passed, DescribeFailedChecks(result));
            Assert.Equal(0, mainShaCalls);
            Assert.Equal(0, identityCalls);
            Assert.Single(buildCalls);
            Assert.Contains("Mcg.AgentOrchestrator.sln", buildCalls[0], StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("-p:BuildProjectReferences=false", buildCalls[0]);
            var artifacts = GetArtifactsPath(buildCalls[0]);
            Assert.False(File.Exists(Path.Combine(artifacts, "bin", "Mcg.AgentOrchestrator.Core", "debug_net10.0", "cache.txt")));
            Assert.DoesNotContain("BASE_BUILD_CACHE", output, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Checks!, check =>
                check.ResultSummary?.Contains("base-build-cache", StringComparison.Ordinal) == true);
        });
    }

    private async Task RunSlotGateBaseBuildCacheSwitchScenarioAsync(
        bool switchOn,
        Action<AcceptanceVerificationResult, string[][], string, int, int> assertions)
    {
        var calls = new List<string[]>();
        var root = CreateCheckedInManifestShapeWorkspace();
        if (switchOn)
        {
            EnableBaseBuildCache(root);
        }

        UseWorkspaceBuildStorageRoot(root);
        var cacheRoot = Path.Combine(root, "base-cache");
        var seedArtifacts = Path.Combine(root, "seed-artifacts");
        var cache = new DotnetBaseBuildCache(cacheRoot);
        File.WriteAllText(Path.Combine(root, "Mcg.AgentOrchestrator.sln"), string.Empty);
        var mainSha = new string('a', 40);
        var restoredProjects = CacheFixtureRestoreProjects("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs");
        foreach (var project in restoredProjects)
        {
            WriteProjectArtifacts(seedArtifacts, project, $"cached:{project}");
        }

        cache.Publish(mainSha, seedArtifacts, restoredProjects, new("fixture-v1"));
        var mainShaCalls = 0;
        var identityCalls = 0;
        TestOverrides.ResolveBaseBuildMainShaForTests = _ =>
        {
            Interlocked.Increment(ref mainShaCalls);
            return mainSha;
        };
        TestOverrides.BaseBuildCacheForTests = cache;
        TestOverrides.ResolveBaseBuildIdentityForTests = () =>
        {
            Interlocked.Increment(ref identityCalls);
            return new("fixture-v1");
        };
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (args.SequenceEqual(["dotnet", "build-server", "shutdown"]) ||
                    args.Length > 0 && args[0] == "git")
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "build")
                {
                    var artifactsPath = GetArtifactsPath(args);
                    Assert.DoesNotContain(cacheRoot, artifactsPath, StringComparison.OrdinalIgnoreCase);
                    WriteProjectArtifacts(
                        artifactsPath,
                        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                        "changed");
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "test")
                {
                    return Task.FromResult(CreatePassingVstestResult(args));
                }

                if (args.Contains("--report-trx-filename"))
                {
                    WriteMtpTrx(args, 1, ["GreenPartition.Passes"]);
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
                }

                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            AcceptanceVerificationResult? result = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                result = verifier.RunAsync(
                    root,
                    new GoalId("12345678123456781234567812345678"),
                    changedFiles: ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs"],
                    stableSlotIndex: 0)
                    .GetAwaiter()
                    .GetResult());

            var buildCalls = calls
                .Where(call => call.Length >= 2 && call[0] == "dotnet" && call[1] == "build")
                .ToArray();
            assertions(result!, buildCalls, output, mainShaCalls, identityCalls);
        }
        finally
        {
            TestOverrides.ResolveBaseBuildMainShaForTests = null;
            TestOverrides.BaseBuildCacheForTests = null;
            TestOverrides.ResolveBaseBuildIdentityForTests = null;
            TestOverrides.BuildStorageRootForTests = null;
            TryDeleteStableSlotHeartbeat(0);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_slot_gate_uses_base_build_cache_for_unchanged_projects")]
    public async Task GoalAcceptanceVerifierSlotGateUsesBaseBuildCacheForUnchangedProjects()
    {
        var calls = new List<string[]>();
        var root = CreateCheckedInManifestShapeWorkspace();
        EnableBaseBuildCache(root);
        UseWorkspaceBuildStorageRoot(root);
        var cacheRoot = Path.Combine(root, "base-cache");
        var seedArtifacts = Path.Combine(root, "seed-artifacts");
        var cache = new DotnetBaseBuildCache(cacheRoot);
        File.WriteAllText(Path.Combine(root, "Mcg.AgentOrchestrator.sln"), string.Empty);
        var mainSha = new string('a', 40);
        var restoredProjects = CacheFixtureRestoreProjects("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs");
        foreach (var project in restoredProjects)
        {
            WriteProjectArtifacts(seedArtifacts, project, $"cached:{project}");
        }

        cache.Publish(mainSha, seedArtifacts, restoredProjects, new("fixture-v1"));
        TestOverrides.ResolveBaseBuildMainShaForTests = _ => mainSha;
        TestOverrides.BaseBuildCacheForTests = cache;
        TestOverrides.ResolveBaseBuildIdentityForTests = () => new("fixture-v1");
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (args.SequenceEqual(["dotnet", "build-server", "shutdown"]) ||
                    args.Length > 0 && args[0] == "git")
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "build")
                {
                    var artifactsPath = GetArtifactsPath(args);
                    Assert.DoesNotContain(cacheRoot, artifactsPath, StringComparison.OrdinalIgnoreCase);
                    WriteProjectArtifacts(
                        artifactsPath,
                        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
                        "changed");
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "test")
                {
                    return Task.FromResult(CreatePassingVstestResult(args));
                }

                if (args.Contains("--report-trx-filename"))
                {
                    WriteMtpTrx(args, 1, ["GreenPartition.Passes"]);
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
                }

                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            AcceptanceVerificationResult? result = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                result = verifier.RunAsync(
                    root,
                    new GoalId("12345678123456781234567812345678"),
                    changedFiles: ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs"],
                    stableSlotIndex: 0)
                    .GetAwaiter()
                    .GetResult());

            Assert.NotNull(result);
            Assert.True(
                result!.Passed,
                DescribeFailedChecks(result));
            var buildCalls = calls
                .Where(call => call.Length >= 2 && call[0] == "dotnet" && call[1] == "build")
                .ToArray();
            Assert.Single(buildCalls);
            Assert.Contains("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", buildCalls[0]);
            Assert.DoesNotContain("Mcg.AgentOrchestrator.sln", buildCalls[0], StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(calls, call => call.Any(arg => arg.Contains(cacheRoot, StringComparison.OrdinalIgnoreCase)));
            var artifactsPath = GetArtifactsPath(buildCalls[0]);
            Assert.True(File.Exists(Path.Combine(artifactsPath, "bin", "Mcg.AgentOrchestrator.Core", "debug_net10.0", "cache.txt")));
            Assert.Contains("BASE_BUILD_CACHE ", output, StringComparison.Ordinal);
            Assert.Contains($"main_sha={mainSha}", output, StringComparison.Ordinal);
            Assert.Contains("build_phase_ms=", output, StringComparison.Ordinal);
            Assert.Contains("Core=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Providers=hit", output, StringComparison.Ordinal);
            Assert.Contains("Execution=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.ProviderEnvironment.Tests=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Cli.Tests=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Tests=changed", output, StringComparison.Ordinal);
            Assert.Contains("built_projects=Infrastructure.Tests", output, StringComparison.Ordinal);
            Assert.Contains(result.Checks!, check =>
                check.ResultSummary?.Contains("base-build-cache", StringComparison.Ordinal) == true &&
                check.ResultSummary.Contains($"main_sha={mainSha}", StringComparison.Ordinal) &&
                check.ResultSummary.Contains("build_phase_ms=", StringComparison.Ordinal));
        }
        finally
        {
            TestOverrides.ResolveBaseBuildMainShaForTests = null;
            TestOverrides.BaseBuildCacheForTests = null;
            TestOverrides.ResolveBaseBuildIdentityForTests = null;
            TestOverrides.BuildStorageRootForTests = null;
            TryDeleteStableSlotHeartbeat(0);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_slot_gate_uses_base_build_cache_for_verifier_source_scope")]
    public async Task GoalAcceptanceVerifierSlotGateUsesBaseBuildCacheForVerifierSourceScope()
    {
        var calls = new List<string[]>();
        var root = CreateCheckedInManifestShapeWorkspace();
        EnableBaseBuildCache(root);
        UseWorkspaceBuildStorageRoot(root);
        var cacheRoot = Path.Combine(root, "base-cache");
        var seedArtifacts = Path.Combine(root, "seed-artifacts");
        var cache = new DotnetBaseBuildCache(cacheRoot);
        File.WriteAllText(Path.Combine(root, "Mcg.AgentOrchestrator.sln"), string.Empty);
        var mainSha = new string('c', 40);
        var restoredProjects = CacheFixtureRestoreProjects("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs");
        foreach (var project in restoredProjects)
        {
            WriteProjectArtifacts(seedArtifacts, project, $"cached:{project}");
        }

        cache.Publish(mainSha, seedArtifacts, restoredProjects, new("fixture-v1"));
        TestOverrides.ResolveBaseBuildMainShaForTests = _ => mainSha;
        TestOverrides.BaseBuildCacheForTests = cache;
        TestOverrides.ResolveBaseBuildIdentityForTests = () => new("fixture-v1");
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (args.SequenceEqual(["dotnet", "build-server", "shutdown"]) ||
                    args.Length > 0 && args[0] == "git")
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "build")
                {
                    var artifactsPath = GetArtifactsPath(args);
                    Assert.DoesNotContain(cacheRoot, artifactsPath, StringComparison.OrdinalIgnoreCase);
                    WriteProjectArtifacts(artifactsPath, args[2], $"changed:{args[2]}");
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "test")
                {
                    return Task.FromResult(CreatePassingVstestResult(args));
                }

                if (args.Contains("--report-trx-filename"))
                {
                    WriteMtpTrx(args, 1, ["GreenPartition.Passes"]);
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
                }

                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            AcceptanceVerificationResult? result = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                result = verifier.RunAsync(
                    root,
                    new GoalId("12345678123456781234567812345678"),
                    changedFiles: ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"],
                    stableSlotIndex: 0)
                    .GetAwaiter()
                    .GetResult());

            Assert.NotNull(result);
            Assert.True(
                result!.Passed,
                DescribeFailedChecks(result));
            var buildCalls = calls
                .Where(call => call.Length >= 2 && call[0] == "dotnet" && call[1] == "build")
                .ToArray();
            Assert.Equal(6, buildCalls.Length);
            Assert.All(buildCalls, call => Assert.DoesNotContain("Mcg.AgentOrchestrator.sln", call, StringComparer.OrdinalIgnoreCase));
            Assert.Contains(buildCalls, call => call.Contains("src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj"));
            Assert.Contains(buildCalls, call => call.Contains("src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj"));
            Assert.Contains(buildCalls, call => call.Contains("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"));
            Assert.Contains(buildCalls, call => call.Contains("tests/Mcg.AgentOrchestrator.TestSupport/Mcg.AgentOrchestrator.TestSupport.csproj"));
            Assert.Contains(buildCalls, call => call.Contains("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj"));
            Assert.Contains(buildCalls, call => call.Contains("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj"));
            Assert.DoesNotContain(calls, call => call.Any(arg => arg.Contains(cacheRoot, StringComparison.OrdinalIgnoreCase)));
            var artifactsPath = GetArtifactsPath(buildCalls[0]);
            Assert.True(File.Exists(Path.Combine(artifactsPath, "bin", "Mcg.AgentOrchestrator.Core", "debug_net10.0", "cache.txt")));
            Assert.Contains("BASE_BUILD_CACHE ", output, StringComparison.Ordinal);
            Assert.Contains($"main_sha={mainSha}", output, StringComparison.Ordinal);
            Assert.Contains("Core=hit", output, StringComparison.Ordinal);
            Assert.Contains("Core.Tests=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Providers=hit", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure=changed", output, StringComparison.Ordinal);
            Assert.Contains("App=changed", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Tests=changed", output, StringComparison.Ordinal);
            Assert.Contains("TestSupport=changed", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.ProviderEnvironment.Tests=changed", output, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Cli.Tests=changed", output, StringComparison.Ordinal);
            Assert.Contains(BuiltProjectsReceipt(CacheFixtureProjects().Except(restoredProjects)), output, StringComparison.Ordinal);
        }
        finally
        {
            TestOverrides.ResolveBaseBuildMainShaForTests = null;
            TestOverrides.BaseBuildCacheForTests = null;
            TestOverrides.ResolveBaseBuildIdentityForTests = null;
            TestOverrides.BuildStorageRootForTests = null;
            TryDeleteStableSlotHeartbeat(0);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact(DisplayName = "GoalAcceptanceVerifier_base_build_cache_receipts_show_structural_cold_then_warm_attempts")]
    public async Task GoalAcceptanceVerifierBaseBuildCacheReceiptsShowStructuralColdThenWarmAttempts()
    {
        var calls = new List<string[]>();
        var root = CreateCheckedInManifestShapeWorkspace();
        EnableBaseBuildCache(root);
        UseWorkspaceBuildStorageRoot(root);
        var cacheRoot = Path.Combine(root, "base-cache");
        var cache = new DotnetBaseBuildCache(cacheRoot);
        File.WriteAllText(Path.Combine(root, "Mcg.AgentOrchestrator.sln"), string.Empty);
        var mainSha = new string('b', 40);
        var cacheableProjects = CacheFixtureProjects();

        TestOverrides.ResolveBaseBuildMainShaForTests = _ => mainSha;
        TestOverrides.BaseBuildCacheForTests = cache;
        TestOverrides.ResolveBaseBuildIdentityForTests = () => new("fixture-v1");
        try
        {
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                calls.Add(args);
                if (args.SequenceEqual(["dotnet", "build-server", "shutdown"]) ||
                    args.Length > 0 && args[0] == "git")
                {
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
                }

                if (args.Length >= 3 && args[0] == "dotnet" && args[1] == "build")
                {
                    var artifactsPath = GetArtifactsPath(args);
                    if (args[2].EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var project in cacheableProjects)
                        {
                            WriteProjectArtifacts(artifactsPath, project, $"cold:{project}");
                        }
                    }
                    else
                    {
                        WriteProjectArtifacts(artifactsPath, args[2], $"warm:{args[2]}");
                    }

                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
                }

                if (args.Length >= 2 && args[0] == "dotnet" && args[1] == "test")
                {
                    return Task.FromResult(CreatePassingVstestResult(args));
                }

                if (args.Contains("--report-trx-filename"))
                {
                    WriteMtpTrx(args, 1, ["GreenPartition.Passes"]);
                    return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Passed: 1"));
                }

                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            });

            static long ExtractBuildPhaseMilliseconds(string output)
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    output,
                    @"build_phase_ms=(\d+)",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                Assert.True(match.Success, output);
                return long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            var firstOutput = AsyncLocalConsoleRouter.Capture(() =>
                verifier.RunAsync(
                    root,
                    new GoalId("12345678123456781234567812345678"),
                    changedFiles: ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs"],
                    stableSlotIndex: 0)
                    .GetAwaiter()
                    .GetResult());
            var firstBuildArtifactsPath = GetArtifactsPath(calls.First(call =>
                call.Length >= 3 && call[0] == "dotnet" && call[1] == "build"));
            var staleRestoredProjectFile = Path.Combine(
                firstBuildArtifactsPath,
                "bin",
                "Mcg.AgentOrchestrator.Core",
                "debug_net10.0",
                "stale-extra.txt");
            File.WriteAllText(staleRestoredProjectFile, "stale");
            var secondOutput = AsyncLocalConsoleRouter.Capture(() =>
                verifier.RunAsync(
                    root,
                    new GoalId("12345678123456781234567812345678"),
                    changedFiles: ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ChaosGateNoWorkerResultTests.cs"],
                    stableSlotIndex: 0)
                    .GetAwaiter()
                    .GetResult());

            var firstBuildPhaseMs = ExtractBuildPhaseMilliseconds(firstOutput);
            var secondBuildPhaseMs = ExtractBuildPhaseMilliseconds(secondOutput);
            Console.WriteLine(
                $"BASE_BUILD_CACHE_MEASUREMENT main_sha={mainSha} cold_build_phase_ms={firstBuildPhaseMs} warm_build_phase_ms={secondBuildPhaseMs}");
            var buildCalls = calls
                .Where(call => call.Length >= 3 && call[0] == "dotnet" && call[1] == "build")
                .ToArray();
            Assert.Equal(2, buildCalls.Length);
            Assert.Contains("Mcg.AgentOrchestrator.sln", buildCalls[0], StringComparer.OrdinalIgnoreCase);
            Assert.Contains("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", buildCalls[1]);
            Assert.DoesNotContain("Mcg.AgentOrchestrator.sln", buildCalls[1], StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(calls, call => call.Any(arg => arg.Contains(cacheRoot, StringComparison.OrdinalIgnoreCase)));
            Assert.Contains($"main_sha={mainSha}", firstOutput, StringComparison.Ordinal);
            Assert.Contains($"main_sha={mainSha}", secondOutput, StringComparison.Ordinal);
            Assert.Contains("build_phase_ms=", firstOutput, StringComparison.Ordinal);
            Assert.Contains("build_phase_ms=", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Core=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Providers=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Execution=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("App=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Core.Tests=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Tests=changed", firstOutput, StringComparison.Ordinal);
            Assert.Contains("TestSupport=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.ProviderEnvironment.Tests=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Cli.Tests=miss", firstOutput, StringComparison.Ordinal);
            Assert.Contains(BuiltProjectsReceipt(cacheableProjects), firstOutput, StringComparison.Ordinal);
            Assert.Contains("Core=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Providers=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Execution=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("App=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Core.Tests=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Tests=changed", secondOutput, StringComparison.Ordinal);
            Assert.Contains("TestSupport=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.ProviderEnvironment.Tests=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("Infrastructure.Cli.Tests=hit", secondOutput, StringComparison.Ordinal);
            Assert.Contains("built_projects=Infrastructure.Tests", secondOutput, StringComparison.Ordinal);
            Assert.False(File.Exists(staleRestoredProjectFile));
            Assert.True(firstBuildPhaseMs >= 0, $"Expected non-negative cold build phase receipt; cold={firstBuildPhaseMs}ms");
            Assert.True(secondBuildPhaseMs >= 0, $"Expected non-negative warm build phase receipt; warm={secondBuildPhaseMs}ms");
        }
        finally
        {
            TestOverrides.ResolveBaseBuildMainShaForTests = null;
            TestOverrides.BaseBuildCacheForTests = null;
            TestOverrides.ResolveBaseBuildIdentityForTests = null;
            TestOverrides.BuildStorageRootForTests = null;
            TryDeleteStableSlotHeartbeat(0);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Xunit.Fact]
    public async Task GoalAcceptanceVerifierSlotGateSwitchOnRestoresWhereSwitchOffFactLooks()
    {
        await RunSlotGateBaseBuildCacheSwitchScenarioAsync(switchOn: true, (result, buildCalls, output, mainShaCalls, identityCalls) =>
        {
            Assert.NotNull(result);
            Assert.True(result!.Passed, DescribeFailedChecks(result));
            Assert.Single(buildCalls);
            var artifacts = GetArtifactsPath(buildCalls[0]);
            Assert.True(File.Exists(Path.Combine(artifacts, "bin", "Mcg.AgentOrchestrator.Core", "debug_net10.0", "cache.txt")));
            Assert.Contains("BASE_BUILD_CACHE", output, StringComparison.Ordinal);
            Assert.True(mainShaCalls >= 1);
        });
    }

    [Xunit.Fact]
    public async Task GoalAcceptanceVerifierSlotGateSwitchOffStaysCleanAfterCacheRestoringSiblings()
    {
        await GoalAcceptanceVerifierSlotGateUsesBaseBuildCacheForUnchangedProjects();
        await GoalAcceptanceVerifierSlotGateUsesBaseBuildCacheForVerifierSourceScope();
        await GoalAcceptanceVerifierBaseBuildCacheReceiptsShowStructuralColdThenWarmAttempts();

        var defaultArtifacts = DotnetBuildEnvironmentManager.GoalArtifactsPath(new GoalId("12345678123456781234567812345678"));
        Assert.False(File.Exists(Path.Combine(defaultArtifacts, "bin", "Mcg.AgentOrchestrator.Core", "debug_net10.0", "cache.txt")), defaultArtifacts);

        await GoalAcceptanceVerifierSlotGateSkipsBaseBuildCacheWhenSwitchIsOff();
    }

    private static string CreateStaticPartitionVerdictManifestWorkspace(string? manifestJson = null)
    {
        // Cache scenarios need stable named partitions, independent of the shipped lane layout.
        var root = manifestJson is null ? CreateCheckedInManifestShapeWorkspace() : CreateManifestWorkspace(manifestJson);
        var path = Path.Combine(root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var engine = manifest["engine"]!.AsObject();
        engine.Remove("balancedLanePool");
        engine["infrastructureTestLanes"] = JsonNode.Parse("""
            [
              { "name": "Cli", "filter": "FullyQualifiedName~CliCommandTests" },
              { "name": "Goal acceptance verifier", "filter": "FullyQualifiedName~GoalAcceptanceVerifierTests" },
              { "name": "Remainder", "filter": "FullyQualifiedName!~CliCommandTests&FullyQualifiedName!~GoalAcceptanceVerifierTests&Category!=HostIntegration" }
            ]
            """);
        File.WriteAllText(path, manifest.ToJsonString());
        var settings = AcceptanceGateEngineSettings.Load(root);
        Assert.Null(settings.BalancedLanePool);
        Assert.Equal(["Cli", "Goal acceptance verifier", "Remainder"],
            settings.InfrastructureTestLanes.Select(lane => lane.Name));
        return root;
    }

    private static void WriteVstestTrx(string[] arguments, string testName)
    {
        var resultsDirectoryIndex = Array.IndexOf(arguments, "--results-directory");
        var loggerIndex = Array.IndexOf(arguments, "--logger");
        Assert.True(resultsDirectoryIndex >= 0 && resultsDirectoryIndex + 1 < arguments.Length);
        Assert.True(loggerIndex >= 0 && loggerIndex + 1 < arguments.Length);
        const string prefix = "trx;LogFileName=";
        Assert.StartsWith(prefix, arguments[loggerIndex + 1], StringComparison.OrdinalIgnoreCase);
        var resultsDirectory = arguments[resultsDirectoryIndex + 1];
        Directory.CreateDirectory(resultsDirectory);
        File.WriteAllText(
            Path.Combine(resultsDirectory, arguments[loggerIndex + 1][prefix.Length..]),
            $"<TestRun><TestDefinitions><UnitTest id=\"1\" name=\"{testName}\"><TestMethod className=\"CliPartition\" name=\"Passes\" /></UnitTest></TestDefinitions><Results><UnitTestResult testId=\"1\" testName=\"{testName}\" outcome=\"Passed\" /></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\" notExecuted=\"0\" /></ResultSummary></TestRun>");
    }

    private static bool IsVstestCall(string[] arguments) =>
        arguments.Length > 1 &&
        arguments[0] == "dotnet" &&
        arguments[1] == "test";

    private static GoalAcceptanceVerifier.CommandResult CreatePassingVstestResult(
        string[] arguments,
        string testName = "GreenPartition.Passes")
    {
        WriteVstestTrx(arguments, testName);
        return new GoalAcceptanceVerifier.CommandResult(
            0,
            "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1.");
    }

    private static GoalAcceptanceVerifier.CommandResult CreateFailedResultWithHeartbeat(
        GoalId goalId,
        string worktreePath,
        string checkName,
        string stderr,
        string attemptResultsPrefix,
        bool timedOut = false)
    {
        var heartbeatPath = GoalAcceptanceVerifier.ResolveGateHeartbeatPathForTests(
            checkName,
            worktreePath,
            invocationOrdinal: 0,
            attemptResultsPrefix: attemptResultsPrefix);
        var now = DateTimeOffset.UtcNow;
        GateHeartbeatArtifacts.Write(
            heartbeatPath,
            new GateHeartbeatSnapshot(
                goalId.Value,
                "verification-check",
                checkName,
                null,
                Environment.ProcessId,
                null,
                "completed",
                now,
                now,
                now,
                0,
                Encoding.UTF8.GetByteCount(stderr),
                Encoding.UTF8.GetByteCount(stderr),
                "test command",
                1,
                StderrPath: null));
        return new GoalAcceptanceVerifier.CommandResult(
            1,
            "Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1.",
            TimedOut: timedOut,
            Stderr: stderr);
    }

    private static Task<AcceptanceVerificationResult> RunOwnedAttemptAsync(
        GoalAcceptanceVerifier verifier,
        string worktreePath,
        GoalId goalId,
        string attemptId) =>
        verifier.RunOwnedAsync(
            worktreePath,
            goalId,
            changedFiles: null,
            stableSlotIndex: null,
            stableSlotLease: null,
            cancellationToken: default,
            executionOptions: new AcceptanceRunExecutionOptions(
                RunId: attemptId,
                ResultsPrefix: Path.Combine(worktreePath, ".orchestrator", attemptId)));

    private static string DescribeFailedChecks(AcceptanceVerificationResult result) =>
        string.Join(
            Environment.NewLine,
            result.Checks
                .Where(static check => !check.Passed)
                .Select(check =>
                    $"{check.Name}: predicate={check.CompletionDecision?.FailedPredicate}; " +
                    $"classification={check.FailureClassification}; heartbeat={check.GateHeartbeatPath}; " +
                    $"heartbeat_exists={File.Exists(check.GateHeartbeatPath)}; output={check.OutputTail}"));

    private static string[] CacheFixtureRestoreProjects(string changedPath)
    {
        var plan = AcceptancePolicyShardPlanner.BuildPolicyShardPlan([changedPath],
            new AcceptanceShardPolicySwitches(FullShards: false, ChangeScoped: true));
        return CacheFixtureProjects().Where(project => !plan.DependencyClosure.Contains(project)).ToArray();
    }
    private static string[] CacheFixtureProjects() => AcceptancePolicyShardPlanner.CacheEligibleProjects(
        [AcceptancePolicyShardPlanner.InfrastructureTestsProject], PolicyShardPlan.NotApplicable("fixture")).ToArray();

    private static string BuiltProjectsReceipt(IEnumerable<string> projects) => "built_projects=" +
        string.Join(",", projects.Select(project => Path.GetFileNameWithoutExtension(project)
            .Replace("Mcg.AgentOrchestrator.", "", StringComparison.Ordinal)));
}
