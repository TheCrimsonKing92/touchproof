// Parallel-safe: in-memory plans and private receipt files, with no child processes or shared state.
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

public sealed class GateAttemptSingleClassExecutionTests
{
    private static readonly string[] Changes = ["src/Candidate.cs"];
    private const string GuardClass = "Candidate.CliCommandTestsTerminalSweepCommands";
    private const string ChangedClass = "Candidate.ChangedCliTests";
    private const string OtherClass = "Candidate.OtherTests";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void OverlappingGuardClass_ExecutesOnceAndRecordsRemoval(bool infrastructure, bool exclusiveResources)
    {
        var project = infrastructure ? InfrastructureTestsProject : CliTestsProject;
        var overlapping = infrastructure ? GuardClass : ChangedClass;
        string[] focusedKeys = exclusiveResources ? ["focused-resource"] : [];
        string[] broadKeys = exclusiveResources ? ["broad-resource-a", "broad-resource-b"] : [];
        var focused = infrastructure
            ? TestCheck("focused CLI+orchestration infrastructure tests", project, "FullyQualifiedName~CLICOMMANDTESTS", focusedKeys)
            : TestCheck("focused changed cli tests", project, "FullyQualifiedName~ChangedCliTests", focusedKeys);
        var broad = TestCheck(infrastructure ? "infrastructure tests" : "cli tests", project, keys: broadKeys);
        AcceptanceTestLane[] candidates = infrastructure
            ? [new("Balanced 8", $"FullyQualifiedName={GuardClass}|FullyQualifiedName={OtherClass}") { ExclusiveResourceKeys = broadKeys }]
            : [];
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, "candidate", Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved(infrastructure ? [OtherClass] : [OtherClass, ChangedClass]),
                Classes(GuardClass, OtherClass), infrastructure ? [GuardClass] : [], ProjectClasses: _ => Classes(ChangedClass, OtherClass)));
        var lanes = session.Transform(candidates, infrastructure ? [] : [new(broad.Name, project)]);
        Assert.True(session.Applied);
        var broader = Assert.Single(infrastructure
            ? GoalAcceptanceVerifier.ExpandBroadInfrastructureChecks([broad], lanes)
            : session.TransformProjectChecks([broad]));
        Check[] planned = [broader, focused];
        Assert.All(planned, check => Assert.True(Matches(check, overlapping)));
        Assert.Equal(broadKeys, broader.ExclusiveResourceKeys);

        var (dispatched, selected) = session.RemoveClassOverlap(planned, lanes, [focused]);
        var plan = Classify(session, candidates, selected, [broad], [focused], planned, dispatched);

        var retained = Assert.Single(dispatched, check => Matches(check, overlapping));
        Assert.Equal(focused.Name, retained.Name);
        Assert.Same(focused.Arguments, retained.Arguments);
        Assert.Equal(focused.IsResolvedInfrastructureLane, retained.IsResolvedInfrastructureLane);
        Assert.Equal(focusedKeys.Concat(broadKeys), retained.ExclusiveResourceKeys);
        var remaining = Assert.Single(dispatched, check => Matches(check, OtherClass));
        Assert.Equal(broader.Name, remaining.Name);
        Assert.Equal(broadKeys, remaining.ExclusiveResourceKeys);
        Assert.Null(remaining.Environment);
        var removal = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AcceptanceClassOverlapRemoval>>(plan.ClassOverlapRemovals));
        Assert.Equal(new AcceptanceClassOverlapRemoval(project, overlapping, broader.Name, focused.Name), removal);
        using var json = JsonDocument.Parse(plan.ToJson());
        Assert.Equal(overlapping, json.RootElement.GetProperty("classOverlapRemovals")[0].GetProperty("className").GetString());
        var observed = Assert.IsType<AcceptanceSelectedExecutionRecord>(plan.SelectedExecution);
        Assert.Equal(2, observed.ExecutedClassCount);
        Assert.Equal(new[] { OtherClass }, Assert.Single(observed.Lanes).SelectedClasses);
    }

    [Theory]
    [InlineData("xunit:EnvMutation", true, "build-system-change")]
    [InlineData("XUNIT:EnvMutation", false, "exclusive-key:XUNIT:EnvMutation")]
    public void Overlap_PreservesRetainedLaneRemoteConstraints(string removedKey, bool requiresBuildSystemChange,
        string exclusionReason)
    {
        string[] machineLocalKeys = ["xunit:EnvMutation"];
        AcceptanceTestLane[] candidates =
            [new("Balanced 8", $"FullyQualifiedName={GuardClass}") { ExclusiveResourceKeys = machineLocalKeys }];
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, "candidate", Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved([GuardClass]), Classes(GuardClass), []));
        var lanes = session.Transform(candidates);
        var broad = TestCheck("infrastructure tests", InfrastructureTestsProject);
        var balanced = Assert.Single(GoalAcceptanceVerifier.ExpandBroadInfrastructureChecks([broad], lanes));
        var focused = new Check
        {
            Name = FocusedReverseDependentLaneSplitter.ShardNamePrefix + "Balanced 8",
            Project = InfrastructureTestsProject, Type = "dotnet-test", Runner = "mtp", IsResolvedInfrastructureLane = true,
            Arguments = ["--filter", $"FullyQualifiedName={GuardClass}"], ExclusiveResourceKeys = [removedKey],
            RequiresBuildSystemChange = requiresBuildSystemChange
        };
        Assert.True(Matches(balanced, GuardClass));
        Assert.True(Matches(focused, GuardClass));
        Assert.Null(RemoteLaneResourceEligibility.ExclusionReason(balanced.ExclusiveResourceKeys,
            balanced.RequiresBuildSystemChange, machineLocalKeys));
        Assert.Equal(exclusionReason, RemoteLaneResourceEligibility.ExclusionReason(focused.ExclusiveResourceKeys,
            focused.RequiresBuildSystemChange, machineLocalKeys));

        var (dispatched, selected) = session.RemoveClassOverlap([balanced, focused], lanes, [focused], structuralCoverageApplies: true);

        var retained = Assert.Single(dispatched);
        Assert.Equal(balanced.Name, retained.Name);
        Assert.True(Matches(retained, GuardClass));
        Assert.Equal(exclusionReason, RemoteLaneResourceEligibility.ExclusionReason(retained.ExclusiveResourceKeys,
            retained.RequiresBuildSystemChange, machineLocalKeys));
        var retainedLane = Assert.Single(selected);
        Assert.Equal(retained.ExclusiveResourceKeys, retainedLane.ExclusiveResourceKeys);
        Assert.Equal(retained.RequiresBuildSystemChange, retainedLane.RequiresBuildSystemChange);
    }

    [Fact]
    public void NoOverlap_LeavesLanesAndSelectionsUnchanged()
    {
        AcceptanceTestLane[] candidates = [new("Balanced 8", $"FullyQualifiedName={OtherClass}")];
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, "candidate", Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved([OtherClass]), Classes(GuardClass, OtherClass), []));
        var lanes = session.Transform(candidates);
        var broad = TestCheck("infrastructure tests", InfrastructureTestsProject);
        var focused = TestCheck("focused CLI+orchestration infrastructure tests", InfrastructureTestsProject, "FullyQualifiedName~CliCommandTests");
        var balanced = Assert.Single(GoalAcceptanceVerifier.ExpandBroadInfrastructureChecks([broad], lanes));
        Check[] planned = [balanced, focused];
        Assert.True(Matches(balanced, OtherClass));
        Assert.True(Matches(focused, GuardClass));
        var baseline = Classify(session, candidates, lanes, [broad], [focused], planned, planned);

        var (dispatched, selected) = session.RemoveClassOverlap(planned, lanes, [focused]);
        var plan = Classify(session, candidates, selected, [broad], [focused], planned, dispatched);

        Assert.Same(planned, dispatched);
        Assert.Same(lanes, selected);
        Assert.Equal(new[] { "Balanced 8" }, plan.Scheduled);
        Assert.Equal(new[] { OtherClass }, Assert.Single(plan.SelectedExecution!.Lanes).SelectedClasses);
        Assert.Equal(baseline.ToJson(), plan.ToJson());
    }

    [Fact]
    public void FocusedCheckOutsideDispatch_LeavesItsClassInTheBalancedLane()
    {
        AcceptanceTestLane[] candidates = [new("Balanced 8", $"FullyQualifiedName={GuardClass}")];
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, "candidate", Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved([GuardClass]), Classes(GuardClass), []));
        var lanes = session.Transform(candidates);
        var broad = TestCheck("infrastructure tests", InfrastructureTestsProject);
        var focused = TestCheck("focused CLI+orchestration infrastructure tests", InfrastructureTestsProject, "FullyQualifiedName~CliCommandTests");
        var balanced = Assert.Single(GoalAcceptanceVerifier.ExpandBroadInfrastructureChecks([broad], lanes));
        Assert.True(Matches(focused, GuardClass));

        var (dispatched, selected) = session.RemoveClassOverlap([balanced], lanes, [focused]);
        var plan = Classify(session, candidates, selected, [broad], [focused], [balanced, focused], dispatched);

        Assert.Same(balanced, Assert.Single(dispatched, check => Matches(check, GuardClass)));
        Assert.Null(plan.ClassOverlapRemovals);
    }

    [Fact]
    public void OverlappingFocusedShards_EmptyShardUsesRetainedResult()
    {
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, "candidate", Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved([GuardClass, OtherClass]), Classes(GuardClass, OtherClass), []));
        session.Transform([new("Balanced 1", $"FullyQualifiedName={GuardClass}|FullyQualifiedName={OtherClass}")]);
        var first = Shard("Balanced 1", "guard-resource", GuardClass);
        var second = Shard("Balanced 2", "mixed-resource", GuardClass, OtherClass);
        var third = Shard("Balanced 3", "other-resource", OtherClass);
        Check[] planned = [first, second, third];
        Assert.Equal(2, planned.Count(check => Matches(check, GuardClass)));
        Assert.Equal(2, planned.Count(check => Matches(check, OtherClass)));

        var (dispatched, lanes) = session.RemoveClassOverlap(planned, [], planned);
        var plan = Classify(session, [], lanes, [], planned, planned, dispatched);

        var guard = Assert.Single(dispatched, check => Matches(check, GuardClass));
        Assert.Equal(first.Name, guard.Name);
        Assert.Equal(new[] { "guard-resource", "mixed-resource" }, guard.ExclusiveResourceKeys);
        var other = Assert.Single(dispatched, check => Matches(check, OtherClass));
        Assert.Equal(second.Name, other.Name);
        Assert.Equal(new[] { "mixed-resource", "other-resource" }, other.ExclusiveResourceKeys);
        Assert.Equal(new AcceptanceClassOverlapRemoval(InfrastructureTestsProject, OtherClass, third.Name, second.Name),
            Assert.Single(plan.ClassOverlapRemovals!, removal => removal.ClassName == OtherClass));
        var results = new List<AcceptanceCheckResult>();
        session.AddOverlapCoverageResults(results);
        Assert.Empty(results);
        results.Add(new(second.Name, false, 1, "failed test"));
        session.AddOverlapCoverageResults(results);
        var covered = Assert.Single(results, result => result.Name == third.Name);
        Assert.False(covered.Passed);
        Assert.Equal(second.Name, Assert.Single(covered.CoveredBy!));

        static Check Shard(string lane, string key, params string[] classes) => new()
        {
            Name = FocusedReverseDependentLaneSplitter.ShardNamePrefix + lane,
            Type = "dotnet-test", Project = InfrastructureTestsProject, Runner = "mtp",
            IsResolvedInfrastructureLane = true, ExclusiveResourceKeys = [key],
            Arguments = ["--filter", string.Join('|', classes.Select(name => $"FullyQualifiedName={name}"))]
        };
    }

    [Fact]
    public void DuplicatedClassAcrossProcesses_CountsOnceAndIsNamed()
    {
        var root = Path.Combine(Path.GetTempPath(), "single-class-bound-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string duplicatedClass = "AcceptanceCohortWorkflowTestsTrainRedAttribution";
            var identities = HeavyFixtureGitLaunchReductionTests.Rows().ToArray();
            var duplicatedRows = identities.Where(identity => identity.StartsWith(duplicatedClass + ".", StringComparison.Ordinal))
                .Take(2).ToArray();
            var lower = Receipt(root, "lower", duplicatedRows, [700, 1300]);
            var higher = Receipt(root, "higher",
                [.. duplicatedRows, .. identities.Except(duplicatedRows, StringComparer.Ordinal)], [1400, 1600]);

            var result = Assert.IsType<AcceptanceCheckResult>(HeavyFixtureGitLaunchBoundCheck.Evaluate([lower, higher]));

            Assert.True(result.Passed);
            Assert.False(result.Advisory);
            Assert.Contains("launches=3000;", result.ResultSummary);
            Assert.EndsWith("duplicated=" + duplicatedClass, result.OutputTail);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static AcceptanceCheckResult Receipt(string root, string name, string[] identities, long[] launches)
    {
        var path = Path.Combine(root, name + ".trx");
        new XDocument(new XElement("TestRun", new XElement("Results", identities.Select((identity, index) =>
            new XElement("UnitTestResult", new XAttribute("testId", index), new XAttribute("testName", identity),
                new XAttribute("outcome", "Passed")))))).Save(path);
        File.WriteAllLines(LaneSlotTimingReader.PathFor(path), identities.Select((identity, index) =>
            JsonSerializer.Serialize(new
            {
                test_name = AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity),
                git_launches = launches.ElementAtOrDefault(index),
                slot_count = 0
            })));
        return new(name, true, 0, null, TestResultPaths: [path]);
    }

    private static AcceptanceTestClassDescriptor[] Classes(params string[] names) =>
        names.Select(name => new AcceptanceTestClassDescriptor(name, null)).ToArray();

    private static Check TestCheck(string name, string project, string? filter = null, IReadOnlyList<string>? keys = null) => new()
    {
        Name = name, Project = project, Type = "dotnet-test", Runner = "mtp",
        Arguments = filter is null ? [] : ["--filter", filter], ExclusiveResourceKeys = keys ?? []
    };

    private static bool Matches(Check check, string name) =>
        AcceptanceLaneMembership.CreateClassMatcher(new(check.Name,
            AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(check.Arguments, []) ?? ""))(name);

    private static AcceptanceGateLanePlan Classify(AcceptanceSelectedExecutionSession session,
        IReadOnlyList<AcceptanceTestLane> candidates, IReadOnlyList<AcceptanceTestLane> selected,
        IReadOnlyList<Check> manifest, IReadOnlyList<Check> required, IReadOnlyList<Check> planned, IReadOnlyList<Check> dispatched) =>
        AcceptanceGateLanePlanPublisher.Classify("attempt", candidates, selected, manifest, required,
            PolicyShardPlan.NotApplicable("in-memory candidate"), DotnetShardDisposition.RunDotnetShards,
            [], planned, planned, dispatched, selectedExecution: session);
}
