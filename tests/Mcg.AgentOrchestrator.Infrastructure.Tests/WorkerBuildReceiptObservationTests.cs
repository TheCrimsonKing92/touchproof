using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorkerBuildReceiptObservationTests : IDisposable
{
    private const string LegacyRow = """
        {"recorded_at":"2026-12-01T00:00:00Z","goal_id":"goal","origin":"worker-check","tree_digest":"digest","projects":["project.csproj"],"wall_ms":1000,"cpu_ms":null,"cpu_ms_unavailable_reason":"accounting-unavailable","cache":"none","version":1}
        """;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("worker-build-receipt-");

    [Theory]
    [InlineData(WorkerBuildOutputPublication.Published)]
    [InlineData(WorkerBuildOutputPublication.SkippedCompilerFailed)]
    [InlineData(WorkerBuildOutputPublication.SkippedCandidateChanged)]
    [InlineData(WorkerBuildOutputPublication.SkippedIdentityIncomplete)]
    [InlineData(WorkerBuildOutputPublication.SkippedAlreadyStored)]
    [InlineData(WorkerBuildOutputPublication.SkippedNoMatchingAcceptanceCheck)]
    [InlineData(WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers)]
    [InlineData(WorkerBuildOutputPublication.PublishFailed)]
    public void Record_RoundTripsPublicationInRefusalReason(string publication)
    {
        var receipt = Record(publication, null);
        Assert.Equal("none", receipt.Cache);
        Assert.Equal(publication, receipt.RefusalReason);
    }

    [Fact]
    public void Record_RoundTripsRestoreMiss()
    {
        var receipt = Record("test-publication", new(TreeBuildOutputRefusal.NotFound));
        Assert.Equal("miss", receipt.Cache);
        Assert.Equal("test-publication restore=not-found", receipt.RefusalReason);
    }

    [Fact]
    public void Record_RestoredSuccessWithoutCompilerWritesHitWithZeroCpu()
    {
        var receipt = Record(WorkerBuildOutputPublication.SkippedAlreadyStored, new(null, 2), restored: true);
        Assert.Equal("hit", receipt.Cache);
        Assert.Equal(WorkerBuildOutputPublication.SkippedAlreadyStored, receipt.RefusalReason);
        Assert.Equal(0d, receipt.CpuMs);
        Assert.Null(receipt.CpuMsUnavailableReason);
        Assert.Equal(1000d, receipt.WallMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Record_AppliedBudget_RoundTripsForCompiledAndRestoredRows(bool restored)
    {
        var applied = TimeSpan.FromMilliseconds(720_125);
        const string derivation = "projects=1 rows=3 factor=1.5 branch=sized";
        var receipt = Record("test-publication", null, restored, new(applied, derivation, 3, []));

        Assert.Equal(restored ? "hit" : "none", receipt.Cache);
        Assert.Equal(new BuildReceiptBudget(applied.TotalMilliseconds, derivation), receipt.Budget);
    }

    [Fact]
    public void TryParse_LegacyRowWithoutBudget_AcceptsAndOmitsBudgetOnWrite()
    {
        Assert.True(BuildReceipt.TryParse(LegacyRow, out var receipt));
        Assert.NotNull(receipt);
        Assert.Null(receipt.Budget);
        Assert.DoesNotContain("\"budget\"", receipt.ToJson());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"derivation":"sized"}""")]
    [InlineData("""{"budget_ms":1000}""")]
    [InlineData("""{"budget_ms":-1,"derivation":"sized"}""")]
    [InlineData("""{"budget_ms":1e309,"derivation":"sized"}""")]
    [InlineData("""{"budget_ms":1000,"derivation":" "}""")]
    [InlineData("""{"budget_ms":1000,"derivation":"first\nsecond"}""")]
    public void TryParse_MalformedBudget_RejectsRow(string budgetJson)
    {
        var line = LegacyRow[..^1] + ",\"budget\":" + budgetJson + "}";

        Assert.False(BuildReceipt.TryParse(line, out var receipt));
        Assert.Null(receipt);
    }

    private BuildReceipt Record(string publication, TreeBuildOutputRestore? restore, bool restored = false,
        WorkerBuildBudgetSizing.Result? budget = null)
    {
        var at = DateTimeOffset.UnixEpoch;
        var process = new WorkerBuildProcess(1, at, "dotnet");
        var digest = BuildReceipt.Digest(new string('c', 40));
        var completed = new WorkerBuildObservation(WorkerBuildPhase.Completed, at.AddSeconds(1));
        WorkerBuildObservation[] observations = restored
            ? [new(WorkerBuildPhase.BuildSlotAcquired, at),
                new(WorkerBuildPhase.OutputsRestored, completed.At, new(digest, new string('a', 64))), completed]
            : [new(WorkerBuildPhase.CompilerStarted, at), completed];
        var invocation = new WorkerBuildInvocation("invocation", "request", "goal", "task", at, "dispatch",
            _root.FullName, digest, "scope", ["project.csproj"], "Debug", at.AddMinutes(1), process, process,
            "admission", 1, 1, observations, Children: restored ? [] : [process], Outcome: WorkerBuildOutcome.Success,
            CompilerExitCode: restored ? null : 0);
        invocation.RequireValid();
        var rows = new List<string>();
        var observation = new WorkerBuildReceiptObservation(new BuildReceiptLedger((_, line) => rows.Add(line)));

        observation.Record(invocation, publication, restore, budget: budget);

        var row = Assert.Single(rows);
        Assert.True(BuildReceipt.TryParse(row, out var receipt));
        Assert.Equal("worker-check", receipt!.Origin);
        return receipt;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
