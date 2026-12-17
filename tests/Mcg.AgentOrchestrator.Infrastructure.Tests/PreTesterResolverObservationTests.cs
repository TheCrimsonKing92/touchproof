using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.PreTesterReverseDependencyObservation;

[Xunit.Collection("IsolatedProcessSpawningShardF")]
public sealed class PreTesterResolverObservationTests(ITestOutputHelper output)
{
    internal static readonly DateTimeOffset Start = new(2026, 11, 23, 0, 0, 0, TimeSpan.Zero);
    internal static readonly Boundary BeforeTester = new("goal", "tester", "source-under-test");

    [Fact]
    public void PolicyRoundTripsOneWindowAndDefaultsToDisabled()
    {
        var policy = ConductorAutonomyPolicy.Conservative;
        var id = Guid.NewGuid();
        var json = (policy with { PreTesterResolverObservationWindowId = id }).ToJson();
        Assert.Equal(id, ConductorAutonomyPolicy.ParseJson(json).PreTesterResolverObservationWindowId);
        Assert.Null(ConductorAutonomyPolicy.ParseJson(policy.ToJson()).PreTesterResolverObservationWindowId);
        Assert.Null(ConductorAutonomyPolicy.ParseJson(json.Replace($"\"{id:D}\"", "null"))
            .PreTesterResolverObservationWindowId);
        Assert.Throws<FormatException>(() => ConductorAutonomyPolicy.ParseJson(
            json.Replace(id.ToString("D"), "../invalid")));
    }

    [Fact]
    public void FreshWindowRequiresSingleUseGrantFromLiveSupervisorParent()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        using var staged = new StagedProducerRevision();
        var supervisor = AcquireSupervisor(workspace);
        var args = ChildArguments(workspace, out var artifactPath);
        var directory = Path.Combine(workspace.OrchestratorDirectory, "pretester-resolver-observation");
        int? ReadParent(int _) => supervisor.Self.ProcessId;

        Assert.Null(CliConductLoopStartup.CreateResolverObservation(args, false, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.False(Directory.Exists(directory));

        using var grant = ConductorResolverObservationLaunch.Authorize(artifactPath, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint: null);
        Assert.Null(CliConductLoopStartup.CreateResolverObservation(["conduct", "--loop"], false, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.Null(CliConductLoopStartup.CreateResolverObservation(args, true, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.Null(CliConductLoopStartup.CreateResolverObservation(args, false, workspace, _ => null, staged.AppOutputDirectory));
        using var window = Assert.IsType<PreTesterResolverObservationWindow>(
            CliConductLoopStartup.CreateResolverObservation(args, false, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.Null(CliConductLoopStartup.CreateResolverObservation(args, false, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.Null(window.BeginTick(null, () => throw new InvalidOperationException("Disabled policy read the clock.")));
        Assert.False(Directory.Exists(directory));

        var id = Guid.NewGuid();
        using var tick = Assert.IsType<Tick>(window.BeginTick(id, () => Start));
        tick.Complete();
        Assert.NotNull(window.CloseForRenewal(() => Start.AddHours(1)));
        var header = JsonSerializer.Deserialize<WindowHeader>(File.ReadLines(CorpusPath(directory, id)).First())!;
        Assert.Equal(supervisor.Self, header.Producer.Supervisor);
    }

    [Fact]
    public void FirstAdoptionWithoutGrantReportsRequestUntilVerifiedChildLaunch()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        using var staged = new StagedProducerRevision();
        var supervisor = AcquireSupervisor(workspace);
        var windowId = Guid.NewGuid();
        var policyPath = Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json");
        var corpus = CorpusPath(Path.Combine(workspace.OrchestratorDirectory, "pretester-resolver-observation"), windowId);
        int? ReadParent(int _) => supervisor.Self.ProcessId;

        // The legacy supervisor launches the adopted build without a grant. The child
        // retains this startup result when the supervisory lease moves to the new build.
        var inheritedArgs = ChildArguments(workspace, out _);
        var inherited = CliConductLoopStartup.CreateResolverObservation(
            inheritedArgs, false, workspace, ReadParent, staged.AppOutputDirectory);
        Assert.Null(inherited);
        var inheritedLog = RunWithPolicyReload(inherited, "inherited");
        Assert.Contains($"pid={Environment.ProcessId} resolverObservationLaunch=unverified", inheritedLog, StringComparison.Ordinal);
        Assert.Contains("POLICY_RELOAD ", inheritedLog, StringComparison.Ordinal);
        var warning = $"window={windowId:D} message=pretester-resolver-launch-unverified";
        Assert.Contains(warning, inheritedLog, StringComparison.Ordinal);
        Assert.False(File.Exists(corpus));

        var successorArgs = ChildArguments(workspace, out var successorArtifact);
        using var grant = ConductorResolverObservationLaunch.Authorize(successorArtifact, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint: null);
        var successor = Assert.IsType<PreTesterResolverObservationWindow>(
            CliConductLoopStartup.CreateResolverObservation(successorArgs, false, workspace, ReadParent, staged.AppOutputDirectory));
        var successorLog = RunWithPolicyReload(successor, "successor");
        Assert.Contains($"pid={Environment.ProcessId} resolverObservationLaunch=verified", successorLog, StringComparison.Ordinal);
        Assert.Contains("POLICY_RELOAD ", successorLog, StringComparison.Ordinal);
        Assert.DoesNotContain(warning, successorLog, StringComparison.Ordinal);
        var header = JsonSerializer.Deserialize<WindowHeader>(File.ReadLines(corpus).First())!;
        Assert.Equal(windowId, header.WindowId);
        Assert.Equal(supervisor.Self, header.Producer.Supervisor);

        string RunWithPolicyReload(PreTesterResolverObservationWindow? observation, string child)
        {
            var policy = ConductorAutonomyPolicy.Conservative;
            File.WriteAllText(policyPath, policy.ToJson());
            var initial = CliCommandHandlers.ResolveConductorPolicy(null, workspace.OrchestratorDirectory);
            var driver = ConductorDriverTests.MakeDriver(executionDirectory: fixture.Root);
            driver.PreTesterResolverObservation = observation;
            var logPath = Path.Combine(fixture.Root, child, ConductEventLogWriter.CurrentFileName);
            var sleeps = 0;
            var result = new ConductorBatchLoop(utcNow: () => Start,
                conductEventLogWriter: new ConductEventLogWriter(logPath)).Run(
                new AgentOrchestratorKernel(), driver, initial.Policy, workspace.ConductorStopFilePath,
                watchInterval: TimeSpan.FromMinutes(1), keepAliveWhenIdle: true, sleepFunc: _ =>
                {
                    if (sleeps++ != 0) return true;
                    File.WriteAllText(policyPath, (policy with { PreTesterResolverObservationWindowId = windowId }).ToJson());
                    return false;
                },
                policySource: initial.Source,
                reloadPolicy: () => CliCommandHandlers.ResolveConductorPolicy(null, workspace.OrchestratorDirectory));

            Assert.Equal("stop-while-idle", result.StopReason);
            Assert.Equal(2, sleeps);
            return File.ReadAllText(logPath);
        }
    }

    [Fact]
    public void ChildArgumentsAndMatchingCorpusCannotAuthorizeContinuation()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        using var staged = new StagedProducerRevision();
        var supervisor = AcquireSupervisor(workspace);
        int? ReadParent(int _) => supervisor.Self.ProcessId;
        var id = Guid.NewGuid();
        var directory = Path.Combine(workspace.OrchestratorDirectory, "pretester-resolver-observation");
        var path = CorpusPath(directory, id);
        string checkpoint;
        var firstArgs = ChildArguments(workspace, out var firstArtifact);
        using (ConductorResolverObservationLaunch.Authorize(firstArtifact, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint: null))
        using (var first = Assert.IsType<PreTesterResolverObservationWindow>(
            CliConductLoopStartup.CreateResolverObservation(firstArgs, false, workspace, ReadParent, staged.AppOutputDirectory)))
        {
            using var tick = Assert.IsType<Tick>(first.BeginTick(id, () => Start));
            tick.Complete();
            checkpoint = Assert.IsType<string>(first.CloseForRenewal(() => Start.AddHours(1)));
        }
        var originalHash = Sha256(path);
        var args = ChildArguments(workspace, out var artifactPath, checkpoint);

        Assert.Null(CliConductLoopStartup.CreateResolverObservation(args, false, workspace, ReadParent, staged.AppOutputDirectory));
        Assert.Equal(originalHash, Sha256(path));
        Assert.False(File.Exists(path + ".receipt.json"));

        using var grant = ConductorResolverObservationLaunch.Authorize(artifactPath, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint);
        using var child = Assert.IsType<PreTesterResolverObservationWindow>(
            CliConductLoopStartup.CreateResolverObservation(args, false, workspace, ReadParent, staged.AppOutputDirectory));
        using var resumed = Assert.IsType<Tick>(child.BeginTick(id, () => Start.AddHours(2)));
        resumed.Complete();
        Assert.NotNull(child.CloseForRenewal(() => Start.AddHours(3)));
        var session = JsonSerializer.Deserialize<SessionStart>(File.ReadLines(path).ElementAt(3))!;
        Assert.Equal(supervisor.Self, session.Producer.Supervisor);
        Assert.NotEqual(session.PreviousSessionId, session.Producer.SessionId);
    }

    [Fact]
    public void VerifiedSuccessorCannotQualifyWindowStartedWithoutSupervisorProvenance()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        using var staged = new StagedProducerRevision();
        var supervisor = AcquireSupervisor(workspace);
        var id = Guid.NewGuid();
        var directory = Path.Combine(workspace.OrchestratorDirectory, "pretester-resolver-observation");
        var path = CorpusPath(directory, id);
        using var first = Window(directory);
        using var tick = Assert.IsType<Tick>(first.BeginTick(id, () => Start));
        tick.Complete();
        var checkpoint = Assert.IsType<string>(first.CloseForRenewal(() => Start.AddHours(1)));
        var originalHash = Sha256(path);
        var args = ChildArguments(workspace, out var artifactPath, checkpoint);
        using var grant = ConductorResolverObservationLaunch.Authorize(artifactPath, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint);
        using var successor = Assert.IsType<PreTesterResolverObservationWindow>(
            CliConductLoopStartup.CreateResolverObservation(
                args, false, workspace, _ => supervisor.Self.ProcessId, staged.AppOutputDirectory));

        Assert.Null(successor.BeginTick(id, () => Start.AddHours(2)));
        Assert.Equal(originalHash, Sha256(path));
        Assert.False(File.Exists(path + ".receipt.json"));
    }

    [Fact]
    public void RecordsOrderedResolverInputsAndLeavesSelectionDiagnosticsAndCostUnchanged()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        fixture.Test("SecondTests", "AppContract");
        var id = Guid.NewGuid();
        var now = Start;
        using var window = Window(fixture.Root);
        using var tick = Assert.IsType<Tick>(window.BeginTick(id, () => now));
        var first = new[] { "SecondTests", "ConsumerTests", "SecondTests" };
        var rejected = new[] { "ConsumerTests", "SecondTests" };
        var unresolved = new[] { "UnknownTests", "SecondTests" };
        foreach (var (names, run) in new[] { (first, true), (first, true), (rejected, false), (unresolved, true) })
        {
            var disabled = Select(null);
            var enabled = Select(tick);
            Assert.Equal(disabled.Selections, enabled.Selections);
            Assert.Equal(disabled.Provenance, enabled.Provenance);
            Assert.Equal(disabled.Lines, enabled.Lines);

            (FindingEvidenceSelection[] Selections, PreTesterChangedFileGuardClasses.Provenance[] Provenance,
                string[] Lines) Select(Tick? recorder)
            {
                var lines = new List<string>();
                var (selections, provenance) = PreTesterReverseDependencySelections.Select(fixture.Root,
                    [PreTesterReverseDependencySelectionFixture.Source], lines.Add,
                    (_, _) => new(true, names), _ => new(run, "fixture-cost"), recorder, BeforeTester);
                return (selections.ToArray(), provenance.ToArray(), lines.ToArray());
            }
        }

        tick.Complete();
        now += Duration;
        Assert.Null(window.BeginTick(id, () => now));
        var path = CorpusPath(fixture.Root, id);
        var seal = Receipt(path);
        var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
        Assert.Equal("complete", seal.Status);
        Assert.Equal([1, 2, 3, 4], corpus.Cases.Select(row => row.Invocation.Ordinal));
        Assert.Equal(first, corpus.Cases[0].Invocation.Names);
        Assert.Equal(first, corpus.Cases[1].Invocation.Names);
        Assert.Equal(2, corpus.Manifest.Workloads[0].Count);
        Assert.Equal(BeforeTester, corpus.Cases[0].Invocation.Boundary);
        Assert.Equal(false, corpus.Cases[2].Invocation.Cost?.Run);
        Assert.Equal("UnknownTests", corpus.Cases[3].Invocation.UnresolvedName);
        Assert.Contains("SecondTests", corpus.Cases[0].Invocation.Inventory);
        Assert.Equal(Start, corpus.Header.Started);
        Assert.Equal(Start + Duration, corpus.Header.Deadline);
    }

    [Fact]
    public void OnlyCompleteInBoundsTicksArePublishedInEntryOrder()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var id = Guid.NewGuid();
        var now = Start;
        using var window = Window(fixture.Root);
        using (var tick = Assert.IsType<Tick>(window.BeginTick(id, () => now)))
        {
            var first = tick.Enter()!.Value;
            var second = tick.Enter()!.Value;
            Record(tick, second, ["B"]);
            Record(tick, first, ["A"]);
            tick.Complete();
        }
        now = Start + Duration - TimeSpan.FromSeconds(1);
        using (var crossing = Assert.IsType<Tick>(window.BeginTick(id, () => now)))
        {
            Record(crossing, crossing.Enter()!.Value, ["B", "A"]);
            now += TimeSpan.FromSeconds(2);
            crossing.Complete();
        }

        var path = CorpusPath(fixture.Root, id);
        var seal = Receipt(path);
        Assert.Equal("insufficient-coverage", seal.Status);
        var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
        Assert.Equal(1, corpus.Manifest.CompleteTickCount);
        Assert.Equal(["A", "B"], corpus.Cases.Select(row => Assert.Single(row.Invocation.Names)));
        Assert.Null(window.BeginTick(id, () => now));
    }

    [Fact]
    public void RepeatedOnlyMultiInputWorkloadsQualify()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var id = Guid.NewGuid();
        var now = Start;
        using var window = Window(fixture.Root);
        using (var tick = Assert.IsType<Tick>(window.BeginTick(id, () => now)))
        {
            Record(tick, tick.Enter()!.Value, ["A", "A"]);
            Record(tick, tick.Enter()!.Value, ["B", "B"]);
            tick.Complete();
        }
        now += Duration;
        Assert.Null(window.BeginTick(id, () => now));
        var path = CorpusPath(fixture.Root, id);
        var seal = Receipt(path);
        Assert.Equal("complete", seal.Status);
        var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
        Assert.Equal(now, corpus.Manifest.SealedAt);
        Assert.Equal(2, corpus.Manifest.InvocationCount);
        Assert.All(corpus.Manifest.Workloads, workload => Assert.Equal(workload.Names[0], workload.Names[1]));
    }

    [Fact]
    public void OrderlyIdleStopAtDeadlineSealsCompletedTick()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var id = Guid.NewGuid();
        var now = Start;
        var driver = ConductorDriverTests.MakeDriver(executionDirectory: fixture.Root);
        driver.PreTesterResolverObservation = Window(fixture.Root);
        var policy = ConductorAutonomyPolicy.Conservative with { PreTesterResolverObservationWindowId = id };

        var result = new ConductorBatchLoop(utcNow: () => now).Run(
            new AgentOrchestratorKernel(), driver, policy, Path.Combine(fixture.Root, ".conduct-stop"),
            watchInterval: TimeSpan.FromMinutes(1), keepAliveWhenIdle: true, sleepFunc: _ =>
            {
                now += Duration;
                return true;
            });

        Assert.Equal("stop-while-idle", result.StopReason);
        var path = CorpusPath(fixture.Root, id);
        var seal = Receipt(path);
        Assert.Equal("insufficient-coverage", seal.Status);
        Assert.Equal(1, PreTesterResolverCorpus.Read(path, seal.Sha256!).Manifest.CompleteTickCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingEntryOrInterruptedTickCannotSealAndRenewalCannotReplaceIt(bool missing)
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var id = Guid.NewGuid();
        var path = CorpusPath(fixture.Root, id);
        using (var window = Window(fixture.Root))
        using (var tick = Assert.IsType<Tick>(window.BeginTick(id, () => Start)))
        {
            Assert.Equal(1, tick.Enter());
            if (missing) tick.Complete();
        }
        var seal = Receipt(path);
        Assert.Equal("incomplete", seal.Status);
        Assert.Null(seal.Sha256);
        using var successor = Window(fixture.Root);
        Assert.Null(successor.BeginTick(id, () => Start.AddHours(1)));
        Assert.Equal(seal, Receipt(path));
        Assert.Throws<InvalidDataException>(() => PreTesterResolverCorpus.Read(path, Sha256(path)));
    }

    [Fact]
    public void FailedRecorderOpenLeavesResolverDecisionAvailable()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var blocked = Path.Combine(fixture.Root, "blocked");
        File.WriteAllText(blocked, "");
        var progress = new List<string>();
        using var window = Window(blocked, progress.Add);
        Assert.Null(window.BeginTick(Guid.NewGuid(), () => Start));
        Assert.Contains("status=start-failed", Assert.Single(progress), StringComparison.Ordinal);
        var result = PreTesterReverseDependencySelections.Select(fixture.Root,
            [PreTesterReverseDependencySelectionFixture.Source], selector: (_, _) => new(true, ["ConsumerTests"]),
            costDecision: _ => new(true, "fixture-cost"), resolverTick: window.ActiveTick, resolverBoundary: BeforeTester);
        Assert.Equal("ConsumerTests", Assert.Single(result.Selections).TestClass);
    }

    [Fact]
    public void MatchedOriginalResolverRunsReportCpuWithInventoryAndPersistence()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        fixture.Test("SecondTests", "AppContract");
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root);
        using var appRevision = new StagedProducerRevision();
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var supervisor = AcquireSupervisor(workspace);
        ChildArguments(workspace, out var artifactPath);
        using var grant = ConductorResolverObservationLaunch.Authorize(artifactPath, supervisor,
            typeof(PreTesterReverseDependencyObservation).Assembly.Location, checkpoint: null);
        var launch = Assert.IsType<ConductorResolverObservationLaunch.VerifiedLaunch>(
            ConductorResolverObservationLaunch.Claim(workspace.OrchestratorDirectory, artifactPath, null,
                _ => supervisor.Self.ProcessId));
        var orderedWorkloads = new[]
        {
            new[] { "ConsumerTests", "SecondTests" },
            new[] { "SecondTests", "ConsumerTests", "SecondTests" }
        };
        const int repetitions = 16;
        Measure(enabled: false);
        Measure(enabled: true);
        for (var pair = 0; pair < 4; pair++)
        {
            var first = Measure(enabled: pair % 2 != 0);
            var second = Measure(enabled: pair % 2 == 0);
            var (off, on) = pair % 2 == 0 ? (first, second) : (second, first);
            output.WriteLine($"pair={pair + 1} invocations={orderedWorkloads.Length * repetitions} " +
                $"disabled_cpu_ms={off.TotalMilliseconds} enabled_cpu_ms={on.TotalMilliseconds} " +
                $"observation_delta_ms={(on - off).TotalMilliseconds}");
        }

        TimeSpan Measure(bool enabled)
        {
            var id = Guid.NewGuid();
            var now = Start;
            using var window = PreTesterResolverObservationWindow.ForConductLoop(workspace, launch, appRevision.AppOutputDirectory);
            var started = Environment.CpuUsage.TotalTime;
            using var tick = window.BeginTick(enabled ? id : null, () => now);
            for (var repeat = 0; repeat < repetitions; repeat++)
            {
                foreach (var names in orderedWorkloads)
                {
                    var result = PreTesterReverseDependencySelections.Select(fixture.Root,
                        [PreTesterReverseDependencySelectionFixture.Source], selector: (_, _) => new(true, names),
                        costDecision: _ => new(true, "fixture-cost"), resolverTick: tick, resolverBoundary: BeforeTester);
                    Assert.Equal(names.Distinct(), result.Selections.Select(selection => selection.TestClass));
                }
            }
            tick?.Complete();
            now += Duration;
            window.BeginTick(enabled ? id : null, () => now);
            var elapsed = Environment.CpuUsage.TotalTime - started;
            var path = CorpusPath(Path.Combine(workspace.OrchestratorDirectory, "pretester-resolver-observation"), id);
            if (enabled)
            {
                var seal = Receipt(path);
                Assert.Equal("complete", seal.Status);
                var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
                Assert.Equal(orderedWorkloads.Length * repetitions, corpus.Cases.Length);
                Assert.Equal(Environment.ProcessId, corpus.Header.Producer.ProcessId);
                Assert.Equal(appRevision.Revision, corpus.Header.Producer.Revision);
                Assert.Equal(appRevision.AppSha256, corpus.Header.Producer.AppSha256);
                Assert.NotNull(corpus.Header.Producer.LeaseAcquiredAt);
                Assert.Equal(supervisor.Self, corpus.Header.Producer.Supervisor);
            }
            else
            {
                Assert.False(File.Exists(path));
            }
            return elapsed;
        }
    }

    [Fact]
    public void PlannedRenewalContinuesTheSameDeadlineWithSessionQualifiedOrdinals()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var id = Guid.NewGuid();
        var now = Start;
        var path = CorpusPath(fixture.Root, id);
        string? handoff;
        using (var first = Window(fixture.Root))
        {
            using var tick = Assert.IsType<Tick>(first.BeginTick(id, () => now));
            Record(tick, tick.Enter()!.Value, ["A", "B"]);
            tick.Complete();
            now += TimeSpan.FromHours(12);
            handoff = first.CloseForRenewal(() => now);
            Assert.NotNull(handoff);
        }

        using (var unbound = Window(fixture.Root))
            Assert.Null(unbound.BeginTick(id, () => now));
        using (var wrongDigest = Window(fixture.Root, handoff: handoff![..^64] + new string('0', 64)))
            Assert.Null(wrongDigest.BeginTick(id, () => now));
        Assert.False(File.Exists(path + ".receipt.json"));

        using var successor = Window(fixture.Root, handoff: handoff);
        now += TimeSpan.FromMinutes(1);
        using (var tick = Assert.IsType<Tick>(successor.BeginTick(id, () => now)))
        {
            Record(tick, tick.Enter()!.Value, ["B", "A"]);
            tick.Complete();
        }
        now = Start + Duration;
        Assert.Null(successor.BeginTick(id, () => now));
        var seal = Receipt(path);
        var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
        Assert.Equal("complete", seal.Status);
        Assert.Equal(now, corpus.Header.Deadline);
        Assert.Equal(2, corpus.Manifest.CompleteTickCount);
        Assert.Equal(2, corpus.Producers.Length);
        Assert.Equal(corpus.Producers.Select(producer => producer.SessionId),
            corpus.Cases.Select(row => row.SessionId));
        Assert.Equal([1, 1], corpus.Cases.Select(row => row.Invocation.Ordinal));
        using var repeated = Window(fixture.Root, handoff: handoff);
        Assert.Null(repeated.BeginTick(id, () => now));
        Assert.Equal(seal, Receipt(path));
    }

    internal static PreTesterResolverObservationWindow Window(string root, Action<string>? report = null,
        string? handoff = null) =>
        new(root, session => new(session, new string('1', 40), new string('2', 64), 1, Start, root),
            report ?? (_ => { }), handoff);

    private static SystemConductorSupervisorHandoffSeam AcquireSupervisor(OrchestratorWorkspace workspace)
    {
        var supervisor = new SystemConductorSupervisorHandoffSeam(Path.Combine(workspace.OrchestratorDirectory, "continuity"));
        supervisor.Acquire(SystemConductorSupervisorHandoffSeam.ReadOwnBuild());
        return supervisor;
    }

    private static string[] ChildArguments(OrchestratorWorkspace workspace, out string artifactPath, string? checkpoint = null)
    {
        artifactPath = Path.Combine(workspace.OrchestratorDirectory, "continuity", $"conduct-{Guid.NewGuid():N}.json");
        return ConductorContinuitySupervisor.ComposeChildArguments(["conduct", "--loop"], "default", "default",
            artifactPath, null, requireCurrentStores: false, resolverObservationHandoff: checkpoint).ToArray();
    }

    internal static void Record(Tick tick, int ordinal, string[] names) =>
        tick.Record(ordinal, BeforeTester, "project.csproj", names, [new("A", null), new("B", null), new("A", null)],
            ["src/Shipping.cs"], names[0], null);

    internal static string CorpusPath(string root, Guid id) => Path.Combine(root, $"{id:D}.jsonl");

    internal static Seal Receipt(string path) =>
        JsonSerializer.Deserialize<Seal>(File.ReadAllText(path + ".receipt.json"))!;

    [Fact]
    public void DefaultAppOutputDirectoryResolvesLoadedAssemblyLocation()
    {
        var loadedApp = typeof(PreTesterReverseDependencyObservation).Assembly.Location;
        var tempRoot = Path.GetTempPath();
        Assert.Equal(loadedApp, AppPathFor(null));
        Assert.Equal(Path.Combine(tempRoot, Path.GetFileName(loadedApp)), AppPathFor(tempRoot));
    }

    internal sealed class StagedProducerRevision : IDisposable
    {
        internal string AppOutputDirectory { get; } = InfrastructureTestSupport.CreateTempDirectory();
        internal string Revision { get; } = new('1', 40);
        internal string AppSha256 { get; }

        internal StagedProducerRevision()
        {
            try
            {
                var loadedApp = typeof(PreTesterReverseDependencyObservation).Assembly.Location;
                var stagedApp = Path.Combine(AppOutputDirectory, Path.GetFileName(loadedApp));
                File.Copy(loadedApp, stagedApp);
                File.WriteAllText(stagedApp + ".git-head", Revision);
                AppSha256 = Sha256(stagedApp);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose() => Directory.Delete(AppOutputDirectory, recursive: true);
    }
}
