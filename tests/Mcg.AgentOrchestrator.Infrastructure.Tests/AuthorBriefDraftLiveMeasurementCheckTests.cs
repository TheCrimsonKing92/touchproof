using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: draft validation uses only a local fake repository.
public sealed class AuthorBriefDraftLiveMeasurementCheckTests
{
    private const string Count = "Gate CPU is unknown for 30 of 30 landings.";
    private const string Waiver = "metric: none; reason: no closed-set metric measures report completeness";
    private const string Owner = "Operator owns; Operator executes. REAL-WORLD-DEPENDENT.";
    private const string Command = "Run `orchestrator gate-stats landings --last 30` against live ledgers.";
    private const string Bar = "The unknown count is at most 0 of 30 landings.";

    private static string Brief(string premise = Count, string metric = Waiver, string extra = "") => $"""
        # Report gate CPU

        ## Measured premise
        {premise}

        ## Outcome metric
        {metric}

        ## Acceptance criteria
        1. Add a CPU fixture. Developer owns; Acceptance executes. TEST-VERIFIABLE.
        2. Check missing jobs in fixtures. Tester owns; Acceptance executes. TEST-VERIFIABLE.
        3. Check process counts in fixtures. Tester owns; Acceptance executes. TEST-VERIFIABLE.
        4. Review report diff. Reviewer owns; Reviewer executes. TEST-VERIFIABLE.
        5. Review scope diff. Reviewer owns; Reviewer executes. TEST-VERIFIABLE.
        {extra}
        """;

    private static AuthorBriefDraftCheck[] Checks(string markdown, bool costGoal = true) =>
        AuthorBriefDraftChecks.Run(markdown, CliAuthorDraftCommandTests.Fixture.MainSha,
            new CliAuthorDraftCommandTests.FakeRepository(), costGoal: costGoal).ToArray();

    private static AuthorBriefDraftCheck Check(string markdown, bool costGoal = true) =>
        Assert.Single(Checks(markdown, costGoal), check => check.Name == "live-measurement-criterion");

    [Fact]
    public void Run_CostWaiverWithLiveCountAndNoOperatorCriterion_Fails() =>
        Assert.False(Check(Brief()).Passed);

    [Fact]
    public void Run_OperatorOwnedLiveRerunCriterion_Passes() =>
        Assert.True(Check(Brief(extra: $"6. {Command}\n   {Bar}\n   {Owner}")).Passed);

    [Theory]
    [InlineData("Build with `dotnet build -c Release`")]
    [InlineData("Run the candidate build with --configuration Release")]
    public void Run_LiveReportAfterBuildCommand_Passes(string build)
    {
        var criterion = $"6. {build}, then run `orchestrator gate-stats landings --last 30` against live ledgers. {Bar} {Owner}";
        Assert.True(Check(Brief(extra: criterion)).Passed);
    }

    [Fact]
    public void Run_OperatorCriterionWithoutNumericBar_Fails() =>
        Assert.False(Check(Brief(extra: $"6. {Command} {Count} {Owner}")).Passed);

    [Fact]
    public void Run_OperatorLineNotAtCriterionEnd_Fails() =>
        Assert.False(Check(Brief(extra: $"6. {Command} {Bar} {Owner}\nMore work follows.")).Passed);

    [Theory]
    [InlineData("6. Run `report fixtures`. Unknown count = 0.")]
    [InlineData("6. Run a live check. Unknown count = 0.")]
    [InlineData("6. Run `queue depth --live`. Queue depth = 0.")]
    [InlineData("6. Run `queue depth --live` for the last 30 landings. Queue depth = 0.")]
    [InlineData("6. Run `queue depth --live`. Unknown count = 0.")]
    [InlineData("6. Run `gate-stats landings --live`. Queue depth = 0.")]
    [InlineData("6. Run `gate-stats landings --live --last 30`.\n7. Unknown count = 0.")]
    [InlineData("- Run `gate-stats landings --live`. Unknown count = 0.")]
    public void Run_IncompleteOrUnnumberedInstruction_Fails(string instruction) =>
        Assert.False(Check(Brief(extra: $"{instruction} {Owner}")).Passed);

    [Theory]
    [InlineData("queue time --live", "Queue time = 0.", false)]
    [InlineData("queue time --live", "Unknown count = 0.", false)]
    [InlineData("cpu time --live", "Queue time = 0.", false)]
    [InlineData("cpu time --live", "CPU time = 0.", true)]
    [InlineData("cpu time --live", "Unknown count = 0.", true)]
    public void Run_CpuTimeRequiresRelatedCommandAndBar(string command, string bar, bool expected)
    {
        var criterion = $"6. Run `{command}` for the last 30 landings. {bar} {Owner}";
        Assert.Equal(expected, Check(Brief("Gate CPU time is unknown for 30 of 30 landings.", extra: criterion)).Passed);
    }

    [Theory]
    [InlineData("queue time --live --windows", "Windows queue time = 0.", false)]
    [InlineData("queue time --live --windows", "CPU time = 0.", false)]
    [InlineData("cpu time --live --windows", "Windows queue time = 0.", false)]
    [InlineData("cpu time --live --windows", "CPU time = 0.", true)]
    public void Run_WindowsCpuTimeRequiresRelatedCommandAndBar(string command, string bar, bool expected)
    {
        const string premise = "Gate CPU time is unknown for 30 of 30 landings on Windows.";
        var criterion = $"6. Run `{command}`. {bar} {Owner}";
        Assert.Equal(expected, Check(Brief(premise, extra: criterion)).Passed);
    }

    [Theory]
    [InlineData("disk usage --live", "Disk usage = 0.", false)]
    [InlineData("disk usage --live", "Unknown count = 0.", false)]
    [InlineData("cpu usage --live", "Disk usage = 0.", false)]
    [InlineData("cpu usage --live", "CPU usage = 0.", true)]
    [InlineData("cpu usage --live", "Unknown count = 0.", true)]
    public void Run_CpuUsageRequiresRelatedCommandAndBar(string command, string bar, bool expected)
    {
        var criterion = $"6. Run `{command}` for the last 30 landings. {bar} {Owner}";
        Assert.Equal(expected, Check(Brief("Gate CPU usage is unknown for 30 of 30 landings.", extra: criterion)).Passed);
    }

    [Theory]
    [InlineData("disk usage", "Production disk usage = 0.", false)]
    [InlineData("disk usage", "Unknown count = 0.", false)]
    [InlineData("cpu usage", "Production disk usage = 0.", false)]
    [InlineData("cpu usage", "Unknown count = 0.", true)]
    public void Run_ProductionCpuUsageRequiresRelatedCommandAndBar(string command, string bar, bool expected)
    {
        const string premise = "Gate CPU usage is unknown for 30 of 30 landings in production.";
        var criterion = $"6. Run `{command} --live --production` for the last 30 landings. {bar} {Owner}";
        Assert.Equal(expected, Check(Brief(premise, extra: criterion)).Passed);
    }

    [Theory]
    [InlineData("disk usage", "Windows disk usage = 0.", false)]
    [InlineData("disk usage", "Unknown count = 0.", false)]
    [InlineData("cpu usage", "Windows disk usage = 0.", false)]
    [InlineData("cpu usage", "Unknown count = 0.", true)]
    public void Run_WindowsCpuUsageRequiresRelatedCommandAndBar(string command, string bar, bool expected)
    {
        const string premise = "Gate CPU usage is unknown for 30 of 30 landings on Windows.";
        var criterion = $"6. Run `{command} --live --windows`. {bar} {Owner}";
        Assert.Equal(expected, Check(Brief(premise, extra: criterion)).Passed);
    }

    [Fact]
    public void Run_WaiverWithoutLiveCount_Passes() =>
        Assert.True(Check(Brief("The report lacks CPU data.")).Passed);

    [Fact]
    public void Run_DatePercentileAndCoresAlone_IsNotALiveCount() =>
        Assert.True(Check(Brief("Sampling on 2026-12-26 reported about 10 cores at p95.")).Passed);

    [Fact]
    public void Run_CountOnlyInFencedBlock_Passes() =>
        Assert.True(Check(Brief($"\n```\n{Count}\n```")).Passed);

    [Fact]
    public void Run_NonCostBrief_Passes() =>
        Assert.True(Check(Brief(), false).Passed);

    [Fact]
    public void Run_ClosedSetMetric_Passes()
    {
        var markdown = Brief(metric: "metric: selection-milliseconds; direction: decrease; target: 20%; window: 5 gates");
        Assert.Single(CostGoalOutcomeMetric.Parse(markdown).Metrics);
        Assert.True(Check(markdown).Passed);
    }

    [Theory]
    [InlineData("13 of 16 gate attempts reported unknown.")]
    [InlineData("1,200.5 milliseconds per gate.")]
    [InlineData("Unknown for 30\nof 30 records.")]
    public void Run_ExpectedEffectWithCount_Fails(string premise) =>
        Assert.False(Check("Expected effect: lower cost\n" + Brief(premise), false).Passed);

    [Fact]
    public void Run_RegisteredDirectlyAfterCostGoalOutcomeMetric_AndDetailNamesWaiverAndCount()
    {
        var checks = Checks(Brief());
        var outcome = Assert.Single(checks, check => check.Name == "cost-goal-outcome-metric");
        Assert.True(outcome.Passed);
        var next = checks[Array.IndexOf(checks, outcome) + 1];
        Assert.Equal("live-measurement-criterion", next.Name);
        Assert.False(next.Passed);
        foreach (var text in new[] { Waiver, Count, "closed set", "candidate build", "live ledgers", "before merge", Owner })
            Assert.Contains(text, next.Detail);
    }

    [Fact]
    public void Run_Goal1f8bb452HistoricalLines_Fails()
    {
        const string premise = "Operator sampling on 2026-12-26 during one acceptance gate reported a nonOrchestrator residual of about 10 cores at p95 and no job CPU or processes created for any of 30 recent landings.";
        const string metric = "metric: none; reason: this goal makes an existing report show gate CPU and process counts that are currently unknown, and no closed-set metric measures report completeness.";
        var check = Check(Brief(premise, metric));
        Assert.False(check.Passed);
        Assert.Contains(premise, check.Detail);
        Assert.Contains(metric, check.Detail);
    }
}
