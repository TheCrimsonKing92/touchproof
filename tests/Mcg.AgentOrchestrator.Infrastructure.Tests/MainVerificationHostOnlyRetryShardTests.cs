using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each retry uses a private workspace and synthetic test results.
public sealed class MainVerificationHostOnlyRetryShardTests
{
    private const string Isolation = "DotnetBuildSlotsHostOnly";
    private static readonly string Probe = typeof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyHandleProbe).FullName!;
    // Conductor sources compile in a separate test project. Use the identity recorded in TRX.
    private const string Handoff = "Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorBatchLoopTestsSelfHandoff";
    private static readonly string[] Keys = ["xunit:DotnetBuildSlots", "host:DotnetBuildSlotsHostOnly"];

    [Fact]
    public void ProbeOnlyRetryKeepsExecutableHostOnlyLane()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var shard = new MainVerificationShard([Probe], 1);
        var (lane, check) = SelectHostLane(fixture.Workspace.ExecutionDirectory, shard.Classes.ToHashSet(StringComparer.Ordinal));
        var includes = AcceptanceLaneMembership.CreateClassMatcher(lane);
        var arguments = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter);

        Assert.True(includes(Probe) && !includes(Handoff) &&
            Keys.All(key => lane.ExclusiveResourceKeys.Contains(key) && check.ExclusiveResourceKeys.Contains(key)),
            $"Expected the probe alone with both host resource keys in {lane.Filter}.");
        Assert.Equal(new[] { "--filter-class", Probe, "--filter-not-trait", "Category=HostIntegration" }, arguments);
    }

    // Synthetic receipts leave live MTP emission for an entirely skipped lane unproven.
    [Fact]
    public void SkippedProbeAndPassedHandoffProveBothRetryClasses()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var root = fixture.Workspace.ExecutionDirectory;
        var shard = new MainVerificationShard([Probe, Handoff], 2);
        var result = MainFullVerificationRunner.ExecuteShard(shard, planned =>
        {
            var (lane, check) = SelectHostLane(root, planned);
            var probePath = Path.Combine(root, "probe.trx");
            WriteHostResults(probePath, planned.Where(AcceptanceLaneMembership.CreateClassMatcher(lane)).ToArray());
            var handoffPath = Path.Combine(root, "handoff.trx");
            WriteHostResults(handoffPath, [Handoff]);
            AcceptanceCheckResult[] checks =
            [
                new(check.Name, true, 0, null, TestResultPaths: [probePath], ExecutedTestCount: 0,
                    TestProjectPath: check.Project),
                new("conductor tests", true, 0, null, TestResultPaths: [handoffPath], ExecutedTestCount: 1,
                    TestProjectPath: "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Conductor/Mcg.AgentOrchestrator.Infrastructure.Conductor.Tests.csproj")
            ];
            return new(true, false, 0, null, Checks: checks,
                TestResultPaths: AcceptanceVerificationResult.CollectTestResultPaths(checks));
        }, _ => new("passed"));

        Assert.Equal(shard.Classes.Order(StringComparer.Ordinal), result.ExecutedClasses);
        Assert.Equal("passed", result.Outcome);
    }

    [Fact]
    public void EmptyLaneAloneLeavesSelectedProbeUnproven()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var root = fixture.Workspace.ExecutionDirectory;
        var shard = new MainVerificationShard([Probe], 1);
        var result = MainFullVerificationRunner.ExecuteShard(shard, planned =>
        {
            var (lane, _) = SelectHostLane(root, planned);
            Assert.True(AcceptanceLaneMembership.CreateClassMatcher(lane)(Probe));
            var empty = Path.Combine(root, "empty.trx");
            WriteHostResults(empty, []);
            return new(true, false, 0, null, TestResultPaths: [empty]);
        }, _ => new("passed"));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(new[] { Probe }, result.MissingClasses);
    }

    [Fact]
    public void CompletedEmptyLanePreservesPassingCreditForIncompleteRetry()
    {
        using var fixture = new ConductorStartSupport.Fixture();
        var root = fixture.Workspace.ExecutionDirectory;
        var shard = new MainVerificationShard([Probe, Handoff], 2);
        var result = MainFullVerificationRunner.ExecuteShard(shard, planned =>
        {
            var (_, check) = SelectHostLane(root, planned);
            var empty = Path.Combine(root, "empty.trx");
            WriteHostResults(empty, []);
            var passed = Path.Combine(root, "handoff.trx");
            WriteHostResults(passed, [Handoff]);
            AcceptanceCheckResult[] checks =
            [
                new(check.Name, true, 0, null, TestResultPaths: [empty], ExecutedTestCount: 0),
                new("conductor tests", true, 0, null, TestResultPaths: [passed], ExecutedTestCount: 1)
            ];
            return new(true, false, 0, null, Checks: checks,
                TestResultPaths: AcceptanceVerificationResult.CollectTestResultPaths(checks));
        }, _ => new("passed"));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(new[] { Probe }, result.MissingClasses);
        Assert.Equal(new[] { Handoff }, result.FullyPassingClasses);
    }

    private static (AcceptanceTestLane Lane, Check Check) SelectHostLane(string root, IReadOnlySet<string> planned)
    {
        // Resolve Isolation into class selectors before applying the MTP partition exclusion.
        var settings = new AcceptanceBalancedLanePoolSettings
        {
            IsolationConstraints = [new() { Name = Isolation, LaneCount = 1, ExclusiveResourceKeys = Keys }],
            TraitExclusions = ["Category!=HostIntegration"]
        };
        var expansion = AcceptanceBalancedLaneExpander.Expand(
            [], [new(Probe, null, Isolation), new(typeof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyFocusedRunner).FullName!, null, Isolation)],
            new Dictionary<string, double>(), settings);
        var lane = expansion.Lanes.Single(item => !item.AllowsEmptySelection && item.ExclusiveResourceKeys.Contains(Keys[1]));
        var other = new AcceptanceTestLane("ordinary", "FullyQualifiedName=OtherTests");
        var template = new Check
        {
            Name = "infrastructure tests", Type = "dotnet-test", Runner = "mtp",
            Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject
        };
        var check = AcceptanceLaneMembership.BuildInfrastructureShardCheck(template, lane);
        var unrelated = AcceptanceLaneMembership.BuildInfrastructureShardCheck(template, other);
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Off, root, changedFiles: null);
        var dispatch = session.RestrictToMainShard([check, unrelated], [lane, other], planned)
            ?? throw new InvalidOperationException("Host-only retry selection unavailable.");
        var ordinary = dispatch.Lanes.Single(item => item.Name == other.Name);
        var ordinaryCheck = dispatch.Checks.Single(item => item.Name == unrelated.Name);
        var narrowed = dispatch.Checks.Single(item => item.Name == check.Name);
        var filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(narrowed.Arguments, []);
        var retained = dispatch.Lanes.Single(item => item.Name == lane.Name);
        if (retained.Filter != filter || !AcceptanceLaneMembership.CreateClassMatcher(retained)(Probe))
            throw new InvalidOperationException("Expected the narrowed host-only lane and its matching check.");

        var first = planned.Order(StringComparer.Ordinal).First();
        Assert.Equal($"FullyQualifiedName={first}&FullyQualifiedName!={first}", ordinary.Filter);
        Assert.Equal(ordinary.Filter, AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(ordinaryCheck.Arguments, []));
        return (retained, narrowed);
    }

    private static void WriteHostResults(string path, string[] selected)
    {
        var definitions = new XElement("TestDefinitions");
        var results = new XElement("Results");
        foreach (var name in selected)
        {
            var method = name == Probe
                ? nameof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyHandleProbe.LockAttributionHandleProbeReturnsResultsForRealHeldFile)
                : "ConductorLoopHandoffSuccessorSurvivesParentJobExitAndEmitsLoopStart";
            definitions.Add(new XElement("UnitTest", new XAttribute("id", name),
                new XElement("TestMethod", new XAttribute("className", name), new XAttribute("name", method))));
            results.Add(new XElement("UnitTestResult", new XAttribute("testId", name),
                new XAttribute("testName", name == Probe ? "LockAttribution_handle_probe_returns_results_for_real_held_file" : method),
                new XAttribute("outcome", name == Probe ? "NotExecuted" : "Passed")));
        }
        var skipped = selected.Count(name => name == Probe);
        var counters = new XElement("Counters", new XAttribute("total", selected.Length),
            new XAttribute("executed", selected.Length - skipped), new XAttribute("notExecuted", skipped));
        new XDocument(new XElement("TestRun", definitions, results,
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), counters))).Save(path);
    }
}
