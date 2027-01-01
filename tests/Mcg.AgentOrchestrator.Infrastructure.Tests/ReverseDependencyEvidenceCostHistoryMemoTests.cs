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

    [Fact]
    public void Second_read_over_past_dated_directories_lists_no_directories()
    {
        using var fixture = new ReceiptFixture();
        var listed = new List<string>();
        var memo = PastDatedMemo(fixture, listed);
        var opens = new List<string>();
        var first = Observe(fixture, memo, opens);
        Assert.Null(first.UnavailableReason);
        Assert.Equal(3, listed.Count);
        Assert.Equal(20, opens.Count);

        listed.Clear();
        opens.Clear();
        Assert.Equal(first, Observe(fixture, memo, opens));
        Assert.Empty(listed);
        Assert.Empty(opens);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("add-nested")]
    [InlineData("remove")]
    [InlineData("rename")]
    [InlineData("rewrite")]
    public void Only_changed_directories_are_relisted(string change)
    {
        using var fixture = new ReceiptFixture();
        var listed = new List<string>();
        var memo = PastDatedMemo(fixture, listed);
        var first = Read(fixture, memo);
        Assert.Null(first.UnavailableReason);
        listed.Clear();

        var failing = fixture.InWindowPaths[1];
        var nested = Path.GetDirectoryName(failing)!;
        var goal = Path.GetDirectoryName(nested)!;
        var changed = Baseline.AddDays(1);
        var later = fixture.Now.UtcDateTime;
        string[] expectedListings;
        switch (change)
        {
            case "add":
            case "add-nested":
                var target = change == "add" ? goal : Directory.CreateDirectory(Path.Combine(goal, "fresh")).FullName;
                var added = Path.Combine(target, "added.attempt.json");
                Rewrite(added, File.ReadAllText(failing), "attemptId", "added", later);
                Write(ResultPath(added), File.ReadAllText(ResultPath(failing)), later);
                Directory.SetLastWriteTimeUtc(goal, changed);
                Directory.SetLastWriteTimeUtc(target, changed);
                expectedListings = change == "add" ? [goal] : [goal, target];
                break;
            case "remove":
                File.Delete(failing);
                Directory.SetLastWriteTimeUtc(nested, changed);
                expectedListings = [nested];
                break;
            case "rename":
                File.Move(failing, Path.Combine(nested, "renamed.attempt.json"));
                Directory.SetLastWriteTimeUtc(nested, changed);
                expectedListings = [nested];
                break;
            case "rewrite":
                Rewrite(failing, File.ReadAllText(failing), "kind", "other", later);
                Directory.SetLastWriteTimeUtc(nested, Baseline);
                expectedListings = [];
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
        Assert.Equal(expectedListings, listed);
        if (change == "rewrite") Assert.Contains(failing, opens);
    }

    [Fact]
    public void Same_candidate_and_reordered_changed_files_read_gate_classes_once()
    {
        using var fixture = new ReceiptFixture();
        var calls = 0;
        var gates = new ReverseDependencyEvidenceGateClassMemo((root, files, home, texts) =>
        {
            calls++;
            return ReverseDependencyEvidenceGateClasses.Read(root, files, home, texts);
        });
        var candidate = new string('a', 40);
        var attempts = new ReverseDependencyEvidenceAttemptReceiptMemo();
        ReverseDependencyEvidenceCostInputs? first = null;
        ReverseDependencyEvidenceCostInputs? reordered = null;
        var (kernel, _) = SimpleGoal();
        var driver = MakeDriver(createWorkspace: _ =>
        {
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(candidate);
            first = ReadCandidate(["src/Widget.cs", "src/Other.cs"]);
            reordered = ReadCandidate(["src/Other.cs", "src/Widget.cs"]);
            return fixture.Root;
        });
        var tick = ConductorLoopStepFixture.OneTick(new ConductorBatchLoop(), kernel, driver);
        Assert.NotNull(first);
        Assert.Null(first.UnavailableReason);
        Assert.Equal(first, reordered);
        var line = ConductorLoopStepFixture.Phase(tick, "per-goal-walk");
        var totals = line.Split(" walk_substeps=")[1].Split(' ')[0].Split(',');
        var total = Assert.Single(totals, value => value.Split(':')[0] == "cost-history-gate-classes");
        Assert.Equal("2", total.Split(':')[3]);
        Assert.Equal(1, calls);

        ReverseDependencyEvidenceCostInputs ReadCandidate(string[] files) =>
            ReverseDependencyEvidenceCostHistory.Read(fixture.Root, fixture.StateRoot, ["Selected"], files,
                fixture.Root, () => fixture.Now, memo: attempts, candidateSha: candidate, gateClassMemo: gates);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Blank_project_home_shares_the_absent_home_key(string home)
    {
        var calls = 0;
        var memo = new ReverseDependencyEvidenceGateClassMemo((_, _, _, _) =>
        {
            calls++;
            return ["Selected"];
        });
        memo.Read("repo", ["A"], home, "abc");
        memo.Read("repo", ["A"], null, "abc");
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Candidate_read_uses_supplied_source_texts_and_reuses_the_result()
    {
        var texts = new SelectionSourceTexts();
        var calls = 0;
        var memo = new ReverseDependencyEvidenceGateClassMemo((_, _, _, supplied) =>
        {
            Assert.Same(texts, supplied);
            calls++;
            return ["Selected"];
        });
        memo.Read("repo", ["A"], "home", "abc", texts);
        memo.Read("repo", ["A"], "home", "abc", texts);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Differing_key_component_reads_gate_classes_again()
    {
        var calls = 0;
        var memo = new ReverseDependencyEvidenceGateClassMemo((_, _, _, _) =>
        {
            calls++;
            return ["Selected"];
        });
        memo.Read("repo", ["A"], "home", "abc");
        Assert.Equal(1, calls);
        memo.Read("repo", ["A", "B"], "home", "abc");
        Assert.Equal(2, calls);
        memo.Read("repo", ["A"], "home", "ABC");
        Assert.Equal(3, calls);
        memo.Read("repo", ["A"], "other", "abc");
        Assert.Equal(4, calls);
        memo.Read("other", ["A"], "home", "abc");
        Assert.Equal(5, calls);
        memo.Read("repo", ["A", "A"], "home", "abc");
        Assert.Equal(5, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Candidate_less_reads_are_never_reused(string? candidate)
    {
        var calls = 0;
        var memo = new ReverseDependencyEvidenceGateClassMemo((_, _, _, _) =>
        {
            calls++;
            return ["Selected"];
        });
        memo.Read("repo", ["A"], "home", candidate);
        memo.Read("repo", ["A"], "home", candidate);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Throwing_gate_class_read_is_not_stored()
    {
        var calls = 0;
        var memo = new ReverseDependencyEvidenceGateClassMemo((_, _, _, _) =>
        {
            if (++calls == 1) throw new InvalidOperationException("scan failed");
            return ["Selected"];
        });
        Assert.Throws<InvalidOperationException>(() => memo.Read("repo", ["A"], "home", "abc"));
        Assert.Equal("Selected", Assert.Single(memo.Read("repo", ["A"], "home", "abc")));
        Assert.Equal("Selected", Assert.Single(memo.Read("repo", ["A"], "home", "abc")));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Memoized_gate_classes_match_uncached_history_on_first_and_repeated_read()
    {
        using var fixture = new ReceiptFixture();
        var gates = new ReverseDependencyEvidenceGateClassMemo();
        var attempts = new ReverseDependencyEvidenceAttemptReceiptMemo();
        var expected = PreChangeReverseDependencyEvidenceCostHistory.Read(
            fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"], fixture.Root, () => fixture.Now);
        Assert.Null(expected.UnavailableReason);
        Assert.Equal(0.5, expected.FailureRate);
        Assert.Equal(expected, ReadCandidate());
        Assert.Equal(expected, ReadCandidate());

        ReverseDependencyEvidenceCostInputs ReadCandidate() =>
            ReverseDependencyEvidenceCostHistory.Read(fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"],
                fixture.Root, () => fixture.Now, memo: attempts, candidateSha: new string('b', 40), gateClassMemo: gates);
    }

    private static readonly DateTime Baseline = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ReverseDependencyEvidenceAttemptReceiptMemo PastDatedMemo(ReceiptFixture fixture, List<string> listed)
    {
        var goal = Path.Combine(fixture.AttemptsRoot, "goal");
        Directory.SetLastWriteTimeUtc(Path.Combine(goal, "nested"), Baseline);
        Directory.SetLastWriteTimeUtc(goal, Baseline);
        Directory.SetLastWriteTimeUtc(fixture.AttemptsRoot, Baseline);
        return new(directory =>
        {
            listed.Add(directory);
            return ReverseDependencyEvidenceAttemptReceiptMemo.ListDirectory(directory);
        });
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
