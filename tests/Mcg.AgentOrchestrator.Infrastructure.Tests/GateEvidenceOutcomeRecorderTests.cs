using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.ReadModels;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each instance owns its portfolio, operator artifacts and evidence directory.
public sealed class GateEvidenceOutcomeRecorderTests : IDisposable
{
    private const string First = "operator-gate-20261207002300000-00000000000000000000000000000001";
    private const string Second = "operator-gate-20261207002400000-00000000000000000000000000000002";
    private readonly string root = Path.Combine(Path.GetTempPath(), "gate-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset start = new(2026, 12, 7, 0, 23, 0, TimeSpan.Zero);
    private readonly List<string> progress = [];
    private string Portfolio => Path.Combine(root, "portfolio.db");
    private string Folder => Path.Combine(root, "operator-evidence", "efficiency-outcomes");
    private GateEvidenceOutcomeRecorder Recorder => new(Portfolio, root, null, progress.Add);

    private async Task<string> Define()
    {
        Directory.CreateDirectory(root);
        var epic = await new PortfolioStore(Portfolio).AddEpicAsync("Cost", description: "Verification costs");
        var definition = new EpicOutcomeDefinition(1, 0, "Control launches",
            [new("git", "Git launches", "file-sha256", "gate", new("full-run-git-launches", 100)),
             new("manual", "Manual check", "file-sha256", "operator")]);
        await new EpicPlanStore(Portfolio).DefineOutcomeAsync(epic.Id, definition, "define",
            new("owner", OperatorActorKind.Human, "cli", AuthorizationTier.Mutate));
        return epic.Id;
    }

    private async Task<EpicOutcomeHistory> History(string epicId) =>
        (await EpicPlanStore.OpenReadOnly(Portfolio).LoadAsync(epicId)).Outcome!;

    private string Summary(string attempt, int lane, int git)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "acceptance-gate-attempts", "operator"));
        var path = Path.Combine(directory.FullName, $"{attempt}.lane-{lane}.launch-lock-summary.txt");
        File.WriteAllLines(path, ["LAUNCH_LOCK_SUMMARY pid=42 launches=120",
            FormattableString.Invariant($"LAUNCH_LOCK_BY_IMAGE pid=42 class=a git={git} powershell=0 pwsh=0 icacls=0 cmd=0 dotnet=0 other=0")]);
        return path;
    }

    [Fact]
    public async Task Completion_at_maximum_then_one_over_writes_hashed_receipts_and_supersedes()
    {
        var epic = await Define();
        Summary(First, 0, 40);
        Summary(First, 1, 60);
        await Recorder.RecordCompletionAsync(new("abc", start, 30), start.AddSeconds(10));
        var first = Assert.Single((await History(epic)).Observations);
        Assert.True(first.Met);
        AssertReceipt(first, First, 100);

        await Recorder.RecordAsync(Second, [Summary(Second, 0, 101)], start.AddMinutes(1));
        var history = await History(epic);
        Assert.Equal(2, history.Observations.Count);
        var second = Assert.Single(history.Observations, item => item.Sequence == 2);
        Assert.False(second.Met);
        AssertReceipt(second, Second, 101);
        Assert.Equal(first.ReceiptId, Assert.Single(second.SupersedesReceiptIds));
        var projection = EpicOutcomeEvaluator.Evaluate(history, EpicOutcomeReceipts.Problem);
        var git = Assert.Single(projection.Requirements, item => item.Id == "git");
        Assert.Equal(second.ReceiptId, Assert.Single(git.ReceiptIds));
        Assert.Equal(EpicOutcomeState.Unmet, projection.State);
        Assert.DoesNotContain("ambiguous-provenance", projection.Reasons);
    }

    private void AssertReceipt(EpicOutcomeObservation observation, string attempt, int value)
    {
        var path = observation.Source.Locator;
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Folder, Path.GetDirectoryName(path));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), observation.Source.Sha256);
        using var receipt = JsonDocument.Parse(bytes);
        var json = receipt.RootElement;
        Assert.Equal(value, json.GetProperty("value").GetInt32());
        Assert.Equal(100, json.GetProperty("maximum").GetDecimal());
        Assert.Equal(1, json.GetProperty("window").GetProperty("count").GetInt32());
        Assert.Equal(attempt, Assert.Single(json.GetProperty("sourceAttemptIds").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Replay_preserves_one_receipt_and_skips_manual_requirement()
    {
        var epic = await Define();
        var path = Summary(First, 0, 60);
        await Recorder.RecordAsync(First, [path, Path.Combine(root, ".", Path.GetRelativePath(root, path))], start);
        var original = Assert.Single((await History(epic)).Observations);
        Assert.Equal("git", original.RequirementId);
        AssertReceipt(original, First, 60);
        File.Delete(path);
        await Recorder.RecordAsync(First, [path], start.AddMinutes(1));
        var history = await History(epic);
        Assert.Equal(original.ReceiptId, Assert.Single(history.Observations).ReceiptId);
        Assert.DoesNotContain(history.Observations, item => item.RequirementId == "manual");
        Assert.Equal(original.Source.Locator, Assert.Single(Directory.GetFiles(Folder)));
        AssertReceipt(original, First, 60);
        Assert.Contains(progress, line => line.Contains("result=replayed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_input_and_conflicting_receipt_fail_without_observations()
    {
        var epic = await Define();
        var recorder = Recorder;
        await Assert.ThrowsAsync<ArgumentException>(() => recorder.RecordAsync("../outside", [], start));
        await recorder.RecordAsync(First, [], start);
        await recorder.RecordAsync(First, [Summary(First, 0, 121)], start);
        Assert.Empty((await History(epic)).Observations);
        Assert.False(Directory.Exists(Folder));
        Assert.Equal(2, progress.Count);
        Assert.All(progress, line => Assert.Contains("result=failed", line));

        var valid = Summary(First, 0, 90);
        await recorder.RecordAsync(First, [valid], start);
        var receipt = Assert.Single(Directory.GetFiles(Folder));
        File.WriteAllText(receipt, "changed");
        await recorder.RecordAsync(First, [valid], start);
        Assert.Contains("result=failed", progress.Last());
        Assert.Equal("changed", File.ReadAllText(receipt));
        Assert.Single((await History(epic)).Observations);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
