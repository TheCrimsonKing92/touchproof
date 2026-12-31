using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using ReceiptFixture = ReverseDependencyEvidenceCostHistoryAgeBoundTests.ReceiptFixture;

public sealed class ReverseDependencyEvidenceCostHistoryMemoTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void Walk_records_each_history_substep_once_per_read()
    {
        using var fixture = new ReceiptFixture();
        var memo = new ReverseDependencyEvidenceAttemptReceiptMemo();
        var (kernel, _) = SimpleGoal();
        var driver = MakeDriver(createWorkspace: _ =>
        {
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(new string('a', 40));
            var first = Read(fixture, memo);
            Assert.Null(first.UnavailableReason);
            Assert.Equal(first, Read(fixture, memo));
            return fixture.Root;
        });
        var tick = ConductorLoopStepFixture.OneTick(new ConductorBatchLoop(), kernel, driver);
        var line = ConductorLoopStepFixture.Phase(tick, "per-goal-walk");
        var totals = line.Split(" walk_substeps=")[1].Split(' ')[0].Split(',');
        foreach (var name in new[] { "cost-history-settings", "cost-history-medians", "cost-history-gate-classes", "cost-history-attempts" })
        {
            var total = Assert.Single(totals, value => value.Split(':')[0] == name);
            Assert.Equal("2", total.Split(':')[3]);
        }
    }

    [Fact]
    public void Second_read_opens_no_unchanged_receipts()
    {
        using var fixture = new ReceiptFixture();
        var memo = new ReverseDependencyEvidenceAttemptReceiptMemo();
        var opens = new List<string>();
        var first = Observe(fixture, memo, opens);
        Assert.Equal(0.5, first.FailureRate);
        var expected = fixture.InWindowPaths.SelectMany(path => new[] { path, ResultPath(path) });
        Assert.Equal(expected.Order(StringComparer.Ordinal), opens.Order(StringComparer.Ordinal));

        opens.Clear();
        Assert.Equal(first, Observe(fixture, memo, opens));
        Assert.Empty(opens);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("completed")]
    [InlineData("result-appears")]
    [InlineData("attempt-rewritten")]
    [InlineData("result-rewritten")]
    public void Changed_receipts_match_uncached_history(string change)
    {
        using var fixture = new ReceiptFixture();
        var memo = new ReverseDependencyEvidenceAttemptReceiptMemo();
        var passing = fixture.InWindowPaths[0];
        var failing = fixture.InWindowPaths[1];
        var result = ResultPath(failing);
        var failure = File.ReadAllText(result);
        var completed = File.ReadAllText(failing);
        var stamp = File.GetLastWriteTimeUtc(failing);
        var later = fixture.Now.UtcDateTime;
        if (change == "completed")
            Rewrite(failing, completed, "completedAt", null, stamp);
        if (change == "result-appears")
            File.Delete(result);

        var first = Read(fixture, memo);
        Assert.Null(first.UnavailableReason);
        switch (change)
        {
            case "new":
                var added = Path.Combine(fixture.AttemptsRoot, "added.attempt.json");
                Rewrite(added, completed, "attemptId", "added", later);
                Write(ResultPath(added), failure, later);
                break;
            case "completed":
                Write(failing, completed, stamp);
                break;
            case "result-appears":
                Write(result, failure, stamp);
                break;
            case "attempt-rewritten":
                Rewrite(failing, completed, "kind", "other", later);
                break;
            case "result-rewritten":
                Write(ResultPath(passing), failure, later);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        var opens = new List<string>();
        var second = Observe(fixture, memo, opens);
        var expected = PreChangeReverseDependencyEvidenceCostHistory.Read(
            fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"], fixture.Root, () => fixture.Now);
        Assert.Null(expected.UnavailableReason);
        Assert.NotEqual(first, expected);
        Assert.Equal(expected, second);
        if (change == "completed") Assert.Contains(failing, opens);
    }

    private static ReverseDependencyEvidenceCostInputs Read(ReceiptFixture fixture, ReverseDependencyEvidenceAttemptReceiptMemo memo) =>
        ReverseDependencyEvidenceCostHistory.Read(fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"],
            fixture.Root, () => fixture.Now, memo: memo);

    private static ReverseDependencyEvidenceCostInputs Observe(ReceiptFixture fixture,
        ReverseDependencyEvidenceAttemptReceiptMemo memo, List<string> opens) =>
        SelectionFileReadProbe.Observe((_, path, _) =>
        {
            if (path.EndsWith(".attempt.json", StringComparison.Ordinal) || path.EndsWith(".result.json", StringComparison.Ordinal))
                opens.Add(path);
        }, () => Read(fixture, memo));

    private static string ResultPath(string path) => path[..^".attempt.json".Length] + ".result.json";

    private static void Rewrite(string path, string original, string property, string? value, DateTime write)
    {
        var receipt = JsonNode.Parse(original)!.AsObject();
        receipt[property] = value;
        Write(path, receipt.ToJsonString(), write);
    }

    private static void Write(string path, string content, DateTime write)
    {
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, write);
    }
}
