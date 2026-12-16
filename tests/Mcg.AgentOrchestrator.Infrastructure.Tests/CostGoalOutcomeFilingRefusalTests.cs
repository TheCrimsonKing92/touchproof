using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns a CliAuthorDraftCommandTests.Fixture workspace.
public sealed class CostGoalOutcomeFilingRefusalTests
{
    [Theory]
    [InlineData("process-launches", "ClassC", null)]
    [InlineData("gate-test-cpu-seconds", "ClassD", null)]
    [InlineData("process-launches", "ClassC", "  ")]
    public void Filing_MissingPrimaryBaseline_RefusesAndNamesMetricAndClass(string metric, string testClass,
        string? overrideReason)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        WriteGates(fixture.Workspace);
        var brief = Brief(PrimaryMetric(metric, testClass));

        var error = Assert.Throws<InvalidOperationException>(() =>
            CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, overrideReason));

        Assert.StartsWith("cost-goal-outcome-metric failed:", error.Message);
        Assert.Contains($"metric '{metric}' class '{testClass}'", error.Message);
        Assert.Contains(CostGoalOutcomeMetric.OverrideFlag, error.Message);
        Assert.False(File.Exists(fixture.Workspace.ConductEventsLogPath));
    }

    [Theory]
    [InlineData("process-launches")]
    [InlineData("gate-test-cpu-seconds")]
    public void Filing_MissingGuardBaseline_RefusesAndNamesGuard(string metric)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        WriteGates(fixture.Workspace);
        var brief = Brief($"metric: selection-milliseconds; direction: decrease; target: 20%; window: 3 gates; " +
            $"guard: {metric}; must-not-increase");

        var error = Assert.Throws<InvalidOperationException>(() =>
            CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, null));

        Assert.Contains($"metric '{metric}' has no recorded baseline source", error.Message);
    }

    [Fact]
    public void Filing_ParseDefectAndMissingBaselines_ReportsEveryDistinctIdentityInOneRefusal()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var launches = PrimaryMetric("process-launches", "ClassC");
        var brief = Brief(launches, PrimaryMetric("gate-test-cpu-seconds", "ClassD"), launches,
            "metric: selection-milliseconds; direction: hold; target: 20%; window: 3 gates");

        var error = Assert.Throws<InvalidOperationException>(() =>
            CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, null));

        Assert.Contains("has an invalid direction 'hold'", error.Message);
        Assert.Contains("metric 'gate-test-cpu-seconds' class 'ClassD'", error.Message);
        Assert.Equal(2, error.Message.Split("metric 'process-launches' class 'ClassC'", StringSplitOptions.None).Length);
    }

    [Theory]
    [InlineData("ClassC", 1000d)]
    [InlineData("ClassD", 0d)]
    public void Filing_RecordedLaunchSummaries_CapturesClassBaseline(string sampledClass, double expected)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        WriteGates(fixture.Workspace,
            $"LAUNCH_LOCK_BY_CLASS pid=1 class={sampledClass} launches=1000 create_ms_total=0 by_entry=GitCli:1000");
        var brief = Brief(PrimaryMetric("process-launches", "ClassC"));

        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, null);

        Assert.NotNull(filing);
        Assert.Equal(new OutcomeMetricBaseline(new("process-launches", "decrease", "20%", 3, Class: "ClassC"),
            expected, 3, null), Assert.Single(filing.Baselines));
        Assert.False(File.Exists(fixture.Workspace.ConductEventsLogPath));
    }

    [Fact]
    public void Filing_OverrideWithReason_CapturesMissingBaselineAndRecordsOverride()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        WriteGates(fixture.Workspace);
        var brief = Brief(PrimaryMetric("process-launches", "ClassC"));
        const string reason = "reviewed missing launch source";

        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, reason);

        Assert.NotNull(filing);
        Assert.Equal(new OutcomeMetricBaseline(new("process-launches", "decrease", "20%", 3, Class: "ClassC"),
            null, 0, "baseline-unavailable"), Assert.Single(filing.Baselines));
        var auditLine = Assert.Single(File.ReadAllLines(fixture.Workspace.ConductEventsLogPath));
        var audit = JsonSerializer.Deserialize<ConductEventRecord>(auditLine, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(audit);
        Assert.Equal("cost-goal-outcome-metric-override", audit.EventKind);
        Assert.StartsWith($"reason={reason}; failedChecks=cost-goal-outcome-metric; detail=", audit.Detail);
        Assert.Contains("metric 'process-launches' class 'ClassC'", audit.Detail);
    }

    [Fact]
    public void Filing_WorkerUsageWithoutIntegration_CapturesUnavailableBaseline()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var brief = Brief("metric: worker-turns-per-session; direction: decrease; target: 20%; window: 5 sessions");

        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, null);

        Assert.NotNull(filing);
        Assert.Equal(new OutcomeMetricBaseline(new("worker-turns-per-session", "decrease", "20%", 5),
            null, 0, "awaiting-integration"), Assert.Single(filing.Baselines));
        Assert.False(File.Exists(fixture.Workspace.ConductEventsLogPath));
    }

    [Fact]
    public void Filing_NoneDeclaration_ReturnsWithoutBaseline()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var brief = Brief("metric: none; reason: Documentation cannot be measured by a gate");

        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", brief, null, fixture.Workspace, null);

        Assert.Null(filing);
        Assert.False(File.Exists(fixture.Workspace.ConductEventsLogPath));
    }

    private static string Brief(params string[] declarations) =>
        "Expected effect: cheaper gate execution\n## Outcome metric\n" + string.Join('\n', declarations);

    private static string PrimaryMetric(string name, string testClass) =>
        $"metric: {name}; direction: decrease; target: 20%; window: 3 gates; class: {testClass}";

    private static void WriteGates(OrchestratorWorkspace workspace, params string[] summaryLines)
    {
        var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var serial = 1; serial <= 3; serial++)
        {
            var recordedAt = start.AddDays(serial);
            var attemptId = FormattableString.Invariant($"fixture-gate-{recordedAt:yyyyMMddHHmmssfff}-{serial:x32}");
            var directory = Directory.CreateDirectory(Path.Combine(workspace.OrchestratorDirectory,
                "acceptance-gate-attempts", serial % 2 == 0 ? "solo" : "train"));
            var prefix = Path.Combine(directory.FullName, attemptId);
            var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attemptId, ["test-lane"], [])
            {
                SelectedExecution = CostGoalOutcomeBaselineTests.Selection(40, 3, null)
            };
            File.WriteAllText(prefix + AcceptanceGateLanePlan.ArtifactSuffix, plan.ToJson());
            var verification = new AcceptanceVerificationResult(true, false, 0, null,
                TestResultPaths: [prefix + ".test-lane.trx"]);
            AcceptanceAttemptResultRecord.Write(prefix + ".result.json",
                AcceptanceAttemptResultRecord.ForVerification(verification, null, null));
            if (summaryLines.Length > 0)
                File.WriteAllLines(prefix + ".test-lane.launch-lock-summary.txt", summaryLines);
        }
    }
}
