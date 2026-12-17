using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.WorkerBuildTerminalDecision;

// Parallel-safe: synthetic receipt rows, fixed observations, and a fixture-owned repository and ledger.
public sealed class WorkerBuildBudgetSizingTests
{
    private static readonly TimeSpan Floor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(60);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Size_MeasuredProjects_AppliesHeadroomWithinBounds(int projectCount)
    {
        var projects = Enumerable.Range(1, projectCount).Select(i => $"src/Project{i}.csproj").ToArray();
        var measuredSum = TimeSpan.FromMinutes(2 * projectCount);

        var result = WorkerBuildBudgetSizing.Size(projects, [Row(measuredSum.TotalMilliseconds, projects)], Floor, Ceiling);

        Assert.True(result.Budget > measuredSum);
        Assert.InRange(result.Budget, Floor, Ceiling);
        Assert.Equal(TimeSpan.FromMinutes(3 * projectCount), result.Budget);
        Assert.Contains("branch=sized", result.Derivation);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40_000)]
    public void Size_ObservedCostAtOrBelowFloor_AppliesFloor(double wallMs)
    {
        var result = WorkerBuildBudgetSizing.Size(["a.csproj"], [Row(wallMs, ["a.csproj"])], Floor, Ceiling);

        Assert.Equal(Floor, result.Budget);
        Assert.Equal(1, result.RowsUsed);
        Assert.Equal(wallMs, Assert.Single(result.Estimates).MeanMilliseconds);
        Assert.Contains("branch=floor", result.Derivation);
    }

    [Theory]
    [InlineData(2_400_000)]
    [InlineData(double.MaxValue)]
    public void Size_ObservedCostAtOrAboveCeiling_AppliesCeiling(double wallMs)
    {
        var result = WorkerBuildBudgetSizing.Size(["a.csproj"], [Row(wallMs, ["a.csproj"])], Floor, Ceiling);

        Assert.Equal(Ceiling, result.Budget);
        Assert.Contains("branch=ceiling", result.Derivation);
    }

    [Fact]
    public void Size_NoUsableRows_AppliesFloorAndExplainsFallback()
    {
        var result = WorkerBuildBudgetSizing.Size(["a.csproj"], ["{", Row(900_000, [])], Floor, Ceiling);

        Assert.Equal(Floor, result.Budget);
        Assert.Equal(0, result.RowsUsed);
        Assert.Empty(result.Estimates);
        Assert.Contains("no usable history", result.Derivation);
    }

    [Fact]
    public void Size_NoRequiredProjects_AppliesFloorEvenWithUsableHistory()
    {
        var result = WorkerBuildBudgetSizing.Size([], [Row(900_000, ["a.csproj"])], Floor, Ceiling);

        Assert.Equal(Floor, result.Budget);
        Assert.Equal(1, result.RowsUsed);
        Assert.Empty(result.Estimates);
        Assert.Contains("branch=floor (no required projects)", result.Derivation);
    }

    [Fact]
    public void Size_IneligibleRows_DoNotChangeEstimatesOrBudget()
    {
        var projects = new[] { "src/A.csproj", "src/B.csproj" };
        var eligible = new[] { Row(240_000, projects), Row(180_000, [projects[0]], cache: "miss") };
        string[] mixed =
        [
            ..eligible,
            Row(900_000, projects, cache: "hit"),
            Row(900_000, projects, origin: "gate"),
            Row(900_000, projects, origin: "pre-review-evidence"),
            Row(900_000, projects)[..^1],
            "not json"
        ];

        var baseline = WorkerBuildBudgetSizing.Size(projects, eligible, Floor, Ceiling);
        var result = WorkerBuildBudgetSizing.Size(projects, mixed, Floor, Ceiling);

        Assert.Equal(eligible.Length, result.RowsUsed);
        Assert.Equal(baseline.Estimates.ToArray(), result.Estimates.ToArray());
        Assert.Equal(baseline.Budget, result.Budget);
        Assert.Equal(TimeSpan.FromSeconds(450), result.Budget);
    }

    [Fact]
    public void Size_UnseenProject_UsesLargestMeanAcrossAllEligibleRows()
    {
        var result = WorkerBuildBudgetSizing.Size(["src/A.csproj", "SRC\\a.csproj", "src/Unseen.csproj"],
            [Row(240_000, ["src/a.csproj", "src/B.csproj", "src/B.csproj"]), Row(135_000, ["src/C.csproj"])],
            Floor, Ceiling);

        Assert.Collection(result.Estimates,
            estimate => Assert.Equal(("src/A.csproj", 80_000d, true), estimate),
            estimate => Assert.Equal(("src/Unseen.csproj", 135_000d, false), estimate));
        Assert.Equal(TimeSpan.FromMilliseconds(322_500), result.Budget);
        Assert.Contains("src/Unseen.csproj=135000ms (unseen)", result.Derivation);
    }

    [Fact]
    public void Size_FractionalMeans_RoundsUpAfterSummingAndApplyingHeadroom()
    {
        var result = WorkerBuildBudgetSizing.Size(["a.csproj", "b.csproj"],
            [Row(1, ["a.csproj", "b.csproj", "c.csproj"]), Row(1.2501, ["b.csproj", "c.csproj", "d.csproj"])],
            TimeSpan.Zero, Ceiling);

        Assert.Equal(TimeSpan.FromTicks(11_251), result.Budget);
    }

    [Fact]
    public void Decide_CompileDeadline_ReportsAppliedBoundAndDerivation()
    {
        var requested = DateTimeOffset.UnixEpoch;
        var slot = requested.AddMinutes(1);
        WorkerBuildObservation[] observations =
        [
            new(WorkerBuildPhase.Requested, requested),
            new(WorkerBuildPhase.BuildSlotAcquired, slot),
            new(WorkerBuildPhase.CompilerStarted, slot)
        ];
        var budget = TimeSpan.FromMinutes(5);
        const string derivation = "sized from the prior eligible compile rows";

        var result = Decide(observations, ["a.csproj"], [null], StopCause.CompileDeadline,
            budget, slot + budget, budgetDerivation: derivation);

        Assert.Equal(WorkerBuildOutcome.TimeoutAfterStart, result.Outcome);
        Assert.StartsWith("Compile deadline 5m00s passed", result.Diagnostic);
        Assert.Contains(derivation, result.Diagnostic);
    }

    [Fact]
    public async Task Execute_SelectedSolution_SizesDeadlineFromAllRequiredProjects()
    {
        const string solution = "Fixture.slnx";
        string[] projects = [WorkerBuildRequestFixture.Project, WorkerBuildRequestFixture.OtherProject];
        using var fixture = new WorkerBuildRequestFixture(goalBranch: true, extraProject: true, isNonHome: true,
            seedRepository: root => File.WriteAllText(Path.Combine(root, solution), $"""
                <Solution>
                  <Project Path="{projects[0]}" />
                  <Project Path="{projects[1]}" />
                </Solution>
                """));
        var ledger = BuildReceiptLedger.ResolveStorePath(fixture.RepositoryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(ledger)!);
        File.WriteAllLines(ledger, [Row(TimeSpan.FromMinutes(12).TotalMilliseconds, projects)]);

        WorkerBuildInvocation? requested = null;
        var host = new WorkerBuildRequestHost(fixture.Reference, fixture.Time,
            observe: invocation => requested ??= invocation, storageRoot: fixture.Storage, buildLedger: new());
        using var process = Process.GetCurrentProcess();
        var worker = WorkerBuildRequestChannel.ReadIdentity(process);
        var response = await host.ExecuteAsync(new(1, "selected-solution-budget", [], "Debug", SelectTargets: true),
            worker, new CancellationToken(canceled: true));

        Assert.Equal(WorkerBuildOutcome.Cancelled, response.Outcome);
        Assert.NotNull(requested);
        Assert.Equal(projects, requested.Projects);
        Assert.Equal([solution], requested.BuildTargets);
        Assert.Equal(TimeSpan.FromMinutes(18), requested.Deadline - requested.Observations[0].At);
    }

    private static string Row(double wallMs, string[] projects, string cache = "none", string origin = "worker-check") =>
        new BuildReceipt(DateTimeOffset.UnixEpoch, "goal", origin, "digest", projects, wallMs, 0, null, cache).ToJson();
}
