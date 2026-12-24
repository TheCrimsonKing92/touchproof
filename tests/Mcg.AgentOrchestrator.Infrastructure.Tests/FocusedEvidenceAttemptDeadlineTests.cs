using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static CheckDeclaredFocusedEvidenceProjectTests;
using static ConductorDriverSharedHelpers;

public sealed class FocusedEvidenceAttemptDeadlineTests
{
    private const string TimeoutCheck = "acceptance-check-timeout: focused-evidence-overdue";

    [Fact]
    public void BoundUsesLargestPersistedCheckTimeoutAndIgnoresGeneration()
    {
        var settings = AcceptanceGateEngineSettings.Parse(Manifest.Replace(
            "\"checks\":", "\"engine\": { \"timeouts\": { \"defaultMinutes\": 10 } }, \"checks\":", StringComparison.Ordinal));
        const string core = "NetHealth.Core.Tests: FullyQualifiedName~HealthProbeTests";
        const string app = "NetHealth.App.Tests: FullyQualifiedName~HealthProbeTests";
        using var fixture = new Fixture();
        using var mixed = new Fixture();
        foreach (var root in new[] { fixture.Root, mixed.Root })
        {
            foreach (var project in new[] { CoreProject, AppProject })
            {
                var projectPath = Path.Combine(root, project);
                var projectDirectory = Path.GetDirectoryName(projectPath)!;
                Directory.CreateDirectory(projectDirectory);
                File.WriteAllText(projectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");
                File.WriteAllText(Path.Combine(projectDirectory, "HealthProbeTests.cs"), "public class HealthProbeTests { }");
            }
        }
        var attempt = fixture.Launch(core, settings);
        var bound = TimeSpan.FromSeconds(1505);
        Assert.Equal(600d, attempt.FocusedEvidenceDeadlineCheckTimeoutSeconds);
        Assert.Equal(300d, attempt.FocusedEvidenceDeadlineGraceSeconds);
        Assert.Equal(5d, attempt.FocusedEvidenceDeadlineCleanupMarginSeconds);
        Assert.Equal(bound, FocusedEvidenceAttemptDeadline.BoundFor(attempt));
        Assert.False(FocusedEvidenceAttemptDeadline.IsOverdue(attempt, attempt.StartedAt + bound, out _, out _));

        var longer = mixed.Launch($"{core};{app}", settings);
        Assert.Equal(1020d, longer.FocusedEvidenceDeadlineCheckTimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(2345), FocusedEvidenceAttemptDeadline.BoundFor(longer));
        var adopted = attempt with { ConductorGenerationId = 300, AdoptedByGenerationId = 400 };
        Assert.True(FocusedEvidenceAttemptDeadline.IsOverdue(
            adopted, attempt.StartedAt + bound + TimeSpan.FromSeconds(1), out var elapsed, out var adoptedBound));
        Assert.Equal(bound, adoptedBound);
        Assert.Equal(TimeSpan.FromSeconds(1506), elapsed);
    }

    [Fact]
    public void OverdueForeignGenerationHolderIsCancelledThroughItsLease()
    {
        using var fixture = new Fixture();
        var attempt = fixture.Launch();
        var binding = AcceptanceHolderBinding.For(attempt);
        Assert.Equal(fixture.LaunchGeneration, fixture.Lease.Read(binding).Generation);
        Assert.Equal("Claimed", fixture.Lease.Read(binding).Phase);
        fixture.Now = attempt.StartedAt.AddSeconds(1506);

        var decision = fixture.Observe(attempt);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, decision.Kind);
        Assert.Equal(binding.JobName, Assert.Single(fixture.CancelledJobs));
        var lease = fixture.Lease.Read(binding);
        Assert.Equal("Cancelled", lease.Phase);
        Assert.Equal(fixture.ObserverGeneration, lease.Receipts.Last().Generation);
        var persisted = fixture.ReadAttempt();
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, persisted.Outcome);
        Assert.StartsWith("focused-evidence-overdue elapsed=25m6s bound=25m5s", persisted.Detail);
        Assert.Null(persisted.ReconciledAt);
        Assert.Equal("1", File.ReadAllText(attempt.ExitCodePath));
    }

    [Fact]
    public void YoungerForeignGenerationHolderRemainsRunning()
    {
        using var fixture = new Fixture();
        var attempt = fixture.Launch();
        fixture.Now = attempt.StartedAt.AddSeconds(1504);

        var decision = fixture.Observe(attempt);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, decision.Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, fixture.ReadAttempt().Outcome);
        Assert.Empty(fixture.CancelledJobs);
        Assert.False(File.Exists(attempt.ExitCodePath));
        Assert.False(File.Exists(attempt.ResultPath));
    }

    [Theory]
    [InlineData("batch", true, null)]
    [InlineData("batch-baseline-arm", false, null)]
    [InlineData("batch", false, FindingEvidenceNegativeControl.RevertSrc)]
    public void MultiArmHolderReceivesTheFullBudgetForBothArms(string batchId, bool runBaselineArm,
        FindingEvidenceNegativeControl? negativeControl)
    {
        using var fixture = new Fixture();
        var attempt = fixture.Launch(requestContext: new("round", batchId, [],
            RunBaselineArm: runBaselineArm, NegativeControl: negativeControl));
        fixture.Now = attempt.StartedAt.AddSeconds(1506);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, fixture.Observe(attempt).Kind);
        Assert.Empty(fixture.CancelledJobs);
        Assert.Equal(TimeSpan.FromSeconds(3010), FocusedEvidenceAttemptDeadline.BoundFor(fixture.ReadAttempt()));
        Assert.False(File.Exists(attempt.ExitCodePath));

        fixture.Now = attempt.StartedAt.AddSeconds(3010);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, fixture.Observe(attempt).Kind);

        fixture.Now = attempt.StartedAt.AddSeconds(3011);
        var overdue = fixture.Observe(attempt);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, overdue.Kind);
        Assert.Equal(AcceptanceHolderBinding.For(attempt).JobName, Assert.Single(fixture.CancelledJobs));
        Assert.StartsWith("focused-evidence-overdue elapsed=50m11s bound=50m10s", overdue.Attempt.Detail);
        Assert.Equal("1", File.ReadAllText(attempt.ExitCodePath));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void PublishedArtifactTakesPrecedenceOverOverdueCancellation(bool publishResult, bool publishExit)
    {
        using var fixture = new Fixture();
        var attempt = fixture.Launch();
        if (publishResult)
        {
            var artifact = new ConductorParallelAcceptanceRunArtifact("focused-evidence", null, null, null, null,
                null, attempt.BranchHeadSha, attempt.MainHeadSha, null, null,
                FocusedEvidence: PassingPreReviewEvidence(attempt.FocusedEvidenceRequest!));
            File.WriteAllText(attempt.ResultPath, JsonSerializer.Serialize(artifact, Fixture.Json));
        }
        if (publishExit)
            File.WriteAllText(attempt.ExitCodePath, "0");
        fixture.HolderExited = true;
        fixture.Now = attempt.StartedAt.AddHours(1);

        var decision = fixture.Observe(attempt);

        if (publishResult)
        {
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
            Assert.True(decision.Run?.FocusedEvidence?.Passed);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, fixture.ReadAttempt().Outcome);
        }
        else
        {
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, decision.Kind);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.ProcessDied, fixture.ReadAttempt().Outcome);
        }
        Assert.Equal("Released", fixture.Lease.Read(AcceptanceHolderBinding.For(attempt)).Phase);
        Assert.Empty(fixture.CancelledJobs);
        Assert.False(fixture.ReadAttempt().Detail?.StartsWith("focused-evidence-overdue", StringComparison.Ordinal) == true);
        if (publishExit)
            Assert.Equal("0", File.ReadAllText(attempt.ExitCodePath));
    }

    [Fact]
    public void LegacyDeadlineUsesFixedEngineDefaults()
    {
        using var fixture = new Fixture();
        var legacy = fixture.Launch() with
        {
            FocusedEvidenceDeadlineCheckTimeoutSeconds = null,
            FocusedEvidenceDeadlineGraceSeconds = null,
            FocusedEvidenceDeadlineCleanupMarginSeconds = null
        };
        File.WriteAllText(legacy.MetadataPath, JsonSerializer.Serialize(legacy, Fixture.Json));
        fixture.Now = legacy.StartedAt.AddSeconds(3306);

        var decision = fixture.Observe(legacy);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, decision.Kind);
        Assert.StartsWith("focused-evidence-overdue elapsed=55m6s bound=55m5s", decision.Attempt.Detail);
        Assert.Single(fixture.CancelledJobs);
    }

    [Fact]
    public void BusyWriterRetriesSettlementAfterTheLeaseStopsTheHolder()
    {
        using var fixture = new Fixture();
        var attempt = fixture.Launch();
        fixture.Now = attempt.StartedAt.AddSeconds(1506);
        fixture.WriterAvailable = false;

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running, fixture.Observe(attempt).Kind);
        Assert.Equal("Cancelled", fixture.Lease.Read(AcceptanceHolderBinding.For(attempt)).Phase);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, fixture.ReadAttempt().Outcome);
        Assert.False(File.Exists(attempt.ExitCodePath));

        fixture.WriterAvailable = true;
        Assert.Empty(fixture.Launcher.GetCapacityReservingAttempts([fixture.Goal.Id.Value]));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, fixture.Observe(attempt).Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, fixture.ReadAttempt().Outcome);
        Assert.Equal("1", File.ReadAllText(attempt.ExitCodePath));
        Assert.Single(fixture.CancelledJobs);
    }

    [Fact]
    public void DriverRoutesOverduePreReviewAttemptThroughTheSelectionTimeout()
    {
        using var fixture = new Fixture();
        var config = RemoteLaneExecutorConfiguration.ResolveStorePath(fixture.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, """{"executors":[],"lanes":[],"focusedEvidence":{"graceSeconds":37}}""");
        var reviewer = fixture.Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        foreach (var task in fixture.Goal.Tasks.TakeWhile(task => task.Id != reviewer.Id))
            PassVerification(fixture.Kernel, fixture.Goal, task);
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getPreReviewEvidenceContext: _ => FocusedPreReviewContext(fixture.Candidate.BranchHeadSha!),
            getFindingEvidenceEngineSettings: _ => Fixture.Settings,
            runFocusedEvidence: (_, _) => throw new InvalidOperationException("The fake holder owns execution."),
            dispatchAndStart: _ => throw new InvalidOperationException("A timeout must hold Reviewer dispatch."),
            recordPreReviewEvidence: (goalId, taskId, receipt) => fixture.Kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
            focusedEvidenceAttemptCoordinator: fixture.Launcher,
            executionDirectory: fixture.Root);

        var started = Assert.IsType<ConductorAdvanceOutcome.Held>(
            driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.StartsWith("PRE_REVIEW_FOCUSED_EVIDENCE_RUNNING", started.Reason);
        var attempt = fixture.ReadAttempt();
        Assert.Equal(37d, attempt.FocusedEvidenceDeadlineGraceSeconds);
        using var claim = fixture.Claim(attempt);
        File.WriteAllText(config, """{"executors":[],"lanes":[],"focusedEvidence":{"graceSeconds":300}}""");
        fixture.Now = attempt.StartedAt.AddSeconds(1243);

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(
            driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);

        Assert.StartsWith("Pre-review focused evidence hit its time budget", held.Reason);
        Assert.Contains(TimeoutCheck, held.Reason);
        var receipt = Assert.IsType<PreReviewEvidenceReceipt>(reviewer.PreReviewEvidenceReceipt);
        Assert.Equal(PreReviewEvidenceDisposition.Red, receipt.Disposition);
        Assert.Equal(TimeoutCheck, Assert.Single(receipt.EvidenceTimeoutChecks!));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, fixture.ReadAttempt().Outcome);
        Assert.NotNull(fixture.ReadAttempt().ReconciledAt);
        Assert.Equal(AcceptanceHolderBinding.For(attempt).JobName, Assert.Single(fixture.CancelledJobs));
        Assert.Equal(1, fixture.Launches);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly DateTimeOffset Start = new(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
        private static readonly SpawnProcessIdentity Holder = new(222, Start, @"C:\fake-dotnet.exe");
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        internal static readonly AcceptanceGateEngineSettings Settings = new() { Timeouts = new() { DefaultMinutes = 10 } };
        internal readonly string Root = ConductorDriverTests.CreateTempDirectory();
        internal readonly SpawnProcessIdentity LaunchGeneration = new(111, Start, Holder.ImagePath);
        internal readonly SpawnProcessIdentity ObserverGeneration = new(333, Start, Holder.ImagePath);
        internal readonly List<string> CancelledJobs = [];
        internal readonly AcceptanceHolderLease Lease;
        internal readonly ConductorParallelAcceptanceAttemptCoordinator Launcher;
        private readonly ConductorParallelAcceptanceAttemptCoordinator _observer;
        internal readonly AgentOrchestratorKernel Kernel;
        internal readonly Goal Goal;
        internal readonly ConductorParallelAcceptanceCandidate Candidate;
        internal DateTimeOffset Now = Start;
        internal bool HolderExited;
        internal bool WriterAvailable = true;
        internal int Launches;

        internal Fixture()
        {
            (Kernel, Goal) = SoftwareGoal();
            Candidate = ConductorParallelAcceptanceCandidate.Create(Goal, 0, [], "candidate");
            Lease = new AcceptanceHolderLease(utcNow: () => Now,
                classify: identity => identity == LaunchGeneration || identity == Holder && HolderExited
                    ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch,
                job: (name, _, _, cancel) =>
                {
                    if (cancel)
                    {
                        CancelledJobs.Add(name);
                        HolderExited = true;
                    }
                    return new(!HolderExited, HolderExited, "fixture-job");
                }, attach: _ => new WriterLease());
            Launcher = CreateCoordinator(LaunchGeneration);
            _observer = CreateCoordinator(ObserverGeneration);
        }

        private ConductorParallelAcceptanceAttemptCoordinator CreateCoordinator(SpawnProcessIdentity generation) =>
            new(Path.Combine(Root, "attempts"), "main", utcNow: () => Now, executionDirectory: Root,
                isProcessAlive: _ => !HolderExited, holderLease: Lease, generationIdentity: generation,
                conductorGenerationId: generation.ProcessId,
                launchOwnedProcess: _ =>
                {
                    Launches++;
                    return new(Holder.ProcessId, Holder.StartedAt, Holder.ImagePath);
                }, tryAcquireAttemptWriterLease: (_, _) => WriterAvailable ? new WriterLease() : null);

        internal ConductorParallelAcceptanceAttempt Launch(string? request = null, AcceptanceGateEngineSettings? settings = null,
            ConductorFocusedEvidenceRequestContext? requestContext = null)
        {
            var decision = Launcher.EvaluateFocusedEvidence(Candidate, ConductorAutonomyPolicy.Permissive,
                request ?? FocusedPreReviewContext(Candidate.BranchHeadSha!).FocusedRequest!,
                (_, _, _, _) => throw new InvalidOperationException("The fake holder owns execution."),
                (requestContext ?? new("round", "batch", [])) with { DeadlineEngineSettings = settings ?? Settings });
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, decision.Kind);
            var attempt = ReadAttempt();
            using (Claim(attempt)) { }
            return attempt;
        }

        internal IDisposable Claim(ConductorParallelAcceptanceAttempt attempt) =>
            Lease.Claim(AcceptanceHolderBinding.For(attempt), Holder);

        internal ConductorParallelAcceptanceAttemptDecision Observe(ConductorParallelAcceptanceAttempt attempt) =>
            _observer.ObserveExistingAttempt(attempt, Candidate);

        internal ConductorParallelAcceptanceAttempt ReadAttempt() =>
            Assert.IsType<ConductorParallelAcceptanceAttempt>(Launcher.TryReadLatest(Goal.Id.Value));

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private sealed class WriterLease : IDisposable
        {
            public void Dispose() { }
        }
    }
}
