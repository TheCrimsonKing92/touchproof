using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;

// The Git repository, database and verifier belong to each scenario.
public sealed class SoloBaselineRepairAbsentTestRetirementTests
{
    private const string SampleSourceRoot = "tests/Sample.Tests";

    [Fact]
    public void Owning_tick_retires_a_removed_method_without_observing_attribution()
    {
        using var scenario = new Scenario();
        scenario.RemoveMethodOnMainAndRebase();

        var coordinator = scenario.Coordinator();
        var result = scenario.Advance(coordinator);

        AssertRetiredWithoutAttribution(scenario, coordinator, result);
    }

    [Theory]
    [InlineData("IDisposable", false)]
    [InlineData("IAsyncDisposable", false)]
    [InlineData("System.IDisposable", false)]
    [InlineData("System.IAsyncDisposable", false)]
    [InlineData("IAsyncLifetime", false)]
    [InlineData("Xunit.IAsyncLifetime", false)]
    [InlineData("IDisposable, Xunit.IAsyncLifetime", false)]
    [InlineData("IDisposable", true)]
    public void Allowed_framework_interfaces_require_absence_on_both_revisions(string baseTypes, bool methodOnMain)
    {
        List<string> scans = [];
        var decider = new SoloRepairTestIdentityAbsence("candidate", "main", revision =>
        {
            scans.Add(revision);
            var method = methodOnMain && revision == "main" ? "public void Fails() { }" : "";
            var source = $"namespace Sample.Tests; public sealed class SoloTests : {baseTypes} {{ public void Dispose() {{ }} {method} }}";
            return new(true, [new("Sample.Tests.SoloTests", [SampleSourceRoot + "/SoloTests.cs"], source)],
                [SampleSourceRoot]);
        });

        var presence = decider.Decide(SoloAttributedFailureRouteFixture.First, SoloAttributedFailureRouteFixture.Project);

        Assert.Equal(methodOnMain ? SoloRepairTestIdentityPresence.Present : SoloRepairTestIdentityPresence.Absent, presence);
        Assert.Equal(new[] { "candidate", "main" }, scans);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Owning_tick_retires_removed_framework_interface_test_with_stored_attribution(bool proofUnresolved)
    {
        const string sourceRoot = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
        const string className = "Mcg.AgentOrchestrator.Infrastructure.Tests.GateHostSamplerWallTimeComparisonTests";
        const string identity = className + ".GateWallTimeWithSamplerOnMatchesSamplerOffWithinNoise";
        const string source = """
            namespace Mcg.AgentOrchestrator.Infrastructure.Tests;
            public sealed class GateHostSamplerWallTimeComparisonTests : IDisposable
            {
                [Xunit.Fact]
                public void RemainingFact() { }

                public void Dispose() { }
            }
            """;
        using var scenario = new Scenario(identity, sourceRoot + "/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj");
        var pair = scenario.Current;
        var tick = Guid.NewGuid();
        Attribution evidence = proofUnresolved
            ? new Attribution.Unresolved(pair, tick, "Fixture verifier proof unresolved")
            : new Attribution.WaitObserved(pair, tick, "Fixture waiting for verifier attribution");
        SoloBaselineRepairTransitions.Apply(scenario.Store, evidence, new SoloRepairCheckTestDatabase.ManualClock());
        var expectedState = proofUnresolved ? State.ProofUnresolved : State.AttributionWaiting;
        Assert.Equal(expectedState, SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair).State);

        var scan = new SoloRepairTestSourceScan(true,
            [new(className, [sourceRoot + "/GateHostSamplerWallTimeComparisonTests.cs"], source)], [sourceRoot]);
        List<string> scans = [];
        var coordinator = scenario.Coordinator(revision =>
        {
            scans.Add(revision);
            return scan;
        });

        var result = scenario.Advance(coordinator);

        AssertRetiredOnOwningTick(scenario, result);
        Assert.Equal(new[] { pair.Candidate, pair.Main }, scans);
        var declined = coordinator.TryDeclineAdmission(scenario.Goal, pair.Candidate, pair.Main, out var reason);
        Assert.False(declined && reason == SoloHoldReasons.RepairEvidenceRequired);
        Assert.Equal(expectedState, SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair).State);
    }

    [Theory]
    [InlineData(false, "public class SoloTests { public void Fails() { } }", true, "")]
    [InlineData(true, "public class SoloTests { public void Fails() { } }", true, "")]
    [InlineData(false, "public class SoloTests { public void Fails(int value) { } }", true, "[data.case]")]
    [InlineData(true, "public class SoloTests { public void Fails<T>() { } }", true, "<System.Int32>")]
    [InlineData(false, "public class SoloTests : BaseTests { }", true, "")]
    [InlineData(false, "public sealed class SoloTests : ICloneable { }", true, "")]
    [InlineData(false, "public sealed class SoloTests : IClassFixture<Fixture> { }", true, "")]
    [InlineData(false, "public sealed class SoloTests : IDisposable, ICloneable { }", true, "")]
    [InlineData(false, "public sealed class SoloTests : global::System.IDisposable { }", true, "")]
    [InlineData(false, "public sealed class SoloTests : idisposable { }", true, "")]
    [InlineData(false, "public sealed partial class SoloTests : IDisposable { }", true, "")]
    [InlineData(true, "public sealed class SoloTests : IDisposable { public void Fails() { } public void Dispose() { } }", true, "")]
    [InlineData(true, "public partial class SoloTests { }", true, "")]
    [InlineData(false, "public class SoloTests { }", false, "")]
    [InlineData(true, null, false, "")]
    [InlineData(false, "public class SoloTests {", true, "")]
    [InlineData(false, "public class SoloTests {\n#if CUSTOM\npublic void Fails() { }\n#endif\n}", true, "")]
    public void Presence_or_uncertainty_keeps_the_existing_attribution_wait(
        bool onMain, string? source, bool complete, string suffix)
    {
        using var scenario = new Scenario(SoloAttributedFailureRouteFixture.First + suffix);
        var coveredScan = source is null
            ? SoloRepairTestSourceScan.Unknown("fixture scan unreadable")
            : new SoloRepairTestSourceScan(complete,
                [new("Sample.Tests.SoloTests", ["tests/Sample.Tests/SoloTests.cs"], "namespace Sample.Tests; " + source)],
                [SampleSourceRoot]);
        List<string> scans = [];
        var coordinator = scenario.Coordinator(revision =>
        {
            scans.Add(revision);
            return revision == (onMain ? scenario.Current.Main : scenario.Current.Candidate)
                ? coveredScan
                : new(true, [], [SampleSourceRoot]);
        });

        var result = scenario.Advance(coordinator);

        string[] expectedScans = onMain ? [scenario.Current.Candidate, scenario.Current.Main] : [scenario.Current.Candidate];
        Assert.Equal(expectedScans, scans);
        AssertWaitingForAttribution(scenario, result);
    }

    [Theory]
    [InlineData(false, SoloAttributedFailureRouteFixture.Project)]
    [InlineData(true, SoloAttributedFailureRouteFixture.Project)]
    [InlineData(false, null)]
    public void Project_outside_either_scan_keeps_the_existing_attribution_wait(bool onMain, string? project)
    {
        using var scenario = new Scenario(project: project);
        var excludedRevision = onMain ? scenario.Current.Main : scenario.Current.Candidate;
        var coordinator = scenario.Coordinator(revision => new(true, [],
            revision == excludedRevision ? ["tests/Sample"] : [SampleSourceRoot]));

        AssertWaitingForAttribution(scenario, scenario.Advance(coordinator));
    }

    [Theory]
    [InlineData("public class SoloTests {\n#if CONDITIONAL_FACT\n[Xunit.Fact] public void Fails() { }\n#endif\n}", null)]
    [InlineData("#if CONDITIONAL_FACT\npublic class SoloTests { [Xunit.Fact] public void Fails() { } }\n#endif", null)]
    [InlineData("public class SoloTests {\n#if CONDITIONAL_FACT\n[Xunit.Fact]\n#endif\npublic void Fails() { }\n}", null)]
    [InlineData("public class SoloTests { [Marker] public void Fails() { } }",
        "#if CONDITIONAL_FACT\nglobal using Marker = Xunit.FactAttribute;\n#endif")]
    public void Project_symbol_hidden_fact_keeps_the_existing_attribution_wait(string source, string? globalUsings)
    {
        using var scenario = new Scenario();
        scenario.MakeFactConditionalOnMainAndRebase(source, globalUsings);

        var result = scenario.Advance(scenario.Coordinator());

        AssertWaitingForAttribution(scenario, result);
    }

    [Fact]
    public void Record_class_omitted_by_discovery_keeps_the_existing_attribution_wait()
    {
        using var scenario = new Scenario();
        scenario.RewriteTestAsRecordOnMainAndRebase();

        var result = scenario.Advance(scenario.Coordinator());

        AssertWaitingForAttribution(scenario, result);
    }

    private static void AssertWaitingForAttribution(Scenario scenario, ConductorAdvanceResult? result)
    {
        Assert.Equal(scenario.Finding.Identity, Assert.Single(scenario.Store.ReadFindings(scenario.GoalId)).Identity);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.GoalId));
        var row = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, scenario.Current);
        Assert.Equal(State.AttributionWaiting, row.State);
        Assert.NotNull(row.FirstWaitAt);
        SoloRepairWorkflowTests.AssertHold(Assert.IsType<ConductorAdvanceResult>(result), SoloHoldReasons.RepairPending);
        Assert.Equal(1, scenario.FocusedSlotRequests);
    }

    [Theory]
    [InlineData("Fails")]
    [InlineData("Sample.Tests.SoloTests.")]
    [InlineData("Sample.Tests.SoloTests.custom display name")]
    [InlineData("Sample.Tests.SoloTests<System.Int32>.Fails()")]
    public void Unmappable_identities_are_unknown(string identity)
    {
        var decider = new SoloRepairTestIdentityAbsence("candidate", "main",
            _ => throw new InvalidOperationException("An unmappable identity does not need a scan."));
        Assert.Equal(SoloRepairTestIdentityPresence.Unknown, decider.Decide(identity, SoloAttributedFailureRouteFixture.Project));
    }

    [Fact]
    public void A_pair_move_during_the_scans_prevents_retirement()
    {
        using var scenario = new Scenario();
        var observed = scenario.Revisions;
        var coordinator = scenario.Coordinator(revision =>
        {
            if (revision == observed.MainRevision)
                observed = observed with { MainRevision = new string('1', 40) };
            return new(true, [], [SampleSourceRoot]);
        }, () => observed);

        scenario.Advance(coordinator);

        Assert.NotEqual(scenario.Revisions, observed);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.GoalId));
        Assert.Single(scenario.Store.ReadFindings(scenario.GoalId));
    }

    [Fact]
    public void A_new_pair_retires_the_finding_and_keeps_the_old_escalation_for_audit()
    {
        using var scenario = new Scenario();
        var oldPair = scenario.Current;
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        Assert.Equal(State.AttributionWaiting, SoloBaselineRepairTransitions.Apply(scenario.Store,
            new Attribution.WaitObserved(oldPair, Guid.NewGuid(), "Waiting for focused verifier"), clock).State);
        clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
        var escalated = SoloBaselineRepairTransitions.Apply(scenario.Store,
            new Attribution.Unresolved(oldPair, Guid.NewGuid(), "Old pair verifier evidence"), clock);
        Assert.Equal(State.AttributionEscalated, escalated.State);

        var coordinator = scenario.Coordinator();
        Assert.True(coordinator.TryDeclineAdmission(scenario.Goal, oldPair.Candidate, oldPair.Main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
        scenario.RemoveMethodOnMainAndRebase();
        Assert.NotEqual(oldPair.Candidate, scenario.Current.Candidate);
        Assert.NotEqual(oldPair.Main, scenario.Current.Main);
        var result = scenario.Advance(coordinator);

        AssertRetiredWithoutAttribution(scenario, coordinator, result);
        var historical = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, oldPair);
        Assert.Equal(State.AttributionEscalated, historical.State);
        Assert.Equal(escalated.Detail, historical.Detail);
        Assert.Equal(escalated.FirstWaitAt, historical.FirstWaitAt);
        Assert.Equal(escalated.Detail, SoloBaselineRepairTransitions.ReadEscalatedAttribution(
            scenario.Store, scenario.GoalId, oldPair.Candidate, oldPair.Main));
    }

    private static void AssertRetiredWithoutAttribution(
        Scenario scenario, SoloBaselineRepairCoordinator coordinator, ConductorAdvanceResult? result)
    {
        AssertRetiredOnOwningTick(scenario, result);
        var pair = scenario.Current;
        var row = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair);
        Assert.Equal(State.Absent, row.State);
        Assert.Null(row.FirstWaitAt);
        Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(scenario.Store, scenario.GoalId, pair.Candidate, pair.Main));
        Assert.False(coordinator.TryDeclineAdmission(scenario.Goal, pair.Candidate, pair.Main, out var reason), reason);
    }

    private static void AssertRetiredOnOwningTick(Scenario scenario, ConductorAdvanceResult? result)
    {
        var retired = Assert.Single(scenario.Store.ReadRetiredFindings(scenario.GoalId));
        Assert.Equal(scenario.Finding.Identity, retired.Finding.Identity);
        var pair = scenario.Current;
        Assert.Equal($"test-absent:{scenario.Finding.Identity}@{pair.Candidate}/{pair.Main}", retired.SupersedingAttempt);
        Assert.False(scenario.Store.ReactivateFocusedRetirement(scenario.GoalId, retired));
        Assert.Empty(scenario.Store.ReadFindings(scenario.GoalId));
        Assert.False(result?.Outcome is ConductorAdvanceOutcome.Held { Decision.DiscriminatingEvidence: SoloHoldReasons.RepairEvidenceRequired });
        Assert.Equal(0, scenario.FocusedSlotRequests);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;

        internal Scenario(string identity = SoloAttributedFailureRouteFixture.First,
            string? project = SoloAttributedFailureRouteFixture.Project)
        {
            _workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            Store = new(Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            Finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = _fixture.Context.CandidateSha,
                Main = _fixture.Context.MainSha,
                Baseline = _fixture.Context.MainSha,
                Identity = identity,
                Project = project,
                Inherited = false,
                Reason = "capture unavailable"
            };
            Store.Retain(GoalId, [Finding]);
        }

        internal Goal Goal => _fixture.Goal;
        internal string GoalId => Goal.Id.Value;
        internal SoloBaselineRepairStore Store { get; }
        internal SoloRepairFinding Finding { get; }
        internal int FocusedSlotRequests { get; private set; }
        internal GateReadyCandidateRevisionPair Revisions => new(_fixture.Context.CandidateSha, _fixture.Context.MainSha);
        internal SoloRepairAttributionPair Current => new(GoalId, SoloBaselineRepairStore.AttributionFindingKey(Finding),
            _fixture.Context.CandidateSha, _fixture.Context.MainSha);

        internal SoloBaselineRepairCoordinator Coordinator(
            Func<string, SoloRepairTestSourceScan>? readScan = null, Func<GateReadyCandidateRevisionPair>? readPair = null) =>
            new(_workspace, _fixture.Kernel, new SoloRepairWorkflowTests.ControlledVerifier(_fixture.Root),
                _ => readPair?.Invoke() ?? Revisions, _ => null,
                () => throw new InvalidOperationException("Unexpected introduced-failure route."),
                _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) =>
                {
                    FocusedSlotRequests++;
                    throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
                },
                readTestSources: readScan is null ? null : (_, revision) => readScan(revision));

        internal ConductorAdvanceResult? Advance(SoloBaselineRepairCoordinator coordinator) =>
            coordinator.TryAdvance(Goal, GoalId[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        internal void RemoveMethodOnMainAndRebase() => UpdateTestOnMainAndRebase(source =>
        {
            Assert.Contains("void Fails(", source);
            return source.Replace("void Fails(", "void FailsLater(", StringComparison.Ordinal);
        });

        internal void MakeFactConditionalOnMainAndRebase(string source, string? globalUsings)
        {
            UpdateTestOnMainAndRebase(_ => "namespace Sample.Tests;\n" + source, """
                <Project>
                  <PropertyGroup>
                    <DefineConstants>$(DefineConstants);CONDITIONAL_FACT</DefineConstants>
                  </PropertyGroup>
                </Project>
                """, globalUsings);
            Assert.DoesNotContain(AcceptanceTestClassSourceScanner.ScanSources(_fixture.Repo),
                item => item.FullName == "Sample.Tests.SoloTests");
        }

        internal void RewriteTestAsRecordOnMainAndRebase()
        {
            UpdateTestOnMainAndRebase(_ => """
                namespace Sample.Tests;
                public sealed record class SoloTests { [Xunit.Fact] public void Fails() { } }
                """);
            Assert.DoesNotContain(AcceptanceTestClassSourceScanner.ScanSources(_fixture.Repo),
                item => item.FullName == "Sample.Tests.SoloTests");
        }

        private void UpdateTestOnMainAndRebase(
            Func<string, string> rewrite, string? project = null, string? globalUsings = null)
        {
            _fixture.Git("checkout", "main");
            const string sourcePath = "tests/Sample.Tests/SoloTests.cs";
            var path = Path.Combine(_fixture.Repo, sourcePath);
            File.WriteAllText(path, rewrite(File.ReadAllText(path)));
            if (project is not null)
            {
                File.WriteAllText(Path.Combine(_fixture.Repo, SoloAttributedFailureRouteFixture.Project), project);
                _fixture.Git("add", SoloAttributedFailureRouteFixture.Project);
            }
            if (globalUsings is not null)
            {
                const string globalUsingsPath = "tests/Sample.Tests/GlobalUsings.cs";
                File.WriteAllText(Path.Combine(_fixture.Repo, globalUsingsPath), globalUsings);
                _fixture.Git("add", globalUsingsPath);
            }

            const string manifestPath = "config/acceptance-manifest.json";
            var manifestFile = Path.Combine(_fixture.Repo, manifestPath);
            var manifest = JsonNode.Parse(File.ReadAllText(manifestFile))!;
            manifest["engine"]!["laneTestSourceRoots"] = new JsonArray(JsonValue.Create(SampleSourceRoot));
            File.WriteAllText(manifestFile, manifest.ToJsonString());
            _fixture.Git("add", sourcePath, manifestPath);
            _fixture.Git("commit", "-m", "Update the original test");
            var main = _fixture.Git("rev-parse", "HEAD");
            _fixture.Git("checkout", "candidate");
            _fixture.Git("rebase", "main");
            _fixture.Context = new(_fixture.Git("rev-parse", "HEAD"), main, _fixture.Git("rev-parse", "HEAD^{tree}"), main);
        }

        public void Dispose() => _fixture.Dispose();
    }
}
