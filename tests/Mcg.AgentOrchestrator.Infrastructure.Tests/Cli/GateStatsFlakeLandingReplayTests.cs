using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class GateStatsFlakeLandingReplayTests : CliTaskQueryTestSupport, IDisposable
{
    private const string Goal = "a123bcde123456789012345678901234";
    private const string First = "Fixture.FirstTests.First";
    private const string Second = "Fixture.FirstTests.Second";
    private const string ChangedPath = "src/CandidateChanged.cs";
    private const string TestProject = "tests/Fixture.Tests/Fixture.Tests.csproj";
    private const string MergeBase = "d3eb5f99a2abe1f9b7946a29c590ded784c12853";
    private const string MissingCandidate = "010b98bf24da86e8076183cf8439c442824da9ca";
    private const string Incomplete = "Incomplete gate failure or candidate evidence.";
    private const string FlakeLimit = "The gate exceeds the 5-test flake limit.";
    private static readonly DateTimeOffset Now = new(2001, 1, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, string> FixtureGitEnvironment = new Dictionary<string, string>
    {
        ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_AUTHOR_NAME"] = "Replay Fixture",
        ["GIT_AUTHOR_EMAIL"] = "replay@example.test",
        ["GIT_COMMITTER_NAME"] = "Replay Fixture",
        ["GIT_COMMITTER_EMAIL"] = "replay@example.test"
    };
    private readonly string _root = CreateTempDirectory();
    private string? _candidate;

    private OrchestratorWorkspace Workspace => OrchestratorWorkspace.ForDirectory(_root);
    private string ReceiptPath => GateLaneReceiptLedger.ResolveStorePath(Workspace.ExecutionDirectory);

    [Fact]
    public void Replay_CandidateAndMergeBasePassed_WouldLandWithIdentities()
    {
        WriteFailure("eligible", Now, Attribution(First), Attribution(Second));
        WritePlacement("eligible", "executor-west");
        WriteSource("tests/Fixture.Tests/FirstTests.cs", "namespace Fixture; public class FirstTests : CandidateChanged { }");

        var plain = Report();
        Assert.Contains("attempt=eligible\t", plain);
        Assert.Contains("executor=executor-west\t", plain);
        Assert.Contains($"failing_tests=[\"{First}\",\"{Second}\"]\t", plain);
        Assert.Contains("outcome=would-land\t", plain);
        Assert.Contains("examined=1\twould_land=1\trefused=0\tskipped=0", plain);

        var report = JsonReport();
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray());
        Assert.Equal("eligible", row.GetProperty("attempt").GetString());
        Assert.Equal("executor-west", row.GetProperty("executor").GetString());
        Assert.Equal(new[] { First, Second }, Strings(row, "failingTests"));
        Assert.Equal("would-land", row.GetProperty("outcome").GetString());
        Assert.Equal(1, report.GetProperty("totals").GetProperty("wouldLand").GetInt32());
    }

    [Fact]
    public void Replay_FailedCandidateRerun_RefusedUnderPolicyReason()
    {
        WriteFailure("failed-rerun", Now, Attribution(First), FailedRerun(Second));

        var report = JsonReport();
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray());
        Assert.Equal("refused", row.GetProperty("outcome").GetString());
        Assert.Equal(Incomplete, row.GetProperty("reason").GetString());
        AssertReason(report, "refusalReasons", Incomplete, 1);
        Assert.Equal(0, report.GetProperty("totals").GetProperty("wouldLand").GetInt32());
    }

    [Fact]
    public void Replay_SixDistinctFlakes_RefusedWithStabilizationCandidates()
    {
        var identities = Enumerable.Range(1, 6).Select(i => $"Fixture.FirstTests.Test{i}").ToArray();
        WriteFailure("above-limit", Now, identities.Select(identity => Attribution(identity)).ToArray());

        var row = Assert.Single(JsonReport().GetProperty("rows").EnumerateArray());
        Assert.Equal("refused", row.GetProperty("outcome").GetString());
        Assert.Equal(FlakeLimit, row.GetProperty("reason").GetString());
        Assert.Equal(identities, Strings(row, "stabilizationCandidates"));
        var plain = Report();
        Assert.Contains($"reason={FlakeLimit}\t", plain);
        Assert.Contains("stabilization_candidates=" + JsonSerializer.Serialize(identities, Json), plain);
    }

    [Fact]
    public void Replay_UnreadableEvidence_TotalsAndReasonsAgreeAcrossFormats()
    {
        WriteFailure("eligible", Now.AddHours(-5), Attribution(First));
        WriteFailure("failed-rerun", Now.AddHours(-4), FailedRerun(First));
        var missingCandidate = Failure("missing-candidate", MissingCandidate, Check(Attribution(First)));
        WriteAttempt(missingCandidate, Now.AddHours(-3));
        var check = Check(Attribution(First)) with { TestResultPaths = [Path.Combine(_root, "invalid.trx")] };
        File.WriteAllText(check.TestResultPaths![0], "not a TRX file");
        WriteAttempt(Failure("invalid-trx", FixtureCandidate, check), Now.AddHours(-2));
        var prefix = WriteFailure("broken-result", Now.AddHours(-1), Attribution(First));
        File.WriteAllText(prefix + ".result.json", "{invalid");

        var plain = Report();
        var report = JsonReport();
        var rows = report.GetProperty("rows").EnumerateArray().ToDictionary(row => row.GetProperty("attempt").GetString()!);
        AssertSkipped(rows["missing-candidate"], "candidate-source-unavailable");
        AssertSkipped(rows["invalid-trx"], "test-result-receipt-unavailable");
        AssertSkipped(rows["broken-result"], "result-unreadable");

        var totals = report.GetProperty("totals");
        var examined = totals.GetProperty("examined").GetInt32();
        var lands = totals.GetProperty("wouldLand").GetInt32();
        var refused = totals.GetProperty("refused").GetInt32();
        var skipped = totals.GetProperty("skipped").GetInt32();
        Assert.Equal((5, 1, 1, 3), (examined, lands, refused, skipped));
        Assert.Equal(rows.Count, examined);
        Assert.Equal(examined, lands + refused + skipped);
        Assert.Contains($"examined={examined}\twould_land={lands}\trefused={refused}\tskipped={skipped}", plain);
        AssertReason(report, "refusalReasons", Incomplete, 1);
        Assert.Contains($"refusal_reason={Incomplete}\tcount=1", plain);
        foreach (var reason in new[] { "candidate-source-unavailable", "test-result-receipt-unavailable", "result-unreadable" })
        {
            var count = AssertReason(report, "skipReasons", reason, 1);
            Assert.Contains($"skip_reason={reason}\tcount={count}", plain);
        }
    }

    [Fact]
    public void Replay_SeedsTemporaryCensus_LeavesLiveIndexByteIdentical()
    {
        WriteFailure("eligible", Now, Attribution(First));
        var path = AcceptanceFailingTestIndex.PathForOrchestratorDirectory(Workspace.OrchestratorDirectory);
        new AcceptanceFailingTestIndex(path).Append(
            Enumerable.Range(1, 3).Select(i => new AcceptanceFailingTestIndexRecord(
                AcceptanceFailingTestIndex.ContractVersion, AcceptanceFailingTestIndexKinds.GateCompleted,
                Goal, Now.AddHours(-i), CandidateSha: FixtureCandidate, GateAttemptId: $"live-{i}",
                CandidateRerunPassedTests: [First])).ToArray(),
            Now);
        var before = File.ReadAllBytes(path);
        Assert.NotEmpty(before);

        var row = Assert.Single(JsonReport().GetProperty("rows").EnumerateArray());

        Assert.Equal("would-land", row.GetProperty("outcome").GetString());
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Replay_OutOfWindowHistoryAndPassingGates_UsesCompletionOrder()
    {
        for (var i = 0; i < 3; i++)
            WriteFailure($"history-{i}", Now.AddDays(-8).AddHours(i), Attribution(First));
        WriteFailure("recurrent", Now.AddHours(-10), Attribution(First));
        for (var i = 9; i > 0; i--)
            WriteAttempt(new AcceptanceVerificationSummary(true, [], BranchHeadSha: FixtureCandidate, AttemptId: $"pass-{i}"),
                Now.AddHours(-i));
        // This attempt starts before the recurrent attempt but completes after the passing gates.
        WriteAttempt(Failure("after-passes", FixtureCandidate, Check(Attribution(First))),
            Now.AddHours(-11), Now);

        var report = JsonReport();

        Assert.Equal(7, report.GetProperty("window").GetProperty("windowDays").GetInt32());
        Assert.Collection(report.GetProperty("rows").EnumerateArray(), recurrent =>
        {
            Assert.Equal("recurrent", recurrent.GetProperty("attempt").GetString());
            Assert.Equal("refused", recurrent.GetProperty("outcome").GetString());
            Assert.Contains("recurrence limit", recurrent.GetProperty("reason").GetString());
            Assert.Equal(new[] { First }, Strings(recurrent, "stabilizationCandidates"));
        }, after =>
        {
            Assert.Equal("after-passes", after.GetProperty("attempt").GetString());
            Assert.Equal("would-land", after.GetProperty("outcome").GetString());
        });
    }

    [Fact]
    public void Replay_UnreadableEarlierCompletion_SkipsDependentDecision()
    {
        var prefix = WriteFailure("older", Now.AddDays(-8), Attribution(First));
        File.WriteAllText(prefix + ".result.json", "{invalid");
        WriteFailure("current", Now, Attribution(First));

        var row = Assert.Single(JsonReport().GetProperty("rows").EnumerateArray());
        AssertSkipped(row, "historical-census-unavailable");
    }

    [Fact]
    public void Replay_CancelledAttemptAfterFilledWindow_DecidesLaterFailure()
    {
        FillHistoryWindow();
        WriteCancelled("operator", Now.AddHours(-2), ConductorParallelAcceptanceAttemptOutcome.Cancelled,
            "operator-cancelled intent=candidate-superseded");
        WriteCancelled("untimed", null, null, null);
        WriteFailure("current", Now, Attribution(First));

        Assert.Collection(JsonReport().GetProperty("rows").EnumerateArray(), untimed =>
        {
            Assert.Equal("untimed", untimed.GetProperty("attempt").GetString());
            AssertSkipped(untimed, "cancelled");
        }, cancelled =>
        {
            Assert.Equal("operator", cancelled.GetProperty("attempt").GetString());
            AssertSkipped(cancelled, "cancelled");
        }, current =>
        {
            Assert.Equal("current", current.GetProperty("attempt").GetString());
            Assert.Contains(current.GetProperty("outcome").GetString(), new[] { "would-land", "refused" });
            Assert.NotEqual("historical-census-unavailable", current.GetProperty("reason").GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replay_CancelledAttempts_SkippedAsCancelledWithAgreeingTotals(bool writeReadableResults)
    {
        var operatorPrefix = WriteCancelled("operator", Now.AddHours(-2),
            ConductorParallelAcceptanceAttemptOutcome.Cancelled, "operator-cancelled intent=candidate-superseded");
        var holderPrefix = WriteCancelled("holder", Now.AddHours(-1),
            ConductorParallelAcceptanceAttemptOutcome.ProcessDied, "holder-tree-settled:Cancelled");
        if (writeReadableResults)
        {
            var withoutVerdict = new ConductorParallelAcceptanceRunArtifact("accepted", null, null, null, null,
                null, null, null, null, null);
            AcceptanceAttemptResultRecord.Write(operatorPrefix + ".result.json", withoutVerdict);
            AcceptanceAttemptResultRecord.Write(holderPrefix + ".result.json", withoutVerdict);
        }
        WriteFailure("current", Now, Attribution(First));

        var report = JsonReport();
        var rows = report.GetProperty("rows").EnumerateArray().ToDictionary(row => row.GetProperty("attempt").GetString()!);
        AssertSkipped(rows["operator"], "cancelled");
        AssertSkipped(rows["holder"], "cancelled");
        Assert.DoesNotContain(report.GetProperty("skipReasons").EnumerateArray(),
            reason => reason.GetProperty("reason").GetString() == "result-unreadable");
        AssertReason(report, "skipReasons", "cancelled", 2);

        var totals = report.GetProperty("totals");
        var examined = totals.GetProperty("examined").GetInt32();
        var lands = totals.GetProperty("wouldLand").GetInt32();
        var refused = totals.GetProperty("refused").GetInt32();
        var skipped = totals.GetProperty("skipped").GetInt32();
        Assert.Equal((3, 1, 0, 2), (examined, lands, refused, skipped));
        var plain = Report();
        Assert.Contains($"examined={examined}\twould_land={lands}\trefused={refused}\tskipped={skipped}", plain);
        Assert.Contains("skip_reason=cancelled\tcount=2", plain);
        Assert.DoesNotContain("result-unreadable", plain);
    }

    [Fact]
    public void Replay_DamagedResultAfterFilledWindow_SkipsHistoricalCensus()
    {
        FillHistoryWindow();
        var prefix = WriteCancelled("damaged", Now.AddHours(-2), ConductorParallelAcceptanceAttemptOutcome.Cancelled,
            "operator-cancelled intent=candidate-superseded");
        WriteFailure("current", Now, Attribution(First));

        var beforeDamage = JsonReport().GetProperty("rows").EnumerateArray().ToDictionary(row => row.GetProperty("attempt").GetString()!);
        AssertSkipped(beforeDamage["damaged"], "cancelled");
        Assert.Equal("would-land", beforeDamage["current"].GetProperty("outcome").GetString());

        File.WriteAllText(prefix + ".result.json", "{invalid");

        var afterDamage = JsonReport().GetProperty("rows").EnumerateArray().ToDictionary(row => row.GetProperty("attempt").GetString()!);
        AssertSkipped(afterDamage["damaged"], "result-unreadable");
        AssertSkipped(afterDamage["current"], "historical-census-unavailable");
    }

    [Fact]
    public void Replay_DispatchesFromGateStats()
    {
        var result = CaptureConsole(() =>
            CliGateStatsQueryCommand.Execute(["gate-stats", "flake-landing-replay", "--days", "1", "--json"], Workspace));
        using var report = JsonDocument.Parse(result);

        Assert.Equal("flake-landing-replay", report.RootElement.GetProperty("form").GetString());
        Assert.Equal(1, report.RootElement.GetProperty("window").GetProperty("windowDays").GetInt32());
        Assert.Empty(report.RootElement.GetProperty("rows").EnumerateArray());
    }

    private JsonElement JsonReport()
    {
        using var document = JsonDocument.Parse(Report("--json"));
        return document.RootElement.Clone();
    }

    private string Report(params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsFlakeLandingReplayCommand.Execute(["gate-stats", "flake-landing-replay", .. flags],
            Workspace.OrchestratorDirectory, Workspace.ExecutionDirectory, ReceiptPath, Now, output);
        return output.ToString();
    }

    private string WriteFailure(string id, DateTimeOffset start, params AcceptanceTestFailureAttribution[] attributions) =>
        WriteAttempt(Failure(id, FixtureCandidate, Check(attributions)), start);

    private void FillHistoryWindow()
    {
        var prefix = WriteFailure("older", Now.AddDays(-8), Attribution(First));
        File.WriteAllText(prefix + ".result.json", "{invalid");
        for (var i = 0; i < AcceptanceFlakeLandingPolicy.RecurrenceWindowGateCompletions; i++)
        {
            WriteAttempt(new AcceptanceVerificationSummary(true, [], BranchHeadSha: FixtureCandidate, AttemptId: $"pass-{i}"),
                Now.AddHours(-20 + i));
        }
    }

    private string WriteCancelled(string id, DateTimeOffset? start, ConductorParallelAcceptanceAttemptOutcome? outcome,
        string? detail)
    {
        var directory = Path.Combine(Workspace.OrchestratorDirectory, AcceptanceGateOutcomeLedger.AttemptRoot, Goal);
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, id);
        var metadata = new
        {
            GoalId = Goal, AttemptId = id, StartedAt = start, CompletedAt = start,
            Kind = AcceptanceAttemptResultRecord.GateDispatchKind, Outcome = outcome, Detail = detail
        };
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(metadata, Json));
        return prefix;
    }

    private static AcceptanceTestFailureAttribution Attribution(string identity) =>
        new(identity, AcceptanceTestFailureOrigin.UnconfirmedIntroduced, $"focused identity was green at merge-base {MergeBase}",
            new CandidateFailureRerunEvidence("Passed", "candidate-rerun.trx"));

    private static AcceptanceTestFailureAttribution FailedRerun(string identity) =>
        new(identity, AcceptanceTestFailureOrigin.Introduced, "", new CandidateFailureRerunEvidence("Failed", "failed.trx"));

    private static AcceptanceCheckResult Check(params AcceptanceTestFailureAttribution[] attributions) =>
        new("tests", false, 1, "assertion failed", TestProjectPath: TestProject,
            FailingTestIdentities: attributions.Select(attribution => attribution.TestIdentity).ToArray(),
            FailingTestAttributions: attributions);

    private static AcceptanceVerificationSummary Failure(string id, string candidate, AcceptanceCheckResult check) =>
        new(false, [check], FailedChecks: [check.Name], BranchHeadSha: candidate, MainHeadSha: MergeBase, AttemptId: id);

    private string WriteAttempt(AcceptanceVerificationSummary verdict, DateTimeOffset start, DateTimeOffset? completed = null)
    {
        var directory = Path.Combine(Workspace.OrchestratorDirectory, AcceptanceGateOutcomeLedger.AttemptRoot, Goal);
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, verdict.AttemptId!);
        var kind = AcceptanceAttemptResultRecord.GateDispatchKind;
        var metadata = new
        {
            GoalId = Goal, verdict.AttemptId, StartedAt = start, CompletedAt = completed ?? start, Kind = kind,
            verdict.BranchHeadSha, verdict.MainHeadSha, ScopePaths = new[] { ChangedPath }
        };
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(metadata, Json));
        AcceptanceAttemptResultRecord.Write(prefix + ".result.json", new("accepted", null, null, null, null, verdict,
            verdict.BranchHeadSha, verdict.MainHeadSha, null, null, DispatchKind: kind));
        return prefix;
    }

    private void WritePlacement(string id, string placement)
    {
        Assert.StartsWith(_root + Path.DirectorySeparatorChar, ReceiptPath, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(ReceiptPath)!);
        File.AppendAllText(ReceiptPath, JsonSerializer.Serialize(new { goal_id = Goal, attempt_id = id, placement }, Json) +
            Environment.NewLine);
    }

    // Each test owns its git repository, config and receipts under its unique fixture root.
    private string FixtureCandidate
    {
        get
        {
            if (_candidate is not null)
                return _candidate;
            Git("init", "--quiet");
            WriteSource(ChangedPath, "namespace Fixture; public class CandidateChanged { }");
            WriteSource("tests/Fixture.Tests/FirstTests.cs", "namespace Fixture; public class FirstTests { }");
            Git("add", "--", "src", "tests");
            Git("-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Record candidate sources");
            _candidate = Git("rev-parse", "HEAD");
            return _candidate;
        }
    }

    private string Git(params string[] args)
    {
        var result = GitCli.RunWithEnvironment(Workspace.ExecutionDirectory, FixtureGitEnvironment, args);
        Assert.True(result.ProcessStarted && result.Succeeded && !result.DrainTimedOut,
            $"Fixture git {string.Join(' ', args)} failed (exit={result.ExitCode}): {result.Error}");
        return result.Output.Trim();
    }

    private void WriteSource(string relativePath, string source)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
    }

    private static string?[] Strings(JsonElement row, string property) =>
        row.GetProperty(property).EnumerateArray().Select(value => value.GetString()).ToArray();

    private static int AssertReason(JsonElement report, string property, string reason, int expected)
    {
        var group = Assert.Single(report.GetProperty(property).EnumerateArray(),
            entry => entry.GetProperty("reason").GetString() == reason);
        var count = group.GetProperty("count").GetInt32();
        Assert.Equal(expected, count);
        return count;
    }

    private static void AssertSkipped(JsonElement row, string reason)
    {
        Assert.Equal("skipped", row.GetProperty("outcome").GetString());
        Assert.Equal(reason, row.GetProperty("reason").GetString());
    }

    public void Dispose() => RecursiveDirectoryRemoval.Delete(_root);
}
