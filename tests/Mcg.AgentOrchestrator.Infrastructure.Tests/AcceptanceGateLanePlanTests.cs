// Parallel-safe: explicit policy switches, private temporary artifacts, no processes or global state.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

public sealed class AcceptanceGateLanePlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-plan-" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyList<AcceptanceTestLane> Lanes = AcceptanceGateEngineSettings.Parse("""
        {"checks":[],"engine":{"infrastructureTestLanes":[
          {"name":"Console","filter":"FullyQualifiedName~ConsoleTests","estimatedSerialSeconds":10},
          {"name":"Policy","filter":"FullyQualifiedName~PolicyTests","estimatedSerialSeconds":20},
          {"name":"Mtp managed project rebuild","filter":"FullyQualifiedName~RebuildTests","estimatedSerialSeconds":30,"requiresBuildSystemChange":true}
        ]}}
        """).InfrastructureTestLanes;

    [Theory]
    [InlineData("src/Mcg.AgentOrchestrator.App/Console/OwnerConsoleGateProgress.cs", false)]
    [InlineData("Directory.Build.props", true)]
    public void PlanPublishesTheActualSelectionInEventAndArtifact(string changedPath, bool buildLaneScheduled)
    {
        var policy = BuildPolicyShardPlan([changedPath], new(FullShards: false, ChangeScoped: true));
        var selected = SelectInfrastructureTestLanes(Lanes, [changedPath], policy);
        var checks = selected.Select(LaneCheck).ToArray();
        var plan = AcceptanceGateLanePlanPublisher.Classify("attempt", Lanes, selected,
            [BroadCheck()], [], policy, ClassifyDotnetShardDisposition([changedPath]), [], checks, checks, checks);
        Directory.CreateDirectory(_root);
        var prefix = Path.Combine(_root, "attempt");
        var events = new List<AcceptanceGateProgress>();
        AcceptanceGateLanePlanPublisher.Publish(plan, prefix, null, events.Add, TimeProvider.System);
        var emitted = Assert.Single(events);
        Assert.Equal("lane-plan", emitted.Phase);
        Assert.Equal(prefix + AcceptanceGateLanePlan.ArtifactSuffix, emitted.HeartbeatPath);
        var artifactBytes = File.ReadAllBytes(emitted.HeartbeatPath);
        Assert.StartsWith("GATE_LANE_PLAN ", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.Contains(" selected_classes=unknown ", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.EndsWith(Fingerprint(artifactBytes), emitted.CurrentTarget, StringComparison.Ordinal);
        var artifact = Encoding.UTF8.GetString(artifactBytes);
        using var document = JsonDocument.Parse(artifact);
        var root = document.RootElement;
        Assert.Equal(AcceptanceGateLanePlan.CurrentSchemaVersion, root.GetProperty("schemaVersion").GetString());
        Assert.Equal("attempt", root.GetProperty("attemptId").GetString());
        Assert.Equal(selected.Select(lane => lane.Name), root.GetProperty("scheduled").EnumerateArray().Select(lane => lane.GetString()));
        Assert.Equal(buildLaneScheduled ? 3 : 2, plan.Scheduled.Count);
        if (buildLaneScheduled) Assert.Empty(plan.Skipped);
        else Assert.Equal(new AcceptanceGateLaneSkip("Mtp managed project rebuild", "no-build-system-change"), Assert.Single(plan.Skipped));
        Assert.Equal(plan.Skipped.Count, root.GetProperty("skipped").GetArrayLength());
    }

    [Fact]
    public void Publish_LargeSelectedExecution_EmitsCompactArtifactFingerprint()
    {
        var selected = Enumerable.Range(0, 1_000).Select(index => $"Tests.Class{index:D4}").ToArray();
        const string skippedClass = "Tests.SkippedOnly";
        AcceptanceTestLane[] lanes =
        [
            new("Lane A", Filter(selected[..500])),
            new("Lane, \"B\"", Filter([selected[0], .. selected[500..]])),
            new("Lane C", Filter([skippedClass]))
        ];
        var proposed = selected.Append(skippedClass).ToArray();
        var inventory = proposed.Select(name => new AcceptanceTestClassDescriptor(name, null)).ToArray();
        var selection = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Shadow,
            "in-memory-candidate", AcceptanceSelectedExecutionFixture.Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved(proposed), inventory, []));
        var actual = selection.Transform(lanes);
        var checks = actual.Select(LaneCheck).ToArray();
        var plan = AcceptanceGateLanePlanPublisher.Classify("attempt \"large\"", lanes, actual, [], [],
            PolicyShardPlan.NotApplicable("in-memory candidate"), DotnetShardDisposition.RunDotnetShards,
            [], checks, checks, checks[..2], selectedExecution: selection);

        var observed = Assert.IsType<AcceptanceSelectedExecutionRecord>(plan.SelectedExecution);
        Assert.Equal(1_001, observed.ProposedExecutedClassCount);
        Assert.Equal(1_000, observed.ExecutedClassCount);
        Directory.CreateDirectory(_root);
        var prefix = Path.Combine(_root, "attempt");
        var events = new List<AcceptanceGateProgress>();

        AcceptanceGateLanePlanPublisher.Publish(plan, prefix, null, events.Add, TimeProvider.System);

        var emitted = Assert.Single(events);
        Assert.Equal(prefix + AcceptanceGateLanePlan.ArtifactSuffix, emitted.HeartbeatPath);
        var artifact = File.ReadAllBytes(emitted.HeartbeatPath);
        Assert.Equal(Encoding.UTF8.GetBytes(plan.ToJson()), artifact);
        Assert.Contains("FullyQualifiedName=Tests.Class0999", Encoding.UTF8.GetString(artifact), StringComparison.Ordinal);
        Assert.StartsWith("GATE_LANE_PLAN ", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.DoesNotContain("FullyQualifiedName", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(emitted.CurrentTarget) < 8_192);
        Assert.Equal($"""GATE_LANE_PLAN schema=gate-lane-plan.v1 attempt="attempt \"large\"" scheduled=["Lane A","Lane, \"B\""] skipped=1 selected_classes=1000 {Fingerprint(artifact)}""",
            emitted.CurrentTarget);

        static string Filter(IEnumerable<string> classes) => string.Join('|', classes.Select(name => "FullyQualifiedName=" + name));
    }

    [Fact]
    public void Publish_ShadowSelection_ReportsScheduledClassCount()
    {
        var session = AcceptanceSelectedExecutionFixture.Session(AcceptanceSelectedExecutionMode.Shadow);
        var plan = AcceptanceSelectedExecutionFixture.Observe(session);
        var selection = Assert.IsType<AcceptanceSelectedExecutionRecord>(plan.SelectedExecution);
        Assert.Equal(3, selection.ProposedExecutedClassCount);
        Assert.Equal(5, selection.ExecutedClassCount);
        var events = new List<AcceptanceGateProgress>();

        AcceptanceGateLanePlanPublisher.Publish(plan, null, null, events.Add, TimeProvider.System);

        Assert.Contains(" selected_classes=5 ", Assert.Single(events).CurrentTarget, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("known-empty-candidate")]
    [InlineData("docs-tree-only-candidate")]
    [InlineData("project-absent-from-candidate")]
    [InlineData("no-change-in-dependency-closure")]
    [InlineData("replaced-by-focused-check")]
    [InlineData("semantic-duplicate")]
    [InlineData("outside-attribution-scope")]
    [InlineData("outside-change-scope")]
    public void ExistingExclusionsHaveDistinctReasons(string reason)
    {
        var lane = Lanes[0];
        var check = LaneCheck(lane);
        var policy = PolicyShardPlan.Full("test", new HashSet<string>());
        var disposition = reason == "known-empty-candidate" ? DotnetShardDisposition.KnownEmptyCandidate :
            reason == "docs-tree-only-candidate" ? DotnetShardDisposition.DocsTreeOnlyCandidate : DotnetShardDisposition.RunDotnetShards;
        if (reason == "project-absent-from-candidate") policy = policy with { AbsentProjects = new HashSet<string> { InfrastructureTestsProject } };
        if (reason == "no-change-in-dependency-closure") policy = PolicyShardPlan.Scoped("test", new HashSet<string>());
        Check[] planned = reason is "outside-attribution-scope" or "outside-change-scope" ? [check] : [];
        Check[] attributed = reason == "outside-change-scope" ? [check] : [];
        Check[] required = reason == "replaced-by-focused-check" ? [check] : [];
        GoalAcceptanceVerifier.SemanticExecutionDeduplicationReceipt[] receipts = reason == "semantic-duplicate"
            ? [new("partition", "kept", check.Name, 0, 1, "hash")] : [];
        var plan = AcceptanceGateLanePlanPublisher.Classify("attempt", [lane], [lane], [BroadCheck()], required,
            policy, disposition, receipts, planned, attributed, []);
        Assert.Empty(plan.Scheduled);
        Assert.Equal(reason, Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void ArtifactWriteFailureStillEmitsThePlan()
    {
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, "attempt", ["Console"], []);
        var events = new List<AcceptanceGateProgress>();
        AcceptanceGateLanePlanPublisher.Publish(plan, Path.Combine(_root, "missing", "attempt"), null, events.Add, TimeProvider.System);
        var emitted = Assert.Single(events);
        Assert.Equal(plan.FormatEventTarget(), emitted.CurrentTarget);
        Assert.DoesNotContain("\"scheduled\":", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.False(File.Exists(events[0].HeartbeatPath));
    }

    [Fact]
    public void ObserverFaultDoesNotEscapeOrPreventTheArtifact()
    {
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, "attempt", ["Console"], []);
        Directory.CreateDirectory(_root);
        var prefix = Path.Combine(_root, "attempt");
        var events = new List<AcceptanceGateProgress>();

        var exception = Record.Exception(() => AcceptanceGateLanePlanPublisher.Publish(plan, prefix, null, item =>
        {
            events.Add(item);
            throw new InvalidOperationException("observer fault must be swallowed");
        }, TimeProvider.System));

        Assert.Null(exception);
        var emitted = Assert.Single(events);
        Assert.Equal("lane-plan", emitted.Phase);
        Assert.Equal(plan.FormatEventTarget(), emitted.CurrentTarget);
        Assert.DoesNotContain("\"scheduled\":", emitted.CurrentTarget, StringComparison.Ordinal);
        Assert.Equal(plan.ToJson(), File.ReadAllText(prefix + AcceptanceGateLanePlan.ArtifactSuffix));
    }

    private static string Fingerprint(byte[] artifact) =>
        FormattableString.Invariant($"plan_bytes={artifact.Length} sha256={Convert.ToHexStringLower(SHA256.HashData(artifact))}");

    private static Check BroadCheck() => new() { Name = "infrastructure tests", Type = "dotnet-test", Project = InfrastructureTestsProject };
    private static Check LaneCheck(AcceptanceTestLane lane) => new()
    {
        Name = "infrastructure tests: " + lane.Name, Type = "dotnet-test", Project = InfrastructureTestsProject,
        Arguments = ["--filter", lane.Filter]
    };
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
