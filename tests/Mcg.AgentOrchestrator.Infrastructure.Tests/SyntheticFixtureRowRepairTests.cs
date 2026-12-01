using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AssemblyCleanupTrxFixture;

// Parallel-safe. Each test owns its receipts and store, with no shared process or environment state.
public sealed class SyntheticFixtureRowRepairTests
{
    private const string BareCleanup = "[Test Assembly Cleanup Failure (Tests.First)]";
    private const string PrefixedCleanup = "Tests.Second[Test Assembly Cleanup Failure (Tests.Second)]";
    private const string RealFailure = "Tests.ActuallyFails";
    private const string UnclassifiedRow = "[Unexpected framework row (Tests.First)]";
    private const string CheckName = "infrastructure tests: Fixture rows";
    private const string Attempt = "fixture-attempt";

    [Theory]
    [InlineData(BareCleanup, true, true)]
    [InlineData("  " + BareCleanup + "  ", true, true)]
    [InlineData(PrefixedCleanup, false, true)]
    [InlineData(RealFailure, false, false)]
    [InlineData("[test assembly cleanup failure (Tests.First)]", false, false)]
    [InlineData(null, false, false)]
    [InlineData("", false, false)]
    [InlineData("  ", false, false)]
    public void CleanupMarker_UsesMatchingRuleForInput(string? name, bool raw, bool resolved)
    {
        Assert.Equal(raw, AcceptanceSyntheticFixtureRowClassifier.IsAssemblyCleanupRowName(name));
        Assert.Equal(resolved, AcceptanceSyntheticFixtureRowClassifier.IsAssemblyCleanupIdentity(name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairReaders_FixtureRows_KeepOnlyRealFailures(bool hasRealFailure)
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        var check = new AcceptanceCheckResult(CheckName, false, 2, null,
            FailingTestIdentities: hasRealFailure ? [BareCleanup, PrefixedCleanup, RealFailure] : [BareCleanup, PrefixedCleanup]);
        var (goal, summary) = CaptureFailure(fixture, check);
        string[] expected = hasRealFailure ? [RealFailure] : [];

        Assert.Equal(expected, SoloAcceptanceFailureReceiptReader.ReadUnresolvedCompletion(summary)
            .Select(finding => finding.Identity));
        // Without a completion, an unreadable receipt would fall back to a blank-identity finding.
        var partition = Assert.IsType<SoloRepairPartition>(SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, null));
        Assert.Equal(expected, partition.Findings.Select(finding => finding.Identity));
    }

    [Fact]
    public async Task CleanupFailure_WithCleanLaneRerun_RoutesAsApparatusWithoutRepairHold()
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        var firstPath = WriteMixedShapeReceipt(fixture);
        var rerunPath = fixture.WriteReceipt([Result("Tests.First", "Passed"), Result("Tests.Second", "Passed")]);
        var first = ReadCheck(firstPath, 2, 0);
        var clean = ReadCheck(rerunPath, 0, 1);
        Assert.Equal(AcceptanceShardCompletionPredicates.FailingTrx, first.CompletionDecision!.FailedPredicate);
        Assert.Equal(new[] { BareCleanup, PrefixedCleanup }, first.FailingTestIdentities);
        Assert.True(clean.Passed);
        Assert.Equal(2, clean.CompletionDecision!.ExecutedTestCount);

        var manifestCheck = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = CheckName, Type = "dotnet-test", Runner = "mtp",
            Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
            Arguments = ["--filter", "FullyQualifiedName~Tests"]
        };
        var rerun = await new AcceptanceLaneTestFailureRerun(emit: _ => { }).RunAsync(manifestCheck, first,
            request =>
            {
                Assert.Same(manifestCheck, request);
                return Task.FromResult(clean);
            }, result => $"invocation-{result.TestResultRunOrdinal}");
        Assert.True(rerun.Passed);
        var evidence = Assert.IsType<AcceptanceLaneRerunEvidence>(rerun.LaneRerun);
        Assert.Equal(AcceptanceLaneRerunEvidence.Flake, evidence.Outcome);
        Assert.Equal(firstPath, Assert.Single(evidence.FirstTestResultPaths));
        Assert.Equal(rerunPath, Assert.Single(evidence.RerunTestResultPaths));

        var check = GoalAcceptanceVerifier.AttachFailureCauseEvidence(
            AcceptanceAssemblyCleanupEvidence.RetainFailureAfterLaneRerun(first, rerun));
        Assert.False(check.Passed);
        Assert.Same(evidence, check.LaneRerun);
        Assert.Equal(AcceptanceFailureClassifications.AssemblyCleanupFailure, check.FailureClassification);
        Assert.Equal(AcceptanceFailureCause.EnvironmentalApparatus, check.FailureCauseEvidence?.Cause);
        Assert.Equal(AcceptanceFailureClassifications.AssemblyCleanupFailure, check.FailureCauseEvidence?.SourceClassification);
        var (goal, summary) = CaptureFailure(fixture, check);
        Assert.True(ConductorDriver.IsEnvironmentalApparatusAcceptanceRun(summary));
        Assert.Empty(SoloAcceptanceFailureReceiptReader.ReadUnresolvedCompletion(summary));

        var registry = new OrchestratorProjectRegistry(Path.Combine(fixture.Root, "registry"), fixture.Root);
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Root, fixture.Root, null, registry);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, new AgentOrchestratorKernel(), null!,
            _ => throw new InvalidOperationException("An empty repair partition needs no revision lookup."), _ => null,
            null!, null!, null!, null!);
        Assert.Null(coordinator.TryAdvance(goal, goal.Id.Value, ConductorAutonomyPolicy.Default, summary));
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        Assert.Empty(store.ReadFindings(goal.Id.Value));
        Assert.Empty(store.ReadFindings(goal.Id.Value, introduced: true));
    }

    [Fact]
    public void MixedReceipt_RealFailure_RemainsRepairable()
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        var first = ReadCheck(WriteMixedShapeReceipt(fixture, hasRealFailure: true), 2, 0);
        var check = GoalAcceptanceVerifier.AttachFailureCauseEvidence(first);
        var (goal, summary) = CaptureFailure(fixture, check);

        Assert.Equal(new[] { BareCleanup, PrefixedCleanup, RealFailure }, check.FailingTestIdentities);
        Assert.Equal(AcceptanceShardCompletionPredicates.FailingTrx, check.FailureClassification);
        Assert.False(ConductorDriver.IsEnvironmentalApparatusAcceptanceRun(summary));
        Assert.Equal(RealFailure, Assert.Single(SoloAcceptanceFailureReceiptReader.ReadUnresolvedCompletion(summary)).Identity);
        var partition = Assert.IsType<SoloRepairPartition>(SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, null));
        Assert.Equal(RealFailure, Assert.Single(partition.Findings).Identity);
    }

    [Fact]
    public void UnknownBracketRow_IsReportedAndExcludedUnlessItResolvesToDeclaredTest()
    {
        using var fixture = new AssemblyCleanupTrxFixture();
        const string declaredName = "[Declared test display name]";
        var declared = Result(declaredName, "Failed");
        var definition = Define(declared, "Tests", "Declared");
        var path = WriteReceiptWithDefinition(fixture, [Result(UnclassifiedRow, "Failed"), declared], definition);
        var original = ReadCheck(path, 2, 0) with { OutputTail = "original diagnostic" };
        var check = GoalAcceptanceVerifier.AttachFailureCauseEvidence(original);
        var (goal, summary) = CaptureFailure(fixture, check);

        Assert.Equal($"original diagnostic{Environment.NewLine}unclassified-fixture-row: {UnclassifiedRow}", check.OutputTail);
        Assert.Equal(check.OutputTail, GoalAcceptanceVerifier.AttachFailureCauseEvidence(check).OutputTail);
        Assert.False(ConductorDriver.IsEnvironmentalApparatusAcceptanceRun(summary));
        var partition = Assert.IsType<SoloRepairPartition>(SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, null));
        Assert.Equal("Tests.Declared" + declaredName, Assert.Single(partition.Findings).Identity);
    }

    private static string WriteMixedShapeReceipt(AssemblyCleanupTrxFixture fixture, bool hasRealFailure = false)
    {
        var prefixed = Result(PrefixedCleanup, "Failed");
        var definition = Define(prefixed, "Tests", "Second");
        List<XElement> rows = [Result("Tests.First", "Passed"), Result("Tests.Second", "Passed"),
            Result(BareCleanup, "Failed"), prefixed];
        if (hasRealFailure) rows.Add(Result(RealFailure, "Failed"));
        return WriteReceiptWithDefinition(fixture, rows, definition);
    }

    private static string WriteReceiptWithDefinition(
        AssemblyCleanupTrxFixture fixture, IEnumerable<XElement> rows, XElement definition)
    {
        var path = fixture.WriteReceipt(rows);
        var document = XDocument.Load(path);
        document.Root!.Add(new XElement(definition.Name.Namespace + "TestDefinitions", definition));
        document.Save(path);
        return path;
    }

    private static XElement Define(XElement result, string className, string methodName)
    {
        var id = Guid.NewGuid();
        var ns = result.Name.Namespace;
        result.SetAttributeValue("testId", id);
        return new XElement(ns + "UnitTest", new XAttribute("id", id),
            new XElement(ns + "TestMethod", new XAttribute("className", className), new XAttribute("name", methodName)));
    }

    private static AcceptanceCheckResult ReadCheck(string path, int exitCode, int ordinal)
    {
        var decision = GoalAcceptanceVerifier.DecideTestShardCompletionFromTrxForTests(
            new GoalAcceptanceVerifier.CommandResult(exitCode, ""), [path]);
        return new(CheckName, decision.Passed, exitCode, null, TestResultPaths: [path],
            FailureClassification: decision.FailedPredicate, TestResultAttemptId: Attempt, TestResultRunOrdinal: ordinal,
            FailingTestIdentities: GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities([path]), CompletionDecision: decision);
    }

    private static (Goal Goal, AcceptanceVerificationSummary Summary) CaptureFailure(
        AssemblyCleanupTrxFixture fixture, AcceptanceCheckResult check)
    {
        var goal = new Goal(new GoalId(Guid.NewGuid().ToString("N")), "Verify repair routing",
            [new TaskSpec(new TaskId(Guid.NewGuid().ToString("N")), "Verify the fixture", AgentRole.Developer)]);
        var identity = new AcceptanceAttemptIdentity(Attempt, goal.Id.Value, fixture.Root, "tree", "main", "candidate",
            fixture.Root, null, 0, null);
        var baseline = new FocusedEvidenceArmRunResult(FindingEvidenceArm.Baseline, "main",
            FindingEvidenceArmDisposition.Green, true, true, "Baseline passed", []);
        var receipt = SoloAcceptanceFailureEvidenceWriter.Capture(identity, baseline.Sha, [check], baseline, []);
        Assert.Null(receipt.CaptureError);
        goal.RecordAcceptanceFailure([check.Name], DateTimeOffset.UnixEpoch, receipt.CandidateSha, receipt.MainSha,
            attemptId: receipt.AttemptId, soloFailureReceipt: receipt);
        return (goal, new(false, [check], FailedChecks: [check.Name], BranchHeadSha: receipt.CandidateSha,
            MainHeadSha: receipt.MainSha, AttemptId: receipt.AttemptId, SoloFailureReceipt: receipt, RequiresSoloFailureReceipt: true));
    }
}
