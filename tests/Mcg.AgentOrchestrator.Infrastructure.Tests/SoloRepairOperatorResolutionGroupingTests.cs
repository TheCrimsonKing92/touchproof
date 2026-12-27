using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each scenario owns its repository, SQLite stores, artifacts and verifier.
public sealed class SoloRepairOperatorResolutionGroupingTests
{
    private const string FailureClass = "Sample.Tests.SoloTests";
    private const string SharedMessage = "shared cause\r\nstack";

    [Fact]
    public async Task FiveInheritedRowsWithSharedMessage_FileOneRepairWithBaseline()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (store, path, findings) = await Arrange(fixture,
            [("Fails", SharedMessage), ("Second", SharedMessage), ("Third", SharedMessage),
                ("Fourth", SharedMessage), ("Fifth", SharedMessage)]);
        ResolveInherited(fixture, store, path, findings);

        var classified = store.ReadFindings(fixture.Goal.Id.Value);
        Assert.Equal(5, classified.Count);
        var focusedRuns = await FileRepairs(fixture, classified);

        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        var repair = Assert.Single(fixture.Kernel.Goals.Where(goal => goal.Id != fixture.Goal.Id));
        Assert.False(string.IsNullOrWhiteSpace(fixture.Context.MainSha));
        Assert.Contains($"on revision {fixture.Context.MainSha}.", repair.AuthoritativeBrief.Text);
        Assert.All(classified, finding =>
            Assert.Equal(new SoloRepairFailureSignature(FailureClass, "shared cause"), finding.FailureSignature));
        Assert.Equal(fixture.Context.MainSha, Assert.Single(focusedRuns).Sha);
    }

    [Fact]
    public async Task InheritedRowsWithDistinctMessages_ReserveTwoGroups()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (store, path, findings) = await Arrange(fixture,
            [("Fails", "expected a value"), ("Second", "expected an error")]);
        ResolveInherited(fixture, store, path, findings);

        var classified = store.ReadFindings(fixture.Goal.Id.Value).ToDictionary(finding => finding.Identity);
        Assert.Equal(new SoloRepairFailureSignature(FailureClass, "expected a value"),
            classified[$"{FailureClass}.Fails"].FailureSignature);
        Assert.Equal(new SoloRepairFailureSignature(FailureClass, "expected an error"),
            classified[$"{FailureClass}.Second"].FailureSignature);
        await FileRepairs(fixture, classified.Values);

        Assert.Equal(2, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        Assert.All(classified.Values, finding => Assert.NotNull(store.ReadGroup(finding.GroupKey)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InheritedWithoutReadableMessage_UsesOwnGroup(bool omitArtifacts)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (store, path, findings) = await Arrange(fixture, [("Fails", " \t "), ("Second", SharedMessage)]);
        if (omitArtifacts) findings[0] = findings[0] with { CandidateArtifacts = [] };
        ResolveInherited(fixture, store, path, findings);

        var goal = fixture.Goal.Id.Value;
        var classified = store.ReadFindings(goal).ToDictionary(finding => finding.Identity);
        var unsigned = classified[findings[0].Identity];
        Assert.Null(unsigned.FailureSignature);
        Assert.Equal(SoloRepairLinkState.Linked, store.ReadDependencies(goal)[unsigned.GroupKey].State);
        await FileRepairs(fixture, classified.Values);

        Assert.NotNull(store.ReadGroup(unsigned.GroupKey)?.RepairGoal);
        Assert.Equal(2, SoloRepairReplaySupport.Count(path, "solo_repair_group"));
        Assert.Equal(new SoloRepairFailureSignature(FailureClass, "shared cause"),
            classified[findings[1].Identity].FailureSignature);
    }

    [Theory]
    [InlineData(AttributionResolutionOperatorIntentPayload.Introduced, false)]
    [InlineData(AttributionResolutionOperatorIntentPayload.Introduced, true)]
    [InlineData(AttributionResolutionOperatorIntentPayload.Retired, false)]
    [InlineData(AttributionResolutionOperatorIntentPayload.Retired, true)]
    public async Task IntroducedOrRetiredWithReadableMessage_PreservesSignatureAndSkipsGroup(
        string resolution, bool hasSignature)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (store, path, findings) = await Arrange(fixture, [("Fails", SharedMessage), ("Second", SharedMessage)]);
        var priorSignature = hasSignature ? new SoloRepairFailureSignature(FailureClass, "prior assertion") : null;
        var original = findings[0] with { FailureSignature = priorSignature };
        Resolve(fixture, store, path, original, resolution);

        var goal = fixture.Goal.Id.Value;
        var resolved = resolution == AttributionResolutionOperatorIntentPayload.Introduced
            ? Assert.Single(store.ReadFindings(goal, introduced: true))
            : Assert.Single(store.ReadRetiredFindings(goal)).Finding;
        Assert.Equal(original.Identity, resolved.Identity);
        Assert.False(resolved.Inherited);
        Assert.Equal(priorSignature, resolved.FailureSignature);
        Assert.Empty(store.ReadDependencies(goal));
        Assert.Equal(0, SoloRepairReplaySupport.Count(path, "solo_repair_group"));

        // The same evidence also contains a readable row that an inherited resolution must use.
        Resolve(fixture, store, path, findings[1], AttributionResolutionOperatorIntentPayload.Inherited);
        Assert.Equal(new SoloRepairFailureSignature(FailureClass, "shared cause"),
            Assert.Single(store.ReadFindings(goal)).FailureSignature);
    }

    private static async Task<(SoloBaselineRepairStore Store, string Path, SoloRepairFinding[] Findings)> Arrange(
        SoloAttributedFailureRouteFixture fixture, (string Method, string Message)[] rows)
    {
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var original = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        var trx = new XElement("TestRun", new XAttribute("id", "candidate"),
            new XElement("TestDefinitions", rows.Select(row =>
                new XElement("UnitTest", new XAttribute("id", row.Method),
                    new XElement("TestMethod", new XAttribute("className", FailureClass), new XAttribute("name", row.Method))))),
            new XElement("Results", rows.Select(row =>
                new XElement("UnitTestResult", new XAttribute("testId", row.Method),
                    new XAttribute("testName", $"{FailureClass}.{row.Method}"), new XAttribute("outcome", "Failed"),
                    new XElement("Output", new XElement("ErrorInfo", new XElement("Message", row.Message)))))));
        var artifact = fixture.WriteLiteralTrx("operator-candidate.trx", trx.ToString());
        var findings = rows.Select(row =>
        {
            var identity = $"{FailureClass}.{row.Method}";
            return original with
            {
                Identity = identity, Baseline = "", Inherited = false, Reason = "Missing baseline proof",
                FailureSignature = null, Feedback = null, CandidateArtifacts = [artifact], BaselineArtifacts = [],
                Request = original.Request?.Replace(original.Identity, identity, StringComparison.Ordinal),
                LegacyRequest = original.LegacyRequest?.Replace(original.Identity, identity, StringComparison.Ordinal),
                BaselineCheck = original.BaselineCheck?.Replace(original.Identity, identity, StringComparison.Ordinal)
            };
        }).ToArray();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        return (new SoloBaselineRepairStore(path), path, findings);
    }

    private static void ResolveInherited(SoloAttributedFailureRouteFixture fixture, SoloBaselineRepairStore store,
        string path, IEnumerable<SoloRepairFinding> findings)
    {
        foreach (var finding in findings)
            Resolve(fixture, store, path, finding, AttributionResolutionOperatorIntentPayload.Inherited);
    }

    private static void Resolve(SoloAttributedFailureRouteFixture fixture, SoloBaselineRepairStore store,
        string path, SoloRepairFinding finding, string resolution)
    {
        var goal = fixture.Goal.Id.Value;
        store.Retain(goal, [finding]);
        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        var clock = TimeProvider.System;
        var observation = SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairAttributionEvent.Unresolved(pair, Guid.NewGuid(), finding.Reason!), clock);
        Assert.Equal(SoloRepairAttributionState.ProofUnresolved, observation.State);

        var applier = new OperatorIntentAttributionResolutionApplier(path, _ => new(pair.Candidate, pair.Main));
        var payload = new AttributionResolutionOperatorIntentPayload(resolution, "Operator classified the candidate failure.",
            ["operator-decision"]);
        var now = clock.GetUtcNow();
        var intent = new OperatorIntentRecord(finding.Identity, finding.Identity, OperatorIntentVerbs.AttributionResolve, goal,
            null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], "operator", "cli", "local", now);
        Assert.Null(applier.Apply(fixture.Kernel, fixture.Goal, intent, now));
    }

    private static async Task<IReadOnlyList<(string Request, string Sha)>> FileRepairs(
        SoloAttributedFailureRouteFixture fixture, IEnumerable<SoloRepairFinding> findings)
    {
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var main = fixture.Context.MainSha;
        var byValidationKey = findings.ToDictionary(finding => SoloBaselineRepairStore.ValidationKey(finding, main));
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root) { RefreshedBaselinePass = false };
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(fixture.Context.CandidateSha, main), _ => fixture.Context,
            () => throw new InvalidOperationException("Expected reconciliation of inherited failures."),
            _ => new(true, false, false, false, false, false), (_, _, _, _) => new(0, "ok", 0, "ok"),
            (key, _) =>
            {
                verifier.Finding = byValidationKey[key];
                return AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);
            },
            repairIntake: new CliSoloBaselineRepairIntake(workspace));
        coordinator.TryAdvance(fixture.Goal, fixture.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
        return verifier.FocusedRuns;
    }
}
