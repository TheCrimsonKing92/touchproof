using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

[Xunit.Collection(TestCollections.PostLandingCanary)]
public sealed class PostLandingCanaryTests : CliCommandTestBase
{
    [Xunit.Fact]
    public async Task FactorySkipsNonHomeLandingWithoutFixtureOrRunnerButHomeStillRuns()
    {
        using var fixture = new CanaryTestFixture();
        using var dataFixture = new CanaryTestFixture();
        var workspace = OrchestratorWorkspace.ForProject("alpha", fixture.Root, dataRootDirectory: dataFixture.Root);
        // The factory writes to the selected project's store, not the fixture's default store.
        var projectEvents = new PostLandingCanaryEventStore(
            new SqliteRunEventStore(workspace.RunEventStorePath), workspace.RunEventStorePath);
        var calls = 0;
        var runner = new FakeRunner((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(PostLandingCanaryOutcome.Passed(1, "home canary receipt"));
        });
        var landing = new ConductorLandingReceipt("goal-home-test",
            ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"], "home-test-sha");
        Assert.True(PostLandingCanaryTrigger.Evaluate(landing.ChangedFiles, []).ShouldRun);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "tests")));
        var progress = new ConcurrentQueue<string>();
        var notHome = PostLandingCanaryFactory.CreateDefault(workspace, progress.Enqueue,
            OrchestratorHome.Resolve(fixture.Root + "-home", _ => null), runner);
        Assert.Equal(PostLandingCanaryDisposition.NotTriggered, notHome.HandleLanding(landing));
        Assert.Equal(PostLandingCanaryDisposition.NotTriggered, notHome.HandleLanding(landing with { LandingSha = "second-sha" }));
        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Empty(await projectEvents.ReadForLandingAsync(landing.LandingSha!));
        Assert.Empty(progress);

        var home = PostLandingCanaryFactory.CreateDefault(workspace, progress.Enqueue,
            OrchestratorHome.Resolve(fixture.Root, _ => null), runner);
        Assert.Equal(PostLandingCanaryDisposition.Passed,
            await home.LaunchLandingAsync(landing).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Contains(await projectEvents.ReadForLandingAsync(landing.LandingSha!),
            record => record.Kind == PostLandingCanaryEventKind.Passed);
        Assert.Empty(await fixture.Events.ReadForLandingAsync(landing.LandingSha!));
    }

    [Xunit.Fact]
    public async Task Factory_InstallRootWithoutSources_DisablesCanaryButCheckoutRuns()
    {
        using var fixture = new CanaryTestFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        var calls = 0;
        var runner = new FakeRunner((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(PostLandingCanaryOutcome.Passed(1, "checkout canary receipt"));
        });
        var landing = new ConductorLandingReceipt("goal-install-test",
            ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"], "install-test-sha");
        Assert.True(PostLandingCanaryTrigger.Evaluate(landing.ChangedFiles, []).ShouldRun);
        var progress = new ConcurrentQueue<string>();
        var installHome = OrchestratorHome.ForInstallRoot(fixture.Root);
        Assert.Null(installHome.SourceRootDirectory);
        Assert.Equal(workspace.ExecutionDirectory, installHome.InstallRootDirectory);
        var installed = PostLandingCanaryFactory.CreateDefault(workspace, progress.Enqueue, installHome, runner);

        Assert.Equal(PostLandingCanaryDisposition.NotTriggered, installed.HandleLanding(landing));
        Assert.Equal(PostLandingCanaryDisposition.NotTriggered,
            await installed.LaunchLandingAsync(landing with { LandingSha = "second-install-sha" }));
        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Empty(await fixture.Events.ReadForLandingAsync(landing.LandingSha!));
        Assert.Empty(await fixture.Events.ReadForLandingAsync("second-install-sha"));
        Assert.Empty(progress);

        var checkout = PostLandingCanaryFactory.CreateDefault(workspace, progress.Enqueue,
            OrchestratorHome.Resolve(fixture.Root, _ => null), runner);
        Assert.Equal(PostLandingCanaryDisposition.Passed,
            await checkout.LaunchLandingAsync(landing).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Contains(await fixture.Events.ReadForLandingAsync(landing.LandingSha!),
            record => record.Kind == PostLandingCanaryEventKind.Passed);
    }

    [Xunit.Fact(DisplayName = "Post-landing canary classifier covers every engine surface and ignores unrelated paths")]
    public void ClassifierCoversEveryEngineSurface()
    {
        var triggering = new[]
        {
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs",
            "src/Mcg.AgentOrchestrator.Core/Application/RepositoryTestImpactPlanner.cs",
            "src/Mcg.AgentOrchestrator.Core/Application/ReverseDependencyTestImpactReader.cs",
            "src/Mcg.AgentOrchestrator.Core/Application/TestClassDeclarationReader.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBuildEnvironmentManager.cs",
            "src/Mcg.AgentOrchestrator.Core/Application/RepositoryChangeClassifier.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBaseBuildCache.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatArtifacts.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAttemptArtifactCustody.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFailureAttributionPlanner.cs",
            "src/Mcg.AgentOrchestrator.App/Orchestration/PostLandingCanaryCoordinator.cs",
            "src/Mcg.AgentOrchestrator.Core/Application/PostLandingCanaryTrigger.cs",
            "tests/canary-fixture/global.json",
            "config/acceptance-manifest.json"
        };

        Assert.Equal(
            [
                "acceptance-verifier",
                "test-impact-planner",
                "reverse-dependency-index",
                "build-environment",
                "change-classifier",
                "gate-settings",
                "test-coverage-invariant",
                "base-build-cache",
                "gate-heartbeats",
                "attempt-artifact-custody",
                "acceptance-collaborators",
                "post-landing-canary",
                "acceptance-manifest"
            ],
            AcceptanceEngineSurfaceRegistry.Surfaces.Select(surface => surface.Name));
        foreach (var path in triggering)
        {
            if (path.StartsWith("tests/canary-fixture/", StringComparison.Ordinal))
            {
                Assert.True(File.Exists(Path.Combine(FindRepoRoot(), path)), $"Missing watched fixture path: {path}");
            }

            var result = PostLandingCanaryTrigger.Evaluate([path]);
            Assert.True(result.ShouldRun, path);
            Assert.Equal(path, Assert.Single(result.TriggeringPaths));
        }

        Assert.False(PostLandingCanaryTrigger.Evaluate(
            ["src/Mcg.AgentOrchestrator.App/Dashboard/DashboardHost.cs"]).ShouldRun);
    }

    [Xunit.Fact(DisplayName = "Post-landing canary classifier covers relocated process contracts and remaining apparatus invalidation")]
    public void ClassifierCoversRelocatedProcessContractsAndRemainingApparatusInvalidation()
    {
        var triggering = new[]
        {
            "src/Mcg.AgentOrchestrator.Execution/Processes/DotnetBuildStorageRoot.cs",
            "src/Mcg.AgentOrchestrator.Execution/Processes/TempRootApparatusLossReceipts.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSharedApparatusInvalidation.cs"
        };

        foreach (var path in triggering)
        {
            var result = PostLandingCanaryTrigger.Evaluate([path]);
            Assert.True(result.ShouldRun, path);
            Assert.Equal(path, Assert.Single(result.TriggeringPaths));
        }
    }

    [Xunit.Fact(DisplayName = "Post-landing canary classifier covers relocated build storage layout and acceptance temp-root names")]
    public void ClassifierCoversRelocatedBuildStorageLayoutAndAcceptanceTempRootNames()
    {
        var triggering = new[]
        {
            "src/Mcg.AgentOrchestrator.Execution/Processes/DotnetBuildStorageLayout.cs",
            "src/Mcg.AgentOrchestrator.Execution/Processes/AcceptanceTempRootNames.cs"
        };

        foreach (var path in triggering)
        {
            var result = PostLandingCanaryTrigger.Evaluate([path]);
            Assert.True(result.ShouldRun, path);
            Assert.Equal(path, Assert.Single(result.TriggeringPaths));
        }
    }

    [Xunit.Fact]
    public void ClassifierCoversRelocatedTrxOutcomeTaxonomyAndTestIdentityResolver()
    {
        var triggering = new[]
        {
            "src/Mcg.AgentOrchestrator.Execution/Verification/AcceptanceTrxOutcomeTaxonomy.cs",
            "src/Mcg.AgentOrchestrator.Execution/Verification/AcceptanceTrxTestIdentityResolver.cs"
        };

        foreach (var path in triggering)
        {
            var result = PostLandingCanaryTrigger.Evaluate([path]);
            Assert.True(result.ShouldRun, path);
            Assert.Equal(path, Assert.Single(result.TriggeringPaths));
        }
    }

    [Xunit.Fact(DisplayName = "Canary command uses injected verifier and rejects an accept verdict with an empty receipt")]
    public void CanaryCommandRequiresExecutedReceiptFromInjectedVerifier()
    {
        var acceptedVerifier = new FakeAcceptanceVerifier(new AcceptanceVerificationResult(
            Passed: true,
            Skipped: false,
            ExitCode: 0,
            OutputTail: null,
            TestResultPaths: ["injected.trx"]));
        var accepted = RunCanaryCommand(acceptedVerifier, executedTestCount: 3);

        Assert.Equal(0, accepted.ExitCode);
        Assert.True(accepted.Probe.Green);
        Assert.Null(accepted.Probe.FailureReason);
        Assert.Equal(3, accepted.Probe.ExecutedTestCount);
        Assert.Equal("fixture-root", acceptedVerifier.WorktreePath);
        Assert.Equal(
            ["tests/Mcg.AgentOrchestrator.Core.Tests/CanaryTests.cs"],
            acceptedVerifier.ChangedFiles);

        var emptyVerifier = new FakeAcceptanceVerifier(new AcceptanceVerificationResult(
            Passed: true,
            Skipped: false,
            ExitCode: 0,
            OutputTail: null,
            TestResultPaths: []));
        var empty = RunCanaryCommand(emptyVerifier, executedTestCount: 0);

        Assert.Equal(1, empty.ExitCode);
        Assert.False(empty.Probe.Green);
        Assert.Equal(PostLandingCanaryFailureReason.EmptyReceipt, empty.Probe.FailureReason);
        Assert.Equal(0, empty.Probe.ExecutedTestCount);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void CanaryProbePassesZeroBudgetWhenThePinnedChildSupportsIt(bool supportsBudget)
    {
        using var fixture = new CanaryTestFixture();
        var commandSource = Path.Combine(fixture.Root, "src", "Mcg.AgentOrchestrator.App", "Orchestration",
            "PostLandingCanaryCommand.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(commandSource)!);
        File.WriteAllText(commandSource, supportsBudget ? "const string Option = \"--tree-output-store-max-bytes\";" : "");

        var arguments = PostLandingCanaryCommand.CreateProbeArguments("app.dll", fixture.Root, "fixture-root", 0);
        var verifier = new FakeAcceptanceVerifier(new AcceptanceVerificationResult(
            Passed: true, Skipped: false, ExitCode: 0, OutputTail: null));
        var result = RunCanaryCommand(verifier, executedTestCount: 1, arguments.Skip(1).ToArray(),
            expectedBudget: supportsBudget ? 0L : null);

        Assert.True(result.Probe.Green, result.Probe.Detail);
    }

    [Xunit.Fact(DisplayName = "Canary command classifies missing and environmental checks as infrastructure failures")]
    public void CanaryCommandClassifiesRejectAndInfrastructureFailures()
    {
        var noChecks = new AcceptanceVerificationResult(false, false, 1, "no checks");
        var interference = new AcceptanceVerificationResult(
            false,
            false,
            1,
            "slot interference",
            Checks:
            [
                new AcceptanceCheckResult(
                    "structural coverage",
                    false,
                    1,
                    "interference",
                    FailureClassification: AcceptanceFailureClassifications.GateEnvironmentInterference)
            ]);
        var productReject = new AcceptanceVerificationResult(
            false,
            false,
            1,
            "real rejection",
            Checks: [new AcceptanceCheckResult("core tests", false, 1, "failed")]);
        var seededRepositoryApparatus = new AcceptanceVerificationResult(
            false,
            false,
            1,
            "typed seeded repository apparatus receipt",
            Checks:
            [
                new AcceptanceCheckResult(
                    "infrastructure tests: Remainder",
                    false,
                    1,
                    "typed apparatus",
                    FailureClassification: AcceptanceFailureClassifications.SeededRepositoryProcessOutputApparatus)
            ]);

        Assert.Equal(
            PostLandingCanaryFailureReason.InfrastructureError,
            PostLandingCanaryCommand.ClassifyFailure(noChecks, executedTestCount: 0));
        Assert.Equal(
            PostLandingCanaryFailureReason.InfrastructureError,
            PostLandingCanaryCommand.ClassifyFailure(interference, executedTestCount: 0));
        Assert.Equal(
            PostLandingCanaryFailureReason.InfrastructureError,
            PostLandingCanaryCommand.ClassifyFailure(seededRepositoryApparatus, executedTestCount: 1));
        Assert.Equal(
            PostLandingCanaryFailureReason.Reject,
            PostLandingCanaryCommand.ClassifyFailure(productReject, executedTestCount: 1));
        Assert.Equal(
            PostLandingCanaryFailureReason.Reject,
            PostLandingCanaryCommand.ClassifyFailure(productReject, executedTestCount: 0));
    }

    [Xunit.Fact(DisplayName = "Canary fault classifier uses positive evidence for known and unexpected dispositions")]
    public void FaultClassifierSeparatesKnownAndUnexpectedDispositions()
    {
        var busy = new DotnetBuildSlotsBusyException(new DotnetBuildLeaseAcquisition.SlotsBusy(
            "run-canary-classifier",
            [new DotnetBuildStableSlotWait(0, 100), new DotnetBuildStableSlotWait(1, 101)]));

        Assert.Equal(
            PostLandingCanaryFaultDisposition.ResourceBusy,
            PostLandingCanaryFailureClassifier.Classify(busy));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.EnvironmentFault,
            PostLandingCanaryFailureClassifier.Classify(new IOException("environment unavailable")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.PreconditionFailure,
            PostLandingCanaryFailureClassifier.Classify(
                new PostLandingCanaryPreconditionException("operator action required")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.UnexpectedFault,
            PostLandingCanaryFailureClassifier.Classify(new InvalidOperationException("unexpected defect")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.VerdictFailure,
            PostLandingCanaryFailureClassifier.Classify(
                new PostLandingCanaryEvaluationException("landed artifact failed to build")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.VerdictFailure,
            PostLandingCanaryFailureClassifier.Classify(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.EvaluatedArtifactFailure,
                "landed artifact failed to build")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.VerdictFailure,
            PostLandingCanaryFailureClassifier.Classify(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.EmptyReceipt,
                "evaluation reported green without executing tests")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.EnvironmentFault,
            PostLandingCanaryFailureClassifier.Classify(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.Timeout,
                "evaluation timed out")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.EnvironmentFault,
            PostLandingCanaryFailureClassifier.Classify(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.InfrastructureError,
                "could not evaluate")));
        Assert.Equal(
            PostLandingCanaryFaultDisposition.VerdictFailure,
            PostLandingCanaryFailureClassifier.Classify(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.Reject,
                "evaluated and failed")));
    }

    [Xunit.Fact(DisplayName = "Busy build slots defer without a verdict or circuit hold, then retry to a normal receipt")]
    public async Task BusyBuildSlotsDeferHealthyAndRetryThroughDurableQueue()
    {
        using var fixture = new CanaryTestFixture();
        var delayRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slotBusyCalls = 0;
        var now = DateTimeOffset.UtcNow;
        var busy = new DotnetBuildSlotsBusyException(new DotnetBuildLeaseAcquisition.SlotsBusy(
            "run-slot-busy",
            [new DotnetBuildStableSlotWait(0, 100), new DotnetBuildStableSlotWait(1, 101)]));
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((request, _) =>
            {
                if (request.LandingSha == "sha-slot-busy" && Interlocked.Increment(ref slotBusyCalls) == 1)
                {
                    throw busy;
                }

                return Task.FromResult(PostLandingCanaryOutcome.Passed(1, $"passed {request.LandingSha}"));
            }),
            utcNow: () => now,
            delay: async (requested, cancellationToken) =>
            {
                delayRequested.TrySetResult();
                await releaseRetry.Task.WaitAsync(cancellationToken);
                now = now.Add(requested);
            },
            progress: line =>
            {
                if (line.Contains("sha=sha-slot-busy result=passed", StringComparison.Ordinal))
                {
                    retryCompleted.TrySetResult();
                }
            });

        var first = await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-slot-busy", ["engine/slot"]),
            CancellationToken.None);

        Assert.Equal(PostLandingCanaryDisposition.Deferred, first);
        await delayRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deferredHealth = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Healthy, deferredHealth.Health);
        Assert.Equal("sha-slot-busy", deferredHealth.LandingSha);
        Assert.Equal("resource-busy", deferredHealth.FailureReason);
        Assert.StartsWith("run-event:", deferredHealth.ReceiptReference, StringComparison.Ordinal);
        Assert.Null(await fixture.RawStore.ReadByEventIdAsync(
            PostLandingCanaryEventIds.Receipt("sha-slot-busy")));
        Assert.Null(PostLandingCanaryFactory.BuildMutationBlockReason(
            OrchestratorWorkspace.ForDirectory(fixture.Root)));
        var deferred = Assert.Single((await fixture.RawStore.ReadByTypeSinceAsync(RunEventTypes.PostLandingCanary))
            .Where(item => item.Operation == "deferred"));
        Assert.Equal("CouldNotEvaluate", deferred.Status);
        Assert.Contains("DotnetBuildSlotsBusyException: Stable dotnet build slots busy", deferred.Detail);

        Assert.Equal(
            PostLandingCanaryDisposition.Passed,
            await coordinator.RunAsync(
                new PostLandingCanaryRequest("sha-not-blocked", ["engine/later"]),
                CancellationToken.None));
        Assert.NotNull(await fixture.RawStore.ReadByEventIdAsync(
            PostLandingCanaryEventIds.Receipt("sha-not-blocked")));

        releaseRetry.TrySetResult();
        await retryCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var receipt = await fixture.RawStore.ReadByEventIdAsync(
            PostLandingCanaryEventIds.Receipt("sha-slot-busy"));
        Assert.Equal("Passed", Assert.IsType<RunEventRecord>(receipt).Status);
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
    }

    [Xunit.Fact(DisplayName = "Portable file lease serializes canaries without named OS semaphores")]
    public async Task PortableFileLeaseSerializesConcurrentCanaries()
    {
        using var fixture = new CanaryTestFixture();
        using var first = await PostLandingCanarySerializationLease.AcquireAsync(
            fixture.DbPath,
            CancellationToken.None);
        var contended = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTask = PostLandingCanarySerializationLease.AcquireAsync(
            fixture.DbPath,
            CancellationToken.None,
            (interval, token) =>
            {
                contended.TrySetResult(interval);
                return resume.Task.WaitAsync(token);
            });
        try
        {
            var observedInterval = await TestHangGuard.WaitAsync(contended.Task,
                "the second canary lease acquisition reporting the lock held");
            Assert.Equal(TimeSpan.FromMilliseconds(100), PostLandingCanarySerializationLease.RetryInterval);
            Assert.Equal(PostLandingCanarySerializationLease.RetryInterval, observedInterval);
            Assert.False(secondTask.IsCompleted);
            first.Dispose();
            resume.TrySetResult();
            using var second = await TestHangGuard.WaitAsync(secondTask,
                "the second canary lease acquisition after the first lease was disposed");
        }
        finally
        {
            first.Dispose();
            resume.TrySetResult();
        }
        Assert.False(File.ReadAllText(Path.Combine(
                FindRepoRoot(),
                "src",
                "Mcg.AgentOrchestrator.App",
                "Orchestration",
                "PostLandingCanaryCoordinator.cs"))
            .Contains("new Semaphore(", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "Landing launch persists Pending and returns without waiting for the canary")]
    public async Task LandingLaunchQueuesSynchronouslyAndRunsInBackground()
    {
        using var fixture = new CanaryTestFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return PostLandingCanaryOutcome.Passed(1, "background pass");
        });
        var (coordinator, circuit) = fixture.CreateCoordinator(runner);
        var clock = Stopwatch.StartNew();

        var run = coordinator.LaunchLandingAsync(new ConductorLandingReceipt(
            "goal-background",
            ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant.cs"],
            "sha-background"));
        clock.Stop();

        Assert.False(run.IsCompleted);
        Assert.Equal(AcceptanceEngineHealth.Pending, circuit.Read().Health);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        Assert.Equal(PostLandingCanaryDisposition.Passed, await run);
    }

    [Xunit.Fact(DisplayName = "Canary persists one typed goal-less receipt per landing SHA and deduplicates reruns")]
    public async Task PersistsTypedGoalLessReceiptAndDeduplicates()
    {
        using var fixture = new CanaryTestFixture();
        var progress = new ConcurrentQueue<string>();
        var calls = 0;
        var runner = new FakeRunner((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(PostLandingCanaryOutcome.Passed(1, "known-green receipt"));
        });
        var (coordinator, circuit) = fixture.CreateCoordinator(runner, progress: progress.Enqueue);
        var landing = new ConductorLandingReceipt(
            "goal-not-persisted",
            ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"],
            "ABC123");

        Assert.Equal(PostLandingCanaryDisposition.Passed, coordinator.HandleLanding(landing));
        Assert.Equal(PostLandingCanaryDisposition.AlreadyCompleted, coordinator.HandleLanding(landing));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);

        var records = (await fixture.RawStore.ReadSinceAsync())
            .Where(record => record.EventType == RunEventTypes.PostLandingCanary)
            .ToArray();
        Assert.All(records, record => Assert.Null(record.GoalId));
        var receipt = Assert.Single(records.Where(record => record.Operation == "receipt"));
        Assert.Equal("Passed", receipt.Status);
        using var payload = JsonDocument.Parse(receipt.PayloadJson!);
        Assert.Equal("canary", payload.RootElement.GetProperty("tag").GetString());
        Assert.Equal("ABC123", payload.RootElement.GetProperty("landingSha").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("executedTestCount").GetInt32());
        Assert.DoesNotContain(progress, line =>
            line.Contains("result=unverified", StringComparison.Ordinal) ||
            line.Contains("escalation=", StringComparison.Ordinal));
        Assert.Empty(await fixture.OperatorItems.GetAttentionQueueAsync());
    }

    [Xunit.Fact(DisplayName = "Queued landing SHAs run FIFO and each receive exactly one receipt")]
    public async Task QueuedLandingShasRunFifoWithOneReceiptEach()
    {
        using var fixture = new CanaryTestFixture();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<string>();
        var runner = new FakeRunner(async (request, cancellationToken) =>
        {
            calls.Enqueue(request.LandingSha);
            if (request.LandingSha == "sha-one")
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
            }

            return PostLandingCanaryOutcome.Passed(1, request.LandingSha);
        });
        var (coordinator, _) = fixture.CreateCoordinator(runner, leaseRetryWait: (_, token) =>
        {
            secondContended.TrySetResult();
            return resumeSecond.Task.WaitAsync(token);
        });

        var first = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-one", ["engine/one"]),
            CancellationToken.None);
        await TestHangGuard.WaitAsync(firstStarted.Task, "the first canary run starting");
        var second = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-two", ["engine/two"]),
            CancellationToken.None);

        try
        {
            await TestHangGuard.WaitAsync(secondContended.Task,
                "the second landing request reporting the canary lease held");
            Assert.Equal(["sha-one"], calls.ToArray());
            releaseFirst.TrySetResult();
            resumeSecond.TrySetResult();
            await TestHangGuard.WaitAsync(Task.WhenAll(first, second),
                "both queued landing requests completing");
        }
        finally
        {
            releaseFirst.TrySetResult();
            resumeSecond.TrySetResult();
        }

        Assert.Equal(["sha-one", "sha-two"], calls.ToArray());
        var receipts = (await fixture.RawStore.ReadSinceAsync())
            .Where(record =>
                record.EventType == RunEventTypes.PostLandingCanary &&
                record.Operation == "receipt")
            .ToArray();
        Assert.Equal(2, receipts.Length);
        Assert.Equal(2, receipts.Select(record => record.EventId).Distinct().Count());
    }

    [Xunit.Fact(DisplayName = "An earlier pass cannot mask a later unreceipted SHA and a failure latches until clear")]
    public async Task CircuitProjectsHealthPerShaAndLatchesFailure()
    {
        using var fixture = new CanaryTestFixture();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(async (request, cancellationToken) =>
        {
            if (request.LandingSha == "sha-one")
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
                return PostLandingCanaryOutcome.Passed(1, "first passed");
            }

            if (request.LandingSha == "sha-two")
            {
                secondStarted.TrySetResult();
                await releaseSecond.Task.WaitAsync(cancellationToken);
                return PostLandingCanaryOutcome.Passed(1, "second passed");
            }

            return request.LandingSha == "sha-failed"
                ? PostLandingCanaryOutcome.Failed(PostLandingCanaryFailureReason.Reject, "latched failure")
                : PostLandingCanaryOutcome.Passed(1, "later pass");
        });
        var (coordinator, circuit) = fixture.CreateCoordinator(runner);

        var first = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-one", ["engine/one"]),
            CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-two", ["engine/two"]),
            CancellationToken.None);
        Assert.Equal("sha-one", circuit.Read().LandingSha);

        releaseFirst.TrySetResult();
        await first;
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stillPending = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Pending, stillPending.Health);
        Assert.Equal("sha-two", stillPending.LandingSha);

        releaseSecond.TrySetResult();
        await second;
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);

        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-failed", ["engine/fail"]),
            CancellationToken.None);
        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-later-pass", ["engine/pass"]),
            CancellationToken.None);
        var unhealthy = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Unhealthy, unhealthy.Health);
        Assert.Equal("sha-failed", unhealthy.LandingSha);

        Assert.Equal(
            AcceptanceEngineHealth.Healthy,
            circuit.Clear("explicitly repaired after latched failure").Health);
    }

    [Xunit.Fact(DisplayName = "An evaluated artifact failure trips the circuit; explicit clear restores it")]
    public async Task CircuitHoldsAcceptanceOnlyAndRequiresExplicitClearAfterFailure()
    {
        using var fixture = new CanaryTestFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            throw new PostLandingCanaryEvaluationException("freshly landed application failed to build");
        });
        var (coordinator, circuit) = fixture.CreateCoordinator(runner);
        var run = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-red", ["engine/red"]),
            CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var pending = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Pending, pending.Health);
        Assert.True(ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(GoalStatus.Verified, pending));
        Assert.False(ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(GoalStatus.Active, pending));

        release.TrySetResult();
        Assert.Equal(PostLandingCanaryDisposition.Failed, await run);
        var failed = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Unhealthy, failed.Health);
        Assert.Equal("evaluated-artifact-failure", failed.FailureReason);
        Assert.True(ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(GoalStatus.Verified, failed));
        Assert.False(ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(GoalStatus.Active, failed));

        var cleared = circuit.Clear("engine repaired and independently verified");
        Assert.Equal(AcceptanceEngineHealth.Healthy, cleared.Health);
        Assert.False(ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(GoalStatus.Verified, cleared));
    }

    [Xunit.Fact(DisplayName = "A canary with an empty accept receipt trips the circuit as a verdict failure")]
    public async Task EmptyReceiptTripsCircuitAsVerdictFailure()
    {
        using var fixture = new CanaryTestFixture();
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((_, _) => Task.FromResult(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.EmptyReceipt,
                "fixture started but produced no completed-test receipt"))),
            maxAttempts: 1);

        var disposition = await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-empty-receipt", ["engine/empty-receipt"]),
            CancellationToken.None);

        Assert.Equal(PostLandingCanaryDisposition.Failed, disposition);
        var failed = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Unhealthy, failed.Health);
        Assert.Equal("empty-receipt", failed.FailureReason);
    }

    [Xunit.Fact(DisplayName = "A canary infrastructure failure remains unverified and tells the operator")]
    public async Task InfrastructureFailureRemainsUnverifiedAndRaisesOperatorItem()
    {
        using var fixture = new CanaryTestFixture();
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((_, _) => Task.FromResult(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.InfrastructureError,
                "receipt directory preflight was not writable"))),
            maxAttempts: 1);

        var disposition = await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-infrastructure-failure", ["engine/infrastructure-failure"]),
            CancellationToken.None);

        Assert.Equal(PostLandingCanaryDisposition.Abandoned, disposition);
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
        var item = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Equal("Post-landing canary never evaluated sha-infrastructure-failure", item.Subject);
        Assert.Contains("UNVERIFIED after 1 attempts", item.Body, StringComparison.Ordinal);
        Assert.Contains("receipt directory preflight was not writable", item.Body, StringComparison.Ordinal);
        Assert.Contains("run-event:", item.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Hard timeout cancels the runner, abandons unverified at the retry cap, and keeps process-tree kill path")]
    public async Task HardTimeoutCancelsRunnerAndAbandonsAtCap()
    {
        using var fixture = new CanaryTestFixture(timeoutSeconds: 1);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(async (_, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The timeout did not cancel the runner.");
            }
            catch (OperationCanceledException)
            {
                cancellationObserved.TrySetResult();
                throw;
            }
        });
        var (coordinator, circuit) = fixture.CreateCoordinator(runner, maxAttempts: 1);

        var disposition = await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-timeout", ["engine/timeout"]),
            CancellationToken.None);

        Assert.Equal(PostLandingCanaryDisposition.Abandoned, disposition);
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
        var abandoned = Assert.Single((await fixture.RawStore.ReadByTypeSinceAsync(RunEventTypes.PostLandingCanary))
            .Where(item => item.Operation == "abandoned"));
        Assert.Equal("Unverified", abandoned.Status);

        var runnerSource = File.ReadAllText(Path.Combine(
            FindRepoRoot(),
            "src",
            "Mcg.AgentOrchestrator.App",
            "Orchestration",
            "PostLandingCanaryRunner.cs"));
        Assert.Contains("WorkerProcessJobs.TryKillOrFallback(process.Id)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("process.Kill(entireProcessTree: true)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("WaitForExitAsync(CancellationToken.None)", runnerSource, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Runner internal cancellation is recorded as infrastructure cancellation, not timeout")]
    public async Task RunnerInternalCancellationIsNotRecordedAsTimeout()
    {
        using var fixture = new CanaryTestFixture(timeoutSeconds: 10);
        using var runnerCancellation = new CancellationTokenSource();
        runnerCancellation.Cancel();
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((_, _) => Task.FromCanceled<PostLandingCanaryOutcome>(runnerCancellation.Token)),
            maxAttempts: 1);

        var disposition = await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-runner-cancel", ["engine/cancel"]),
            CancellationToken.None);

        Assert.Equal(PostLandingCanaryDisposition.Abandoned, disposition);
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
        var abandoned = Assert.Single((await fixture.RawStore.ReadByTypeSinceAsync(RunEventTypes.PostLandingCanary))
            .Where(item => item.Operation == "abandoned"));
        Assert.Contains("runner cancelled internally: TaskCanceledException", abandoned.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("hard timeout", abandoned.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exceeded", abandoned.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "Timeout receipt and FIFO lease wait for runner termination confirmation")]
    public async Task TimeoutKeepsSerializationUntilRunnerTerminationIsConfirmed()
    {
        using var fixture = new CanaryTestFixture(timeoutSeconds: 1);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminationConfirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(async (request, cancellationToken) =>
        {
            if (request.LandingSha == "sha-timeout-held")
            {
                firstStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult();
                    await terminationConfirmed.Task;
                    throw;
                }
            }

            secondStarted.TrySetResult();
            return PostLandingCanaryOutcome.Passed(1, "second ran after termination");
        });
        var (coordinator, _) = fixture.CreateCoordinator(runner, maxAttempts: 1);

        var first = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-timeout-held", ["engine/timeout"]),
            CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-after-timeout", ["engine/next"]),
            CancellationToken.None);
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(first.IsCompleted);
        Assert.False(secondStarted.Task.IsCompleted);
        Assert.Null(await fixture.RawStore.ReadByEventIdAsync(
            PostLandingCanaryEventIds.Receipt("sha-timeout-held")));

        terminationConfirmed.TrySetResult();
        Assert.Equal(PostLandingCanaryDisposition.Abandoned, await first);
        Assert.Equal(PostLandingCanaryDisposition.Passed, await second);
        Assert.True(secondStarted.Task.IsCompleted);
    }

    [Xunit.Fact(DisplayName = "Autonomous, acceptance merge, and manual workspace merge paths invoke the canary hook")]
    public void EveryLandingPathInvokesCanaryHook()
    {
        var root = FindRepoRoot();
        var conductor = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Orchestration", "ConductorBatchLoop.cs"));
        var acceptance = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliCommandHandlers.Goals.Acceptance.cs"));
        var workspaceMerge = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliWorkspaceMerge.cs"));
        var workspace = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliCommandHandlers.Goals.Workspace.cs"));
        var goals = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliCommandHandlers.Goals.cs"));
        var land = File.ReadAllText(Path.Combine(
            root, "src", "Mcg.AgentOrchestrator.App", "Cli", "CliLandCommand.cs"));

        Assert.Contains("_postLandingCanary.LaunchLandingAsync(receipt)", conductor, StringComparison.Ordinal);
        Assert.Contains("driver.LandingMutationBlocker", conductor, StringComparison.Ordinal);
        Assert.Contains("CliWorkspaceMerge.RunPostLandingCanary(", acceptance, StringComparison.Ordinal);
        Assert.Contains("CliWorkspaceMerge.FinalizeAcceptance(context, goal,", acceptance, StringComparison.Ordinal);
        Assert.Matches(
            @"MergeWithPublication\(context, goal, out publication,\s*" +
            @"\(\) => PostLandingCanaryFactory\.BuildMutationBlockReason\(context\.Workspace\),",
            workspaceMerge);
        Assert.Contains("CliWorkspaceMerge.CompleteWorkspaceMerge(context, goal, merge, publication)", workspace, StringComparison.Ordinal);
        Assert.Contains("RunPostLandingCanary(context, goal, mergeChangedFiles, merge.FastForwardReceipt)", workspaceMerge, StringComparison.Ordinal);
        Assert.Contains("BuildMutationBlockReason(context.Workspace)", workspace, StringComparison.Ordinal);
        Assert.Contains("var mergeChangedFiles = merge.ChangedFiles", workspaceMerge, StringComparison.Ordinal);
        Assert.Contains("return CliLandCommand.Execute(parts, context);", goals, StringComparison.Ordinal);
        Assert.Contains("mutationBlocker: () => PostLandingCanaryFactory.BuildMutationBlockReason", land, StringComparison.Ordinal);
        Assert.Contains("var landChangedFiles = landResult.ChangedFiles", land, StringComparison.Ordinal);
        Assert.Contains("PostLandingCanaryFactory.HandleLandingAfterMainAdvanced(", land, StringComparison.Ordinal);
        Assert.Contains("PostLandingCanaryFactory.HandleLandingAfterMainAdvanced(", workspaceMerge, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Post-main factory failure is nonblocking, fails closed, and raises an operator item")]
    public async Task PostMainFactoryFailureDefersAndRaisesOperatorItem()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-canary-factory-failure", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        Directory.CreateDirectory(workspace.RunEventStorePath);
        try
        {
            var disposition = PostLandingCanaryFactory.HandleLandingAfterMainAdvanced(
                workspace,
                new ConductorLandingReceipt(
                    "goal-factory-failure",
                    ["src/Mcg.AgentOrchestrator.App/Orchestration/PostLandingCanaryCoordinator.cs"],
                    "sha-factory-failure"),
                _ => throw new InvalidOperationException("progress sink failed"));

            Assert.Equal(PostLandingCanaryDisposition.Deferred, disposition);
            Assert.Equal(
                AcceptanceEngineHealth.Unavailable,
                PostLandingCanaryFactory.CreateCircuit(workspace).Read().Health);
            var blockReason = PostLandingCanaryFactory.BuildMutationBlockReason(workspace);
            Assert.NotNull(blockReason);
            Assert.Contains("health=Unavailable policy=FailClosed outcome=denied", blockReason, StringComparison.Ordinal);
            var item = Assert.Single((await CollaborationItemStore
                .ForDirectory(workspace.OrchestratorDirectory)
                .GetAttentionQueueAsync())
                .Where(item => item.Subject.Contains("could not initialize", StringComparison.Ordinal)));
            Assert.Contains("sha-factory-failure", item.Subject, StringComparison.Ordinal);
            Assert.Contains("initialization failed", item.Body, StringComparison.Ordinal);
        }
        finally
        {
            PostLandingCanaryEmergencyCircuit.Clear(workspace.RunEventStorePath);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Xunit.Theory(DisplayName = "Acceptance permission is an explicit health and unavailable-policy decision")]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Healthy, (int)AcceptanceEngineUnavailablePolicy.FailOpen, true)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Healthy, (int)AcceptanceEngineUnavailablePolicy.FailClosed, true)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Pending, (int)AcceptanceEngineUnavailablePolicy.FailOpen, false)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Pending, (int)AcceptanceEngineUnavailablePolicy.FailClosed, false)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Unhealthy, (int)AcceptanceEngineUnavailablePolicy.FailOpen, false)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Unhealthy, (int)AcceptanceEngineUnavailablePolicy.FailClosed, false)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Unavailable, (int)AcceptanceEngineUnavailablePolicy.FailOpen, true)]
    [Xunit.InlineData((int)AcceptanceEngineHealth.Unavailable, (int)AcceptanceEngineUnavailablePolicy.FailClosed, false)]
    public void AcceptancePermissionRequiresHealthAndUnavailablePolicy(
        int healthValue,
        int policyValue,
        bool expectedAllowed)
    {
        var health = (AcceptanceEngineHealth)healthValue;
        var policy = (AcceptanceEngineUnavailablePolicy)policyValue;
        var decision = AcceptanceEngineAcceptanceGate.Decide(health, policy);

        Assert.Equal(expectedAllowed, decision.Allowed);
        Assert.Equal(health, decision.Health);
        Assert.Equal(policy, decision.PolicyApplied);
        Assert.Contains($"health={health}", decision.Reason, StringComparison.Ordinal);
        Assert.Contains($"policy={policy}", decision.Reason, StringComparison.Ordinal);
        Assert.Contains(expectedAllowed ? "outcome=permitted" : "outcome=denied", decision.Reason, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Unknown acceptance health and unavailable policy values deny")]
    public void AcceptanceGateDefaultsUnknownValuesToDeny()
    {
        var unknownHealth = AcceptanceEngineAcceptanceGate.Decide(
            (AcceptanceEngineHealth)int.MaxValue,
            AcceptanceEngineUnavailablePolicy.FailOpen);
        var unknownPolicy = AcceptanceEngineAcceptanceGate.Decide(
            AcceptanceEngineHealth.Unavailable,
            (AcceptanceEngineUnavailablePolicy)int.MaxValue);

        Assert.False(unknownHealth.Allowed);
        Assert.False(unknownPolicy.Allowed);
        Assert.Contains("defaulting to deny", unknownHealth.Reason, StringComparison.Ordinal);
        Assert.Contains("defaulting to deny", unknownPolicy.Reason, StringComparison.Ordinal);
        Assert.Null(typeof(AcceptanceEngineHealthSnapshot).GetProperty("AllowsAcceptance"));
    }

    [Xunit.Fact(DisplayName = "Persisted Unhealthy plus unreadable state fails closed without overwriting the circuit")]
    public async Task UnreadablePersistedUnhealthyStateFailsClosedAndRemainsPersisted()
    {
        using var fixture = new CanaryTestFixture();
        var (coordinator, _) = fixture.CreateCoordinator(new FakeRunner((_, _) => Task.FromResult(
            PostLandingCanaryOutcome.Failed(PostLandingCanaryFailureReason.Reject, "persisted verifier failure"))));
        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-persisted-unhealthy", ["engine/unhealthy"]),
            CancellationToken.None);
        PostLandingCanaryEmergencyCircuit.Clear(fixture.DbPath);
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            Throws = true
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            fixture.OperatorItems,
            stateReader: stateReader,
            stateReadTotalBudget: Timeout.InfiniteTimeSpan);

        var unavailable = circuit.Read();
        var decision = AcceptanceEngineAcceptanceGate.Decide(
            unavailable.Health,
            AcceptanceEngineAcceptanceGate.DefaultUnavailablePolicy);

        Assert.Equal(AcceptanceEngineHealth.Unavailable, unavailable.Health);
        Assert.Equal("state-unavailable", unavailable.FailureReason);
        Assert.False(decision.Allowed);
        Assert.Equal(AcceptanceEngineUnavailablePolicy.FailClosed, decision.PolicyApplied);
        Assert.Equal(AcceptanceEngineCircuitBreaker.StateReadMaxAttempts, stateReader.Attempts);
        Assert.Contains("InvalidOperationException: simulated SQLite lock", unavailable.OperatorNote, StringComparison.Ordinal);
        var item = Assert.Single((await fixture.OperatorItems.GetAttentionQueueAsync())
            .Where(item => item.CorrelationKey == AcceptanceEngineCircuitBreaker.StateUnavailableOperatorItemCorrelationKey));
        Assert.Contains("health=Unavailable policy=FailClosed outcome=denied", item.Body, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: simulated SQLite lock", item.Body, StringComparison.Ordinal);

        stateReader.Throws = false;
        var recovered = circuit.Read();
        Assert.Equal(AcceptanceEngineHealth.Unhealthy, recovered.Health);
        Assert.Equal("sha-persisted-unhealthy", recovered.LandingSha);
    }

    [Xunit.Fact(DisplayName = "State-read budget expiry reports its own reason and fails closed")]
    public async Task StateReadBudgetExpiryReportsItsOwnReasonAndFailsClosed()
    {
        using var fixture = new CanaryTestFixture();
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            PendsUntilCancelled = true
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            fixture.OperatorItems,
            stateReader: stateReader,
            stateReadTotalBudget: TimeSpan.Zero);

        var snapshot = circuit.Read();
        var decision = AcceptanceEngineAcceptanceGate.Decide(
            snapshot.Health,
            AcceptanceEngineAcceptanceGate.DefaultUnavailablePolicy);

        Assert.Equal(AcceptanceEngineHealth.Unavailable, snapshot.Health);
        Assert.Equal("state-read-budget-expired", snapshot.FailureReason);
        Assert.NotEqual("state-unavailable", snapshot.FailureReason);
        Assert.False(decision.Allowed);
        Assert.Equal(AcceptanceEngineUnavailablePolicy.FailClosed, decision.PolicyApplied);
        Assert.Equal(1, stateReader.Attempts);
        var item = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Contains("read exceeded its total budget", item.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read after", item.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "State-read attempt exhaustion keeps the unavailable reason and fails closed")]
    public void StateReadAttemptExhaustionKeepsStateUnavailableReason()
    {
        using var fixture = new CanaryTestFixture();
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            Throws = true
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            fixture.OperatorItems,
            stateReader: stateReader,
            stateReadTotalBudget: Timeout.InfiniteTimeSpan);

        var snapshot = circuit.Read();
        var decision = AcceptanceEngineAcceptanceGate.Decide(
            snapshot.Health,
            AcceptanceEngineAcceptanceGate.DefaultUnavailablePolicy);

        Assert.Equal(AcceptanceEngineHealth.Unavailable, snapshot.Health);
        Assert.Equal("state-unavailable", snapshot.FailureReason);
        Assert.NotEqual("state-read-budget-expired", snapshot.FailureReason);
        Assert.False(decision.Allowed);
        Assert.Equal(AcceptanceEngineUnavailablePolicy.FailClosed, decision.PolicyApplied);
        Assert.Equal(AcceptanceEngineCircuitBreaker.StateReadMaxAttempts, stateReader.Attempts);
    }

    [Xunit.Fact(DisplayName = "Unrecognized canary receipt status surfaces unavailable state without tripping unhealthy")]
    public async Task UnrecognizedReceiptStatusSurfacesUnavailableState()
    {
        using var fixture = new CanaryTestFixture();
        var payload = JsonSerializer.Serialize(new PostLandingCanaryEventPayload(
            PostLandingCanaryEventPayload.CanaryTag,
            "sha-version-skew",
            ["engine/version-skew"],
            null,
            1,
            "receipt from a newer producer",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));
        await fixture.RawStore.AppendAsync(new RunEventAppend(
            RunEventTypes.PostLandingCanary,
            GoalId: null,
            Operation: "receipt",
            Status: "PassedWithWarnings",
            Detail: "unknown status fixture",
            PayloadJson: payload));

        var snapshot = fixture.CreateCoordinator(
            new FakeRunner((_, _) => Task.FromResult(PostLandingCanaryOutcome.Passed(1, "unused"))))
            .Circuit
            .Read();

        Assert.Equal(AcceptanceEngineHealth.Unavailable, snapshot.Health);
        Assert.NotEqual(AcceptanceEngineHealth.Unhealthy, snapshot.Health);
        Assert.Equal("state-unavailable", snapshot.FailureReason);
        Assert.Contains(nameof(PostLandingCanaryUnparseableReceiptException), snapshot.OperatorNote, StringComparison.Ordinal);
        Assert.Contains("PassedWithWarnings", snapshot.OperatorNote, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Explicit fail-open records Unavailable, policy, and permitted outcome")]
    public async Task UnreadableStateFailOpenIsTruthfulAndRecorded()
    {
        using var fixture = new CanaryTestFixture();
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            Throws = true
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            fixture.OperatorItems,
            stateReader: stateReader,
            stateReadTotalBudget: Timeout.InfiniteTimeSpan);

        var unavailable = circuit.Read(AcceptanceEngineUnavailablePolicy.FailOpen);
        var decision = AcceptanceEngineAcceptanceGate.Decide(
            unavailable.Health,
            AcceptanceEngineUnavailablePolicy.FailOpen);

        Assert.Equal(AcceptanceEngineHealth.Unavailable, unavailable.Health);
        Assert.True(decision.Allowed);
        Assert.Contains("could not be checked, proceeding under policy FailOpen", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("health=Unavailable policy=FailOpen outcome=permitted", unavailable.OperatorNote, StringComparison.Ordinal);
        var item = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Contains("health=Unavailable policy=FailOpen outcome=permitted", item.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("healthy", item.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "Unavailable-state item failure emits a non-database operator fallback")]
    public void UnavailableStateItemFailureEmitsOperatorFallback()
    {
        using var fixture = new CanaryTestFixture();
        var fallbackLines = new List<string>();
        var operatorItems = new FakeCollaborationItemStore
        {
            PendingRaise = Task.FromException<CollaborationItem>(
                new InvalidOperationException("collaboration store unavailable"))
        };
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            Throws = true
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            operatorItems,
            stateReader: stateReader,
            stateUnavailableFallback: fallbackLines.Add,
            stateReadTotalBudget: Timeout.InfiniteTimeSpan);

        var snapshot = circuit.Read();

        Assert.Equal(AcceptanceEngineHealth.Unavailable, snapshot.Health);
        var fallback = Assert.Single(fallbackLines);
        Assert.Contains("result=operator-item-error", fallback, StringComparison.Ordinal);
        Assert.Contains("health=Unavailable policy=FailClosed outcome=denied", fallback, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: collaboration store unavailable", fallback, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "A transient state-read failure retries and returns the persisted fact")]
    public async Task TransientStateReadFailureRetriesBeforeDeclaringUnavailable()
    {
        using var fixture = new CanaryTestFixture();
        var stateReader = new ToggleAcceptanceEngineStateReader(fixture.Events)
        {
            FailuresRemaining = 2
        };
        var circuit = new AcceptanceEngineCircuitBreaker(
            fixture.Events,
            fixture.OperatorItems,
            stateReader: stateReader,
            stateReadTotalBudget: Timeout.InfiniteTimeSpan);

        var health = circuit.Read();

        Assert.Equal(AcceptanceEngineHealth.Healthy, health.Health);
        Assert.Equal(3, stateReader.Attempts);
        Assert.Empty(await fixture.OperatorItems.GetAttentionQueueAsync());
    }

    [Xunit.Fact(DisplayName = "Acceptance-engine CLI reports and explicitly clears the typed circuit")]
    public async Task AcceptanceEngineCliReportsAndClearsCircuit()
    {
        using var fixture = new CanaryTestFixture();
        var runner = new FakeRunner((_, _) => Task.FromResult(
            PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.Reject,
                "forced CLI circuit")));
        var (coordinator, _) = fixture.CreateCoordinator(runner);
        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-cli", ["engine/cli"]),
            CancellationToken.None);
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        var kernel = new AgentOrchestratorKernel();

        var status = ExecuteCliAndCapture(["acceptance-engine", "status"], kernel, workspace);
        Assert.Contains("Acceptance engine: Unhealthy", status, StringComparison.Ordinal);
        Assert.Contains("landing=sha-cli", status, StringComparison.Ordinal);

        var clear = ExecuteCliAndCapture(
            ["acceptance-engine", "clear", "engine", "repaired"],
            kernel,
            workspace);
        Assert.Contains("Acceptance engine circuit cleared", clear, StringComparison.Ordinal);
        Assert.Equal(
            AcceptanceEngineHealth.Healthy,
            PostLandingCanaryFactory.CreateCircuit(workspace).Read().Health);
    }

    [Xunit.Fact(DisplayName = "Retry exhaustion stays healthy and raises one unverified landing item")]
    public async Task RetryExhaustionAbandonsWithoutBlockingAndRaisesOneItem()
    {
        using var fixture = new CanaryTestFixture();
        var busy = new DotnetBuildSlotsBusyException(new DotnetBuildLeaseAcquisition.SlotsBusy(
            "run-cap-exhaustion",
            [
                new DotnetBuildStableSlotWait(0, 100) { HolderLabel = "worker-first" },
                new DotnetBuildStableSlotWait(1, 101) { HolderLabel = "worker-second" }
            ]));
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((_, _) => throw busy),
            maxAttempts: 1);
        var request = new PostLandingCanaryRequest("sha-unverified", ["engine/unverified"]);

        Assert.Equal(
            PostLandingCanaryDisposition.Abandoned,
            await coordinator.RunAsync(request, CancellationToken.None));
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
        Assert.Equal(
            PostLandingCanaryDisposition.AlreadyCompleted,
            await coordinator.RunAsync(request, CancellationToken.None));

        var item = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Contains("sha-unverified", item.Subject, StringComparison.Ordinal);
        Assert.Contains("UNVERIFIED after 1 attempts", item.Body, StringComparison.Ordinal);
        Assert.Contains(
            "DotnetBuildSlotsBusyException: Stable dotnet build slots busy",
            item.Body,
            StringComparison.Ordinal);
        Assert.Contains("worker-first", item.Body, StringComparison.Ordinal);
        Assert.Contains("worker-second", item.Body, StringComparison.Ordinal);
        Assert.Contains("run-cap-exhaustion", item.Body, StringComparison.Ordinal);
        Assert.Contains("run-event:", item.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Three identical canary faults escalate unverified without another backoff")]
    public async Task ThreeIdenticalFaultsEscalateWithoutAnotherBackoff()
    {
        using var fixture = new CanaryTestFixture();
        var now = DateTimeOffset.UtcNow;
        var escalationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ConcurrentQueue<string>();
        var (coordinator, circuit) = fixture.CreateCoordinator(
            new FakeRunner((_, _) => Task.FromException<PostLandingCanaryOutcome>(
                new InvalidOperationException("repeated deterministic defect"))),
            maxAttempts: 4,
            utcNow: () => now,
            delay: (requested, _) =>
            {
                now = now.Add(requested);
                return Task.CompletedTask;
            },
            progress: line =>
            {
                progress.Enqueue(line);
                if (line.Contains("escalation=repeated-identical-fault", StringComparison.Ordinal))
                {
                    escalationObserved.TrySetResult();
                }
            });

        Assert.Equal(
            PostLandingCanaryDisposition.Deferred,
            await coordinator.RunAsync(
                new PostLandingCanaryRequest("sha-repeated-fault", ["engine/repeated"]),
                CancellationToken.None));
        await escalationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var events = await fixture.Events.ReadForLandingAsync("sha-repeated-fault");
        Assert.Equal(2, events.Count(item => item.Kind == PostLandingCanaryEventKind.Deferred));
        var abandoned = Assert.Single(events.Where(item => item.Kind == PostLandingCanaryEventKind.Abandoned));
        Assert.Equal(3, abandoned.Payload.AttemptCount);
        Assert.Null(abandoned.Payload.NotBefore);
        Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
        Assert.Contains(progress, line =>
            line.Contains("result=unverified attempts=3", StringComparison.Ordinal) &&
            line.Contains("InvalidOperationException: repeated deterministic defect", StringComparison.Ordinal) &&
            line.Contains("escalation=repeated-identical-fault", StringComparison.Ordinal));
        var item = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Contains("same fault repeated three times", item.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Circuit failures create one receipt-rich item per unhealthy episode and clear resolves it")]
    public async Task CircuitFailureOperatorItemIsDeduplicatedAndResolvedPerEpisode()
    {
        using var fixture = new CanaryTestFixture();
        var (coordinator, circuit) = fixture.CreateCoordinator(new FakeRunner((request, _) =>
            Task.FromResult(PostLandingCanaryOutcome.Failed(
                PostLandingCanaryFailureReason.Reject,
                $"CanaryEvaluationException: evaluated failure for {request.LandingSha}"))));

        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-episode-one", ["engine/one"]),
            CancellationToken.None);
        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-episode-two", ["engine/two"]),
            CancellationToken.None);

        var firstEpisode = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.Contains("repeat-count=2", firstEpisode.Body, StringComparison.Ordinal);
        Assert.Contains("CanaryEvaluationException: evaluated failure for sha-episode-two", firstEpisode.Body, StringComparison.Ordinal);
        Assert.Contains("run-event:", firstEpisode.Body, StringComparison.Ordinal);

        circuit.Clear("fixture repair");
        Assert.Empty(await fixture.OperatorItems.GetAttentionQueueAsync());

        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-episode-three", ["engine/three"]),
            CancellationToken.None);
        var secondEpisode = Assert.Single(await fixture.OperatorItems.GetAttentionQueueAsync());
        Assert.NotEqual(firstEpisode.Id, secondEpisode.Id);
        Assert.Contains("repeat-count=1", secondEpisode.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Run-event show reads full goal-less receipt text and rejects an unknown sequence")]
    public async Task RunEventShowReadsGoalLessReceiptBySequence()
    {
        using var fixture = new CanaryTestFixture();
        const string detail =
            "DotnetBuildSlotsBusyException: Stable dotnet build slots busy for run-reader.";
        var record = await fixture.RawStore.AppendAsync(new RunEventAppend(
            RunEventTypes.PostLandingCanary,
            GoalId: null,
            Operation: "escalation",
            Status: "CanaryGateFailure",
            Detail: detail,
            PayloadJson: "{\"tag\":\"canary\"}"));
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        var kernel = new AgentOrchestratorKernel();

        var text = ExecuteCliAndCapture(
            ["run-event", "show", record.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            kernel,
            workspace);
        Assert.Contains($"run-event:{record.Sequence}", text, StringComparison.Ordinal);
        Assert.Contains("goal: none", text, StringComparison.Ordinal);
        Assert.Contains(detail, text, StringComparison.Ordinal);

        var error = Assert.Throws<InvalidOperationException>(() => ExecuteCliAndCapture(
            ["run-event", "show", (record.Sequence + 999).ToString(System.Globalization.CultureInfo.InvariantCulture)],
            kernel,
            workspace));
        Assert.Contains("was not found", error.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Fresh workspace starts with a healthy initialized acceptance circuit")]
    public void FreshWorkspaceCircuitInitializesWithoutPriorRunEvents()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-canary-fresh", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var snapshot = PostLandingCanaryFactory
                .CreateCircuit(OrchestratorWorkspace.ForDirectory(root))
                .Read();

            Assert.Equal(AcceptanceEngineHealth.Healthy, snapshot.Health);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Xunit.Fact(DisplayName = "Canary projection stays event-kind bounded with 418k unrelated run events")]
    public async Task ProjectionUsesTypedIndexedQueriesAtProductionScale()
    {
        using var fixture = new CanaryTestFixture();
        SeedUnrelatedRunEvents(fixture.DbPath, 418_000);
        var (coordinator, circuit) = fixture.CreateCoordinator(new FakeRunner(
            (_, _) => Task.FromResult(PostLandingCanaryOutcome.Passed(1, "bounded projection"))));

        await coordinator.RunAsync(
            new PostLandingCanaryRequest("sha-scale", ["engine/scale"]),
            CancellationToken.None);
        var clock = Stopwatch.StartNew();
        var snapshot = circuit.Read();
        clock.Stop();

        Assert.Equal(AcceptanceEngineHealth.Healthy, snapshot.Health);
        var typed = await fixture.RawStore.ReadByTypeSinceAsync(RunEventTypes.PostLandingCanary);
        Assert.Equal(3, typed.Count);

        using var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False;");
        connection.Open();
        using var plan = connection.CreateCommand();
        plan.CommandText = """
            EXPLAIN QUERY PLAN
            SELECT seq
            FROM run_events
            WHERE event_type = $event_type
              AND operation = $operation
            ORDER BY seq DESC
            LIMIT 1
            """;
        plan.Parameters.AddWithValue("$event_type", RunEventTypes.PostLandingCanary);
        plan.Parameters.AddWithValue("$operation", "clear");
        using var reader = plan.ExecuteReader();
        var details = new List<string>();
        while (reader.Read())
        {
            details.Add(reader.GetString(3));
        }

        Assert.Contains(
            details,
            detail => detail.Contains("ix_run_events_type_operation_seq", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "Windows post-landing capture passes exact argv without a shell")]
    public async Task WindowsFileCapturePassesExactArgumentVectorWithoutShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var testRoot = Path.Combine(
            Path.GetTempPath(),
            "mcg canary argv & (tests)",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        var scriptPath = Path.Combine(testRoot, "capture-argv.ps1");
        var outputPath = Path.Combine(testRoot, "received argv & (capture).json");
        var stdoutPath = Path.Combine(testRoot, "native stdout & (capture).log");
        var stderrPath = Path.Combine(testRoot, "native stderr & (capture).log");
        var expectedArguments = new[]
        {
            Path.Combine("plain", "path"),
            Path.Combine(testRoot, "path with spaces", "repository"),
            Path.Combine(testRoot, "path&with&metacharacters", "repository"),
            Path.Combine(testRoot, "path(with(parentheses)", "repository"),
            Path.Combine(testRoot, "path%PATH%with-expansion-token", "repository"),
            Path.Combine(testRoot, new string('l', 220), "repository")
        };
        try
        {
            File.WriteAllText(
                scriptPath,
                "$received = @($args | Select-Object -Skip 1)\r\n" +
                "[IO.File]::WriteAllText($args[0], (ConvertTo-Json -InputObject $received -Compress))\r\n" +
                "[Console]::Out.WriteLine('native stdout marker')\r\n" +
                "[Console]::Error.WriteLine('native stderr marker')\r\n");
            var arguments = new[]
            {
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                scriptPath,
                outputPath
            }.Concat(expectedArguments).ToArray();
            var startInfo = PostLandingCanaryRunner.BuildFileCaptureStartInfo(
                "powershell.exe",
                arguments,
                testRoot,
                redirectStandardStreams: false);

            Assert.Equal("powershell.exe", startInfo.FileName);
            Assert.Equal(arguments, startInfo.ArgumentList);
            Assert.False(startInfo.RedirectStandardOutput);
            Assert.False(startInfo.RedirectStandardError);
            using var process = WorkerProcessJobs.StartRegisteredWithFileCaptureOrThrow(
                startInfo,
                stdoutPath,
                stderrPath,
                "post-landing-canary-argv-test");
            try
            {
                await process.WaitForExitAsync();

                var stdout = await GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(
                    stdoutPath,
                    captureLimitReached: false);
                var stderr = await GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(
                    stderrPath,
                    captureLimitReached: false);
                Assert.True(
                    process.ExitCode == 0,
                    $"stdout: {stdout}{Environment.NewLine}" +
                    $"stderr: {stderr}");
                Assert.Equal(expectedArguments, JsonSerializer.Deserialize<string[]>(File.ReadAllText(outputPath)));
                Assert.Contains("native stdout marker", stdout, StringComparison.Ordinal);
                Assert.DoesNotContain("native stderr marker", stdout, StringComparison.Ordinal);
                Assert.Contains("native stderr marker", stderr, StringComparison.Ordinal);
                Assert.DoesNotContain("native stdout marker", stderr, StringComparison.Ordinal);
            }
            finally
            {
                WorkerProcessJobs.Release(process.Id);
            }
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [Xunit.Theory(DisplayName = "Windows post-landing capture rejects batch targets with actionable configuration guidance")]
    [InlineData("dotnet.cmd")]
    [InlineData("fake-dotnet.bat")]
    public void WindowsFileCaptureRejectsBatchTargets(string fileName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var targetPath = Path.Combine("C:\\tools with spaces", fileName);
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PostLandingCanaryRunner.BuildFileCaptureStartInfo(
                targetPath,
                ["--info"],
                Environment.CurrentDirectory,
                redirectStandardStreams: false));

        Assert.Contains(targetPath, exception.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetExtension(targetPath), exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MCG_ORCHESTRATOR_DOTNET_PATH", exception.Message, StringComparison.Ordinal);
        Assert.Contains("underlying executable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "Known-green canary ignores unrelated source activity but detects owned dirt")]
    public async Task KnownGreenFixtureRunsThroughFreshBinaryWithoutDirtyingRepository()
    {
        var sourceRoot = FindRepoRoot();
        var testRoot = CreateExternalTestRoot(sourceRoot);
        var repositoryRoot = Path.Combine(testRoot, "repository");
        var logDirectory = Path.Combine(testRoot, "logs");
        var appDllPath = typeof(PostLandingCanaryRunner).Assembly.Location;
        var runtimeConfigPath = Path.ChangeExtension(appDllPath, ".runtimeconfig.json");
        Assert.True(File.Exists(appDllPath), $"Current App assembly was not built: {appDllPath}");
        Assert.True(File.Exists(runtimeConfigPath), $"Current App runtime config was not built: {runtimeConfigPath}");
        CopyDirectory(
            Path.Combine(sourceRoot, "tests", "canary-fixture"),
            Path.Combine(repositoryRoot, "tests", "canary-fixture"));
        RunGit(repositoryRoot, "init", "--quiet");
        RunGit(repositoryRoot, "add", "--all");
        RunGit(
            repositoryRoot,
            "-c", "user.name=MCG Canary Test",
            "-c", "user.email=canary-test@localhost",
            "commit", "--quiet", "-m", "minimal canary repository");
        var landingSha = RunGit(repositoryRoot, "rev-parse", "HEAD").Output.Trim();
        Assert.False(string.IsNullOrWhiteSpace(landingSha));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var dirtySentinel = Path.Combine(repositoryRoot, "operator-owned-uncommitted.sentinel");
        var concurrentSentinel = Path.Combine(repositoryRoot, "unrelated-concurrent.sentinel");
        var resolver = new FixedAppBinaryResolver(
            appDllPath,
            _ => File.WriteAllText(concurrentSentinel, "unrelated source-worktree activity"));
        var occupiedBuildRoot = Path.Combine(testRoot, "foreign-slot-owner");
        var previousIsolatedRoot = Environment.GetEnvironmentVariable(
            DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
        var clock = Stopwatch.StartNew();
        var foreignSlots = new List<DotnetBuildEnvironmentLease>();
        PrivateOwnedRunRootBinding? binding = null;
        try
        {
            Environment.SetEnvironmentVariable(
                DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable,
                occupiedBuildRoot);
            var storageRoot = DotnetBuildEnvironmentManager.CaptureStorageRoot();
            binding = PrivateOwnedRunRootBinding.Bind(
                storageRoot, Path.Combine(occupiedBuildRoot, ".orchestrator"));
            for (var slot = 0; slot < DotnetBuildEnvironmentManager.StableSlotCount; slot++)
            {
                foreignSlots.Add(DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(
                    TimeSpan.Zero, storageRoot: storageRoot));
            }

            Assert.Equal(
                DotnetBuildEnvironmentManager.StableSlotCount,
                foreignSlots.Select(lease => lease.Environment.BuildPermitIndex).Distinct().Count());
            File.WriteAllText(dirtySentinel, "operator-owned uncommitted content");
            var statusBefore = ReadGitStatus(repositoryRoot);
            Assert.Contains(
                Path.GetFileName(dirtySentinel),
                statusBefore,
                StringComparison.Ordinal);
            var outcome = await new PostLandingCanaryRunner(
                    repositoryRoot,
                    logDirectory: logDirectory,
                    applicationBinaryResolver: resolver)
                .RunAsync(
                    new PostLandingCanaryRequest(landingSha!, ["integration-test"]),
                    timeout.Token);
            clock.Stop();
            Console.WriteLine(
                $"PostLandingCanary known-green elapsed={clock.Elapsed.TotalSeconds:F2}s baseline=38.02s");

            Assert.True(outcome.Green, outcome.Detail);
            Assert.DoesNotContain(nameof(DotnetBuildSlotsBusyException), outcome.Detail, StringComparison.Ordinal);
            Assert.Equal("isolated-root", outcome.SlotResolution);
            Assert.True(outcome.ExecutedTestCount > 0);
            Assert.Equal(1, resolver.CallCount);
            Assert.Equal(landingSha, resolver.SourceSha);
            Assert.NotNull(resolver.SourceRoot);
            Assert.False(
                Directory.Exists(resolver.SourceRoot),
                $"Detached canary worktree was not removed: {resolver.SourceRoot}");
            var stdoutLogs = Directory.GetFiles(
                logDirectory,
                $"post-landing-canary-{landingSha}-*.out.log");
            var stderrLogs = Directory.GetFiles(
                logDirectory,
                $"post-landing-canary-{landingSha}-*.err.log");
            Assert.NotEmpty(stdoutLogs);
            Assert.NotEmpty(stderrLogs);
            Assert.Contains(stdoutLogs, path =>
                Path.GetFileName(path).Contains("create-isolated-landing-worktree", StringComparison.Ordinal));
            Assert.Contains(stdoutLogs, path =>
                Path.GetFileName(path).Contains("remove-isolated-landing-worktree", StringComparison.Ordinal));
            var probeStdout = Assert.Single(stdoutLogs.Where(path =>
                Path.GetFileName(path).Contains("run-canary-probe", StringComparison.Ordinal)));
            var resultLine = File.ReadLines(probeStdout).Single(line =>
                line.StartsWith(PostLandingCanaryCommand.ResultPrefix, StringComparison.Ordinal));
            var probe = JsonSerializer.Deserialize<PostLandingCanaryProbeResult>(
                resultLine[PostLandingCanaryCommand.ResultPrefix.Length..],
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var typedProbe = Assert.IsType<PostLandingCanaryProbeResult>(probe);
            Assert.True(typedProbe.Green);
            Assert.Equal("isolated-root", typedProbe.SlotResolution);
            Assert.NotEmpty(Directory.GetFiles(
                logDirectory,
                $"post-landing-canary-{landingSha}-*.trx"));
            var sourceStatusAfter = ReadGitStatus(repositoryRoot)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .ToArray();
            var expectedSourceStatus = statusBefore
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Append($"?? {Path.GetFileName(concurrentSentinel)}")
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(
                expectedSourceStatus,
                sourceStatusAfter.Order(StringComparer.Ordinal).ToArray());

            var ownedMutationResolver = new FixedAppBinaryResolver(
                appDllPath,
                canaryRoot => File.WriteAllText(
                    Path.Combine(canaryRoot, "canary-owned-mutation.sentinel"),
                    "injected canary-owned dirt"));
            var ownedMutation = await Assert.ThrowsAsync<PostLandingCanaryEvaluationException>(() =>
                new PostLandingCanaryRunner(
                        repositoryRoot,
                        logDirectory: Path.Combine(testRoot, "owned-mutation-logs"),
                        applicationBinaryResolver: ownedMutationResolver)
                    .RunAsync(
                        new PostLandingCanaryRequest(landingSha!, ["owned-mutation-control"]),
                        timeout.Token));
            Assert.Contains("canary-owned-mutation.sentinel", ownedMutation.Message, StringComparison.Ordinal);
            Assert.Contains("dirtied", ownedMutation.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try
            {
                foreach (var lease in foreignSlots)
                    lease.Dispose();
            }
            finally
            {
                binding?.Dispose();
                Environment.SetEnvironmentVariable(
                    DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable,
                    previousIsolatedRoot);
                DeleteDirectoryLoudly(testRoot);
                Assert.False(Directory.Exists(testRoot), $"Disposable canary repository cleanup failed: {testRoot}");
            }
        }
    }

    [Xunit.Fact(DisplayName = "A runner process fault preserves SHA-named stdout and stderr logs")]
    public async Task RunnerFaultPreservesShaNamedStdoutAndStderrLogs()
    {
        var repositoryRoot = FindRepoRoot();
        var landingSha = GoalAcceptanceVerifier.ResolveGitText(repositoryRoot, "rev-parse", "HEAD")?.Trim();
        Assert.False(string.IsNullOrWhiteSpace(landingSha));
        var testRoot = Path.Combine(Path.GetTempPath(), "mcg-canary-log-tests", Guid.NewGuid().ToString("N"));
        var logDirectory = Path.Combine(testRoot, "logs");
        var buildCacheRoot = Path.Combine(testRoot, "build");
        Directory.CreateDirectory(testRoot);
        var failingTool = CreateFailingCanaryTool(testRoot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            var runner = new PostLandingCanaryRunner(
                repositoryRoot,
                dotnetPath: failingTool,
                buildCacheRoot: buildCacheRoot,
                logDirectory: logDirectory);

            var exception = await Assert.ThrowsAsync<PostLandingCanaryEvaluationException>(() => runner.RunAsync(
                new PostLandingCanaryRequest(landingSha!, ["integration-test"]),
                timeout.Token));

            var expectedStderr = OperatingSystem.IsWindows()
                ? "not a git command"
                : "induced canary stderr";
            Assert.Contains(expectedStderr, exception.Message, StringComparison.OrdinalIgnoreCase);
            var stdoutLogs = Directory.GetFiles(
                logDirectory,
                $"post-landing-canary-{landingSha}-*.out.log");
            var stderrLogs = Directory.GetFiles(
                logDirectory,
                $"post-landing-canary-{landingSha}-*.err.log");
            Assert.NotEmpty(stdoutLogs);
            Assert.NotEmpty(stderrLogs);
            var stdoutContents = await Task.WhenAll(stdoutLogs.Select(path =>
                GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(path, captureLimitReached: false)));
            var stderrContents = await Task.WhenAll(stderrLogs.Select(path =>
                GoalAcceptanceVerifierCaptureCustody.ReadCapturedFileWithRetryAsync(path, captureLimitReached: false)));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Contains(stdoutContents, content =>
                    content.Contains("induced canary stdout", StringComparison.Ordinal));
            }
            Assert.Contains(stderrContents, content =>
                content.Contains(expectedStderr, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [Xunit.Theory(DisplayName = "Post-landing repository invariant accepts clean unchanged and fast-forwarded main")]
    [InlineData("baseline-sha")]
    [InlineData("other-goal-landing-sha")]
    public void RepositoryInvariantAcceptsCleanUnchangedOrFastForwardedMain(string currentSha)
    {
        var verdict = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            currentSha,
            [],
            [],
            currentIsDescendantOfBaseline: true);

        Assert.True(verdict.Green, verdict.Detail);
        Assert.False(verdict.PreconditionFailure);
        Assert.Contains("Baseline SHA: baseline-sha", verdict.Detail, StringComparison.Ordinal);
        Assert.Contains($"Current SHA: {currentSha}", verdict.Detail, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Post-landing repository invariant rejects history rewrites with diagnosable state")]
    public void RepositoryInvariantRejectsHistoryRewrite()
    {
        var verdict = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            "rewritten-sha",
            [],
            [],
            currentIsDescendantOfBaseline: false);

        Assert.False(verdict.Green);
        Assert.False(verdict.PreconditionFailure);
        Assert.Contains("Baseline SHA: baseline-sha", verdict.Detail, StringComparison.Ordinal);
        Assert.Contains("Current SHA: rewritten-sha", verdict.Detail, StringComparison.Ordinal);
        Assert.Contains("Current is at or ahead of baseline: False", verdict.Detail, StringComparison.Ordinal);
        Assert.Contains("Current dirty paths: <none>", verdict.Detail, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Post-landing repository invariant distinguishes dirty precondition from run dirtiness")]
    public void RepositoryInvariantDistinguishesDirtyPreconditionFromRunDirtiness()
    {
        var precondition = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            "baseline-sha",
            ["operator-note.txt"],
            ["operator-note.txt"],
            currentIsDescendantOfBaseline: true);
        var runDirtiness = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            "other-goal-landing-sha",
            [],
            ["generated-by-canary.txt"],
            currentIsDescendantOfBaseline: true);

        Assert.False(precondition.Green);
        Assert.True(precondition.PreconditionFailure);
        Assert.Contains("operator-note.txt", precondition.Detail, StringComparison.Ordinal);
        Assert.False(runDirtiness.Green);
        Assert.False(runDirtiness.PreconditionFailure);
        Assert.Contains("generated-by-canary.txt", runDirtiness.Detail, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Repository preconditions defer without consuming attempt budget while repository verdicts fail closed")]
    public async Task RepositoryFailureChannelsDriveDistinctCoordinatorDispositions()
    {
        var precondition = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            "baseline-sha",
            ["operator-note.txt"],
            ["operator-note.txt"],
            currentIsDescendantOfBaseline: true);
        var verdict = PostLandingCanaryRepositoryInvariant.Evaluate(
            "baseline-sha",
            "other-goal-landing-sha",
            [],
            ["generated-by-canary.txt"],
            currentIsDescendantOfBaseline: true);
        var preconditionException = PostLandingCanaryRunner.CreateRepositoryFailureException(precondition);
        var verdictException = PostLandingCanaryRunner.CreateRepositoryFailureException(verdict);

        Assert.IsType<PostLandingCanaryPreconditionException>(preconditionException);
        Assert.Equal(
            PostLandingCanaryFaultDisposition.PreconditionFailure,
            PostLandingCanaryFailureClassifier.Classify(preconditionException));
        Assert.IsType<PostLandingCanaryEvaluationException>(verdictException);
        Assert.Equal(
            PostLandingCanaryFaultDisposition.VerdictFailure,
            PostLandingCanaryFailureClassifier.Classify(verdictException));

        using (var preconditionFixture = new CanaryTestFixture())
        {
            var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retryCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var (coordinator, circuit) = preconditionFixture.CreateCoordinator(
                new FakeRunner((_, _) => Interlocked.Increment(ref calls) == 1
                    ? Task.FromException<PostLandingCanaryOutcome>(preconditionException)
                    : Task.FromResult(PostLandingCanaryOutcome.Passed(1, "precondition cleared"))),
                maxAttempts: 1,
                delay: (_, cancellationToken) => releaseRetry.Task.WaitAsync(cancellationToken),
                progress: line =>
                {
                    if (line.Contains("result=passed", StringComparison.Ordinal))
                    {
                        retryCompleted.TrySetResult();
                    }
                });

            Assert.Equal(
                PostLandingCanaryDisposition.Deferred,
                await coordinator.RunAsync(
                    new PostLandingCanaryRequest("sha-precondition", ["engine/precondition"]),
                    CancellationToken.None));
            Assert.Equal(AcceptanceEngineHealth.Healthy, circuit.Read().Health);
            var records = await preconditionFixture.RawStore.ReadByTypeSinceAsync(
                RunEventTypes.PostLandingCanary);
            var deferred = Assert.Single(records.Where(record => record.Operation == "deferred"));
            Assert.Equal("CouldNotEvaluate", deferred.Status);
            Assert.Contains("PostLandingCanaryPreconditionException", deferred.Detail, StringComparison.Ordinal);
            var payload = JsonSerializer.Deserialize<PostLandingCanaryEventPayload>(
                Assert.IsType<string>(deferred.PayloadJson),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var deferredPayload = Assert.IsType<PostLandingCanaryEventPayload>(payload);
            Assert.Equal("precondition-failure", deferredPayload.FailureReason);
            Assert.Equal(0, deferredPayload.AttemptCount);
            Assert.DoesNotContain(records, record => record.Operation == "abandoned");
            Assert.DoesNotContain(records, record => record.Operation == "escalation");
            var operatorItem = Assert.Single(await preconditionFixture.OperatorItems.GetAttentionQueueAsync());
            Assert.Contains("precondition requires operator action", operatorItem.Subject, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("operator-note.txt", operatorItem.Body, StringComparison.Ordinal);

            releaseRetry.TrySetResult();
            await retryCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var completedEvents = await preconditionFixture.Events.ReadForLandingAsync("sha-precondition");
            Assert.Equal(2, calls);
            Assert.Equal(
                [1, 1],
                completedEvents
                    .Where(item => item.Kind == PostLandingCanaryEventKind.Started)
                    .Select(item => item.Payload.AttemptCount));
            Assert.Contains(completedEvents, item =>
                item.Kind == PostLandingCanaryEventKind.Passed && item.Payload.ExecutedTestCount == 1);
            Assert.Empty(await preconditionFixture.OperatorItems.GetAttentionQueueAsync());
        }

        using (var verdictFixture = new CanaryTestFixture())
        {
            var (coordinator, circuit) = verdictFixture.CreateCoordinator(
                new FakeRunner((_, _) => Task.FromException<PostLandingCanaryOutcome>(verdictException)),
                maxAttempts: 1);

            Assert.Equal(
                PostLandingCanaryDisposition.Failed,
                await coordinator.RunAsync(
                    new PostLandingCanaryRequest("sha-verdict", ["engine/verdict"]),
                    CancellationToken.None));
            Assert.Equal(AcceptanceEngineHealth.Unhealthy, circuit.Read().Health);
            var records = await verdictFixture.RawStore.ReadByTypeSinceAsync(
                RunEventTypes.PostLandingCanary);
            Assert.Contains(records, record =>
                record.Operation == "receipt" && record.Status == "Failed");
            Assert.Contains(records, record =>
                record.Operation == "escalation" && record.Status == "CanaryGateFailure");
            Assert.DoesNotContain(records, record => record.Operation == "abandoned");
        }

        using (var unexpectedFixture = new CanaryTestFixture())
        {
            var unexpected = new InvalidOperationException("unexpected deterministic defect");
            var progress = new ConcurrentQueue<string>();
            var (coordinator, _) = unexpectedFixture.CreateCoordinator(
                new FakeRunner((_, _) => Task.FromException<PostLandingCanaryOutcome>(unexpected)),
                maxAttempts: 1,
                progress: progress.Enqueue);

            Assert.Equal(
                PostLandingCanaryDisposition.Abandoned,
                await coordinator.RunAsync(
                    new PostLandingCanaryRequest("sha-unexpected", ["engine/unexpected"]),
                    CancellationToken.None));
            var abandoned = Assert.Single((await unexpectedFixture.RawStore.ReadByTypeSinceAsync(
                    RunEventTypes.PostLandingCanary))
                .Where(record => record.Operation == "abandoned"));
            Assert.Equal("InvalidOperationException: unexpected deterministic defect", abandoned.Detail);
            Assert.Contains(progress, line =>
                line.Contains("reason=unexpected-fault", StringComparison.Ordinal) &&
                line.Contains(
                    "detail=InvalidOperationException: unexpected deterministic defect",
                    StringComparison.Ordinal));
            var payload = JsonSerializer.Deserialize<PostLandingCanaryEventPayload>(
                Assert.IsType<string>(abandoned.PayloadJson),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.Equal("unexpected-fault", Assert.IsType<PostLandingCanaryEventPayload>(payload).FailureReason);
        }
    }

    private static string FindRepoRoot(
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "")
    {
        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot))
            return verifiedRoot;

        var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFilePath) ?? AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mcg.AgentOrchestrator.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string CreateExternalTestRoot(string sourceRoot)
    {
        var root = Path.GetFullPath(Path.Combine(
            Path.GetTempPath(),
            "mcg-post-landing-canary-tests",
            Guid.NewGuid().ToString("N")));
        var normalizedSourceRoot = Path.GetFullPath(sourceRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Assert.False(
            root.StartsWith(normalizedSourceRoot, StringComparison.OrdinalIgnoreCase),
            $"Disposable canary repository must be outside the source repository: {root}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Assert.True(Directory.Exists(source), $"Canary fixture source was not found: {source}");
        foreach (var sourcePath in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destinationPath = Path.Combine(destination, Path.GetRelativePath(source, sourcePath));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath);
        }
    }

    private static void DeleteDirectoryLoudly(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        foreach (var path in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            var directory = new DirectoryInfo(path);
            directory.Attributes &= ~FileAttributes.ReadOnly;
        }

        var rootDirectory = new DirectoryInfo(root);
        rootDirectory.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(root, recursive: true);
    }

    private static GitCli.GitResult RunGit(string workingDirectory, params string[] arguments)
    {
        var result = GitCli.Run(workingDirectory, arguments);
        Assert.True(
            result.Succeeded,
            $"git {string.Join(' ', arguments)} failed ({result.ExitCode}): " +
            $"{result.Output}{Environment.NewLine}{result.Error}");
        return result;
    }

    private string ReadGitStatus(string repositoryRoot) =>
        RunGit(repositoryRoot, "status", "--porcelain", "--untracked-files=all").Output;

    private static string CreateFailingCanaryTool(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            return "git.exe";
        }

        var scriptPath = Path.Combine(root, "fail-canary.sh");
        File.WriteAllText(
            scriptPath,
            "#!/bin/sh\nprintf '%s\\n' 'induced canary stdout'\nprintf '%s\\n' 'induced canary stderr' >&2\nexit 23\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return scriptPath;
    }

    private static void SeedUnrelatedRunEvents(string dbPath, int count)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False;");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO run_events (
                event_id, occurred_at, event_type, goal_id, operation, status, detail, payload_json
            ) VALUES (
                $event_id, $occurred_at, $event_type, NULL, 'tick', 'Completed', NULL, NULL
            )
            """;
        var eventId = command.Parameters.Add("$event_id", SqliteType.Text);
        command.Parameters.AddWithValue("$occurred_at", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$event_type", RunEventTypes.ConductorTick);
        command.Prepare();
        for (var index = 0; index < count; index++)
        {
            eventId.Value = $"scale-{index:D6}";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static (int ExitCode, PostLandingCanaryProbeResult Probe) RunCanaryCommand(
        FakeAcceptanceVerifier verifier,
        int executedTestCount,
        IReadOnlyList<string>? args = null,
        long? expectedBudget = null)
    {
        var exitCode = -1;
        var executionOwner = new FakeAcceptanceExecutionOwner();
        var output = CaptureConsole(() =>
            exitCode = PostLandingCanaryCommand.Run(
                args ?? [PostLandingCanaryCommand.SubcommandName, "fixture-root"],
                verifier,
                _ => executedTestCount,
                (worktreePath, options) =>
                {
                    Assert.Equal("fixture-root", worktreePath);
                    Assert.Equal(expectedBudget, options.TreeOutputStoreMaxBytes);
                    return executionOwner;
                }));
        Assert.Same(executionOwner, verifier.ExecutionOwner);
        Assert.True(executionOwner.Disposed);
        var resultLine = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Single(line => line.StartsWith(PostLandingCanaryCommand.ResultPrefix, StringComparison.Ordinal));
        var probe = JsonSerializer.Deserialize<PostLandingCanaryProbeResult>(
            resultLine[PostLandingCanaryCommand.ResultPrefix.Length..],
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return (exitCode, Assert.IsType<PostLandingCanaryProbeResult>(probe));
    }

    private sealed class FakeRunner(
        Func<PostLandingCanaryRequest, CancellationToken, Task<PostLandingCanaryOutcome>> run)
        : IPostLandingCanaryRunner
    {
        public Task<PostLandingCanaryOutcome> RunAsync(
            PostLandingCanaryRequest request,
            CancellationToken cancellationToken) =>
            run(request, cancellationToken);
    }

    private sealed class FixedAppBinaryResolver(string appDllPath, Action<string>? onResolve = null)
        : IPostLandingCanaryApplicationBinaryResolver
    {
        internal int CallCount { get; private set; }
        internal string? SourceRoot { get; private set; }
        internal string? SourceSha { get; private set; }

        public Task<string> ResolveAsync(
            string sourceRoot,
            string sourceSha,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            SourceRoot = sourceRoot;
            SourceSha = sourceSha;
            onResolve?.Invoke(sourceRoot);
            return Task.FromResult(appDllPath);
        }
    }

    private sealed class FakeAcceptanceVerifier(AcceptanceVerificationResult result)
        : IGoalAcceptanceVerifier
    {
        internal string? WorktreePath { get; private set; }
        internal IReadOnlyList<string>? ChangedFiles { get; private set; }
        internal IAcceptanceAttemptExecutionOwner? ExecutionOwner { get; private set; }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex,
            DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            WorktreePath = worktreePath;
            ChangedFiles = changedFiles;
            ExecutionOwner = executionOwner;
            return Task.FromResult(result);
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            string request,
            IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null,
            bool runBaselineArm = false) =>
            throw new NotSupportedException();
    }

    private sealed class FakeAcceptanceExecutionOwner : IAcceptanceAttemptExecutionOwner
    {
        internal bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ToggleAcceptanceEngineStateReader(PostLandingCanaryEventStore inner)
        : IAcceptanceEngineStateReader
    {
        internal bool Throws { get; set; }
        internal bool PendsUntilCancelled { get; set; }
        internal int FailuresRemaining { get; set; }
        internal int Attempts { get; private set; }

        public Task<IReadOnlyList<PostLandingCanaryEvent>> ReadProjectionEventsAsync(
            CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (PendsUntilCancelled)
            {
                var completion = new TaskCompletionSource<IReadOnlyList<PostLandingCanaryEvent>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
                return completion.Task;
            }

            if (Throws || FailuresRemaining > 0)
            {
                FailuresRemaining = Math.Max(0, FailuresRemaining - 1);
                return Task.FromException<IReadOnlyList<PostLandingCanaryEvent>>(
                    new InvalidOperationException("simulated SQLite lock"));
            }

            return inner.ReadProjectionEventsAsync(cancellationToken);
        }
    }

    private sealed class CanaryTestFixture : IDisposable
    {
        private readonly string _root;
        private readonly int _timeoutSeconds;
        private readonly PostLandingCanaryEventStore _events;

        internal CanaryTestFixture(int timeoutSeconds = 10)
        {
            _timeoutSeconds = timeoutSeconds;
            _root = Path.Combine(Path.GetTempPath(), "mcg-canary-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            var dbPath = OrchestratorWorkspace.ForDirectory(_root).RunEventStorePath;
            RawStore = new SqliteRunEventStore(dbPath);
            _events = new PostLandingCanaryEventStore(RawStore, dbPath);
            OperatorItems = CollaborationItemStore.ForDirectory(
                OrchestratorWorkspace.ForDirectory(_root).OrchestratorDirectory);
        }

        internal SqliteRunEventStore RawStore { get; }
        internal CollaborationItemStore OperatorItems { get; }
        internal PostLandingCanaryEventStore Events => _events;
        internal string Root => _root;
        internal string DbPath => OrchestratorWorkspace.ForDirectory(_root).RunEventStorePath;

        internal (PostLandingCanaryCoordinator Coordinator, AcceptanceEngineCircuitBreaker Circuit)
            CreateCoordinator(
                IPostLandingCanaryRunner runner,
                int maxAttempts = PostLandingCanaryConfiguration.DefaultMaxAttempts,
                Func<DateTimeOffset>? utcNow = null,
                Func<TimeSpan, CancellationToken, Task>? delay = null,
                Action<string>? progress = null,
                TimeSpan? stateReadTotalBudget = null,
                Func<TimeSpan, CancellationToken, Task>? leaseRetryWait = null)
        {
            var circuit = new AcceptanceEngineCircuitBreaker(
                _events,
                OperatorItems,
                stateReadTotalBudget: stateReadTotalBudget ?? Timeout.InfiniteTimeSpan);
            return (
                new PostLandingCanaryCoordinator(
                    new PostLandingCanaryConfiguration(
                        true,
                        _timeoutSeconds,
                        [],
                        maxAttempts,
                        [1, 1, 1]),
                    runner,
                    _events,
                    circuit,
                    OperatorItems,
                    utcNow: utcNow,
                    delay: delay,
                    progress: progress,
                    leaseRetryWait: leaseRetryWait),
                circuit);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
            }
        }
    }
}
