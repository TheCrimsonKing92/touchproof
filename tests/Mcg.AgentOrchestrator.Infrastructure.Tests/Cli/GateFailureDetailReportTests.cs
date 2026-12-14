using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel safe: private artifact trees and stores, no processes, AsyncLocal console capture.
public sealed class GateFailureDetailReportTests : CliTaskQueryTestSupport
{
    private const string Lane = "infrastructure-tests-balanced-2";
    private const string Check = "infrastructure tests: Balanced 2";
    private const string Name = "Namespace.AttributedFailureAutoRouteScenarioTests.TrainRoutesOwnershipOrReachCulprit(ownership: True)";
    private const string Message = "Ownership probe timed out after 300000 ms";

    [Fact]
    public void DeniedFlake_TextAndJsonExposeDiagnosticsAndElevenAttemptHistory()
    {
        using var fixture = new Fixture();
        for (var index = 1; index <= 11; index++)
        {
            fixture.Accepted(index);
            fixture.Trx(index, Lane, 0, Name, index >= 10 ? "Failed" : "Passed");
        }
        fixture.Trx(11, Lane, 1, Name, "Passed");
        fixture.Artifact(11, ".out.log", $"LANE_RERUN lane=\"{Check}\" outcome=flake\n" +
            $"LANE_RERUN_CREDIT_DENIED lane=\"{Check}\" reason=no-cross-goal-history\n" +
            "LANE_RERUN_CREDIT_DENIED lane=\"unrelated lane\" reason=not-eligible\n");

        var report = fixture.Json(11);
        Assert.Equal(Fixture.Id(11), report.GetProperty("attemptId").GetString());
        Assert.Equal("flake-denied", report.GetProperty("cause").GetString());
        var verdict = report.GetProperty("verdictLine").GetString()!;
        Assert.Contains("Balanced 2", verdict);
        Assert.Contains("rerun 1 passed", verdict);
        Assert.Contains("no-cross-goal-history", verdict);
        Assert.DoesNotContain("unrelated lane", verdict);
        var test = Assert.Single(report.GetProperty("tests").EnumerateArray());
        Assert.Equal(Name, test.GetProperty("fullTestName").GetString());
        Assert.Equal(Lane, test.GetProperty("lane").GetString());
        Assert.Equal(Message, test.GetProperty("failureMessage").GetString());
        Assert.Equal(Enumerable.Range(1, 5).Select(index => $"  at frame{index}"),
            test.GetProperty("stackTraceLines").EnumerateArray().Select(line => line.GetString()));
        Assert.Equal("Failed", test.GetProperty("firstRunOutcome").GetString());
        var rerun = Assert.Single(test.GetProperty("rerunOutcomes").EnumerateArray());
        Assert.Equal(1, rerun.GetProperty("run").GetInt32());
        Assert.Equal("Passed", rerun.GetProperty("outcome").GetString());
        var trx = test.GetProperty("trxPath").GetString()!;
        Assert.Equal(Path.GetRelativePath(fixture.Workspace.OrchestratorDirectory,
            fixture.PathFor(11, $".{Lane}.trx")), trx);
        var history = test.GetProperty("flakeHistory");
        Assert.Equal(11, history.GetProperty("attempts").GetInt32());
        Assert.Equal(1, history.GetProperty("flakes").GetInt32());
        Assert.Equal(1, history.GetProperty("hardFailures").GetInt32());

        var text = fixture.Run(11);
        foreach (var expected in new[] { $"attempt={Fixture.Id(11)}", "cause=flake-denied", $"verdict={verdict}",
                     $"test={Name}", $"lane={Lane}", $"failureMessage={Message}", "stackTrace=  at frame1",
                     "stackTrace=  at frame5", "firstRunOutcome=Failed", "rerunOutcomes=1:Passed", $"trxPath={trx}",
                     "flakeHistory=attempts=11 flakes=1 hardFailures=1" })
            Assert.Contains(expected, text);
        Assert.DoesNotContain("at frame6", text);
    }

    [Fact]
    public void NoDecidingEvidence_VerdictIsExactlyUnattributed()
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        fixture.Trx(1, Lane, 0, Name, "Failed");
        var report = fixture.Json(1);
        Assert.Equal("unattributed", report.GetProperty("cause").GetString());
        Assert.Equal("unattributed", report.GetProperty("verdictLine").GetString());
        Assert.Empty(Assert.Single(report.GetProperty("tests").EnumerateArray()).GetProperty("rerunOutcomes").EnumerateArray());
    }

    [Fact]
    public void RerunFailures_KeepLaneIdentityOrderAndEarliestDiagnostics()
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        fixture.Trx(1, Lane, 0, Name, "Passed");
        fixture.Trx(1, Lane, 1, Name, "Failed", "first failure");
        fixture.Trx(1, Lane, 2, Name, "Failed", "later failure");
        fixture.Trx(1, Lane, 3, Name, "Passed");
        fixture.Trx(1, Lane, 4, Name, "Passed");
        fixture.Trx(1, "alpha", 0, Name, "Failed", "other lane");
        var tests = fixture.Json(1).GetProperty("tests").EnumerateArray().ToArray();
        Assert.Equal(new[] { "alpha", Lane }, tests.Select(test => test.GetProperty("lane").GetString()));
        Assert.All(tests, test => Assert.Equal(Name, test.GetProperty("fullTestName").GetString()));
        Assert.Equal("other lane", tests[0].GetProperty("failureMessage").GetString());
        var test = tests[1];
        Assert.Equal("first failure", test.GetProperty("failureMessage").GetString());
        Assert.Equal("Passed", test.GetProperty("firstRunOutcome").GetString());
        Assert.EndsWith($".{Lane}-run-1.trx", test.GetProperty("trxPath").GetString());
        var reruns = test.GetProperty("rerunOutcomes").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2, 3, 4 }, reruns.Select(run => run.GetProperty("run").GetInt32()));
        Assert.Equal(new[] { "Failed", "Failed", "Passed", "Passed" },
            reruns.Select(run => run.GetProperty("outcome").GetString()));
    }

    [Fact]
    public void MissingDiagnosticsAndHistory_StayExplicitlyUnavailable()
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        // Error is fatal to the classifier but is not a terminal pass/fail in Flakes.
        fixture.Trx(1, Lane, 1, Name, "Error", message: null);
        fixture.Trx(1, Lane, 2, "Namespace.Other.Test", "Passed");
        var test = Assert.Single(fixture.Json(1).GetProperty("tests").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, test.GetProperty("failureMessage").ValueKind);
        Assert.Equal(JsonValueKind.Null, test.GetProperty("firstRunOutcome").ValueKind);
        Assert.Empty(test.GetProperty("stackTraceLines").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, test.GetProperty("flakeHistory").ValueKind);
        var reruns = test.GetProperty("rerunOutcomes").EnumerateArray().ToArray();
        Assert.Equal(2, reruns.Length);
        Assert.Equal("Error", reruns[0].GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, reruns[1].GetProperty("outcome").ValueKind);
        var text = fixture.Run(1);
        Assert.Contains("failureMessage=unavailable", text);
        Assert.Contains("firstRunOutcome=unavailable", text);
        Assert.Contains("stackTrace=unavailable", text);
        Assert.Contains("flakeHistory=unavailable", text);
    }

    [Fact]
    public void OlderAndResultOnlyAttempts_AreAddressableWithoutLastWindow()
    {
        using var fixture = new Fixture();
        for (var index = 1; index <= 22; index++)
            fixture.Result(index, new { kind = "fault", faultKind = "blocked-build-slot" });
        fixture.Trx(1, Lane, 0, Name, "Failed");
        fixture.Trx(22, Lane, 0, "Namespace.Other.Test", "Passed");
        var old = fixture.Json(1);
        Assert.Equal("apparatus-or-environment", old.GetProperty("cause").GetString());
        Assert.Contains("blocked-build-slot", old.GetProperty("verdictLine").GetString());
        Assert.Single(old.GetProperty("tests").EnumerateArray());
        Assert.Empty(fixture.Json(2).GetProperty("tests").EnumerateArray());
        Assert.Contains("tests=none", fixture.Run(2));
    }

    [Fact]
    public void MalformedOlderAttempts_DoNotChangeReportOrEmitWarnings()
    {
        using var healthy = new Fixture();
        using var withHistory = new Fixture();
        foreach (var fixture in new[] { healthy, withHistory })
        {
            for (var index = 21; index <= 41; index++)
            {
                fixture.Accepted(index);
                fixture.Trx(index, Lane, 0, Name, index >= 40 ? "Failed" : "Passed");
            }
            fixture.Trx(41, Lane, 1, Name, "Passed");
            fixture.Artifact(41, ".out.log", $"LANE_RERUN lane=\"{Check}\" outcome=flake\n" +
                $"LANE_RERUN_CREDIT_DENIED lane=\"{Check}\" reason=no-cross-goal-history\n");
        }
        // The most recent twenty attempts remain healthy for the unchanged flake window.
        for (var index = 1; index <= 20; index++)
        {
            withHistory.Artifact(index, ".result.json", "{broken");
            withHistory.Artifact(index, ".attempt.json", "[]");
            withHistory.Artifact(index, $".{Lane}.trx", "<broken");
            // Whole-history discovery warns on this overflowing run ordinal.
            withHistory.Artifact(index, $".{Lane}-run-99999999999.trx", "<broken");
            withHistory.Artifact(index, ".out.log", "malformed unrelated log \0");
        }

        foreach (var options in new[] { Array.Empty<string>(), new[] { "--json" } })
        {
            var expected = healthy.Run(41, options);
            string? actual = null;
            var stderr = AsyncLocalConsoleRouter.Error.CaptureLocal(() => actual = withHistory.Run(41, options));
            Assert.Equal(expected, actual);
            Assert.Empty(stderr);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnknownOrUnparseableAttempt_ThrowsExactNotFoundError(bool parseable)
    {
        using var fixture = new Fixture();
        fixture.Result(1, new { kind = "fault", faultKind = "blocked-build-slot" });
        var id = parseable ? Fixture.Id(99) : "not-an-attempt";
        var error = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", "failure", "--attempt", id], fixture.Workspace));
        Assert.Equal($"gate-stats failure: no recorded gate attempt matches id '{id}'", error.Message);
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    public void PathSeparatorAttempt_IsRejectedWithOutsideEvidencePresent(char separator)
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        fixture.Trx(1, Lane, 0, Name, "Failed");
        var outside = Path.Combine(fixture.Workspace.OrchestratorDirectory, "outside");
        Directory.CreateDirectory(outside);
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(fixture.PathFor(1, ".result.json"))!))
            File.Copy(path, Path.Combine(outside, Path.GetFileName(path)));
        var id = string.Join(separator.ToString(), "..", "..", "outside", Fixture.Id(1));

        var error = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", "failure", "--attempt", id, "--json"], fixture.Workspace));
        Assert.Contains("path separator", error.Message);
    }

    [Fact]
    public void TrxOnlyAttempt_IsAddressableAndDoesNotMatchALongerStem()
    {
        using var fixture = new Fixture();
        fixture.Trx(1, Lane, 0, Name, "Failed");
        var report = fixture.Json(1);
        Assert.Equal(Fixture.Id(1), report.GetProperty("attemptId").GetString());
        Assert.Single(report.GetProperty("tests").EnumerateArray());

        // The existing greedy TRX grammar assigns this file to the longer attempt id.
        var path = fixture.PathFor(1, $".{Lane}.trx");
        var longerId = Fixture.Id(1) + "." + Fixture.Id(2);
        File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, longerId + $".{Lane}.trx"));
        var error = Assert.Throws<ArgumentException>(() => fixture.Run(1));
        Assert.Equal($"gate-stats failure: no recorded gate attempt matches id '{Fixture.Id(1)}'", error.Message);
    }

    [Fact]
    public void DuplicateAttemptInDifferentGoals_PreservesUniquenessError()
    {
        using var fixture = new Fixture();
        fixture.Result(1, new { kind = "fault", faultKind = "blocked-build-slot" });
        var otherGoal = Path.Combine(fixture.Workspace.OrchestratorDirectory, "acceptance-gate-attempts", "other-goal");
        Directory.CreateDirectory(otherGoal);
        File.Copy(fixture.PathFor(1, ".result.json"), Path.Combine(otherGoal, Fixture.Id(1) + ".result.json"));
        Assert.Throws<InvalidOperationException>(() => fixture.Run(1));
    }

    [Theory]
    [InlineData(".result.json", "{broken")]
    [InlineData(".result.json", "[]")]
    [InlineData(".attempt.json", "{broken")]
    [InlineData(".infrastructure-tests-balanced-2.trx", "<broken")]
    public void MalformedEvidence_ThrowsWithAttemptAndSource(string suffix, string contents)
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        fixture.Trx(1, Lane, 0, Name, "Failed");
        fixture.Artifact(1, suffix, contents);
        var error = Assert.Throws<InvalidOperationException>(() => fixture.Run(1, "--json"));
        Assert.Contains(Fixture.Id(1), error.Message);
        Assert.Contains(suffix, error.Message);
    }

    [Theory]
    [InlineData("failure", "--last", "1")]
    [InlineData("failure", "--top", "1")]
    [InlineData("failure", "--attempt", "")]
    [InlineData("failure", "--attempt", "--json")]
    [InlineData("failure", "--json", "--json")]
    [InlineData("failures", "--attempt", "unknown")]
    public void InvalidOptions_ThrowUsage(string form, string first, string second)
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", form, first, second], fixture.Workspace));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
    }

    [Fact]
    public void HelpAndRequiredAttempt_ValidateTheNewForm()
    {
        Assert.Contains("gate-stats failure --attempt <id> [--json]", CliCommandHelp.GateStatsUsage);
        CliCommandHelp.ThrowIfInvalidFlags(["gate-stats", "failure", "--attempt", "unknown", "--json"]);
        using var fixture = new Fixture();
        var missing = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", "failure"], fixture.Workspace));
        Assert.Equal(CliCommandHelp.GateStatsUsage, missing.Message);
        var unknown = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", "failure", "--attempt", "unknown-attempt", "--json"], fixture.Workspace));
        Assert.Contains("unknown-attempt", unknown.Message);
        var duplicate = Assert.Throws<ArgumentException>(() => CliGateStatsQueryCommand.Execute(
            ["gate-stats", "failure", "--attempt", "x", "--attempt", "y"], fixture.Workspace));
        Assert.Equal(CliCommandHelp.GateStatsUsage, duplicate.Message);
    }

    [Fact]
    public void FilteredFlakeRead_MatchesUnfilteredRowsForRequestedTestsOnly()
    {
        using var fixture = new Fixture();
        const string other = "Namespace.Other.Test";
        var requested = new HashSet<string>(StringComparer.Ordinal) { Name, other };
        fixture.Trx(1, Lane, 0, Name, "Failed"); // Outside the last-three window.
        fixture.Trx(2, Lane, 0, Name, "Failed");
        fixture.Trx(2, Lane, 1, Name, "Passed");
        fixture.Trx(2, "other", 0, other, "Passed");
        fixture.Trx(3, Lane, 0, Name, "Failed");
        fixture.Trx(3, "parallel", 0, Name, "Passed");
        fixture.Trx(3, "other", 0, other, "Failed");
        fixture.Trx(4, Lane, 0, Name.ToLowerInvariant(), "Failed");
        fixture.Trx(4, "other", 0, "Namespace.Unrequested.Test", "Passed");

        var directory = fixture.Workspace.OrchestratorDirectory;
        var unfiltered = GateStatsReport.Flakes(directory, 3, int.MaxValue);
        var filtered = GateStatsReport.Flakes(directory, 3, int.MaxValue, requested);
        Assert.Equal(3, filtered.Gates);
        Assert.Equal(unfiltered.Gates, filtered.Gates);
        Assert.Equal(unfiltered.Skipped, filtered.Skipped);
        Assert.Equal(4, unfiltered.Tests.Count);
        Assert.Equal(requested.Order(StringComparer.Ordinal), filtered.Tests.Select(row => row.Test).Order(StringComparer.Ordinal));
        Assert.Equal(unfiltered.Tests.Where(row => requested.Contains(row.Test)), filtered.Tests);
        var history = Assert.Single(filtered.Tests, row => row.Test == Name);
        Assert.Equal(2, history.Attempts);
        Assert.Equal(1, history.Flake);
        Assert.Equal(1, history.Hard);
        var otherHistory = Assert.Single(filtered.Tests, row => row.Test == other);
        Assert.Equal(2, otherHistory.Attempts);
        Assert.Equal(1, otherHistory.Pass);
        Assert.Equal(1, otherHistory.Hard);
    }

    [Theory]
    [InlineData("<WrongRoot><Results /></WrongRoot>")]
    [InlineData("<TestRun />")]
    [InlineData("<TestRun><Results><UnitTestResult testName='Namespace.Other.Test' duration='bogus' /></Results></TestRun>")]
    [InlineData("<TestRun><Results><UnitTestResult testName='Namespace.Other.Test' duration='-00:00:01' /></Results></TestRun>")]
    [InlineData("<TestRun><Results><UnitTestResult testName='Unqualified' duration='00:00:01' /></Results></TestRun>")]
    public void FilteredGateRunRead_DropsOtherTestsAndPreservesInvalidFiles(string invalidTrx)
    {
        using var fixture = new Fixture();
        var requested = new HashSet<string>(StringComparer.Ordinal) { Name };
        var valid = new XElement("TestRun", new XElement("Results",
            new XElement("UnitTestResult", new XAttribute("testName", Name),
                new XAttribute("duration", "00:00:01"), new XAttribute("outcome", "Failed")),
            new XElement("UnitTestResult", new XAttribute("testName", "Namespace.Other.Test"),
                new XAttribute("duration", "00:00:01"), new XAttribute("outcome", "Passed"))));
        fixture.Artifact(1, $".{Lane}.trx", valid.ToString());
        fixture.Artifact(2, $".{Lane}.trx", invalidTrx);
        fixture.Trx(3, Lane, 0, "Namespace.Other.Test", "Passed");
        var directory = fixture.Workspace.OrchestratorDirectory;

        var unfiltered = GateStatsReader.ReadGateRuns(directory, 20, out var skipped);
        var filtered = GateStatsReader.ReadGateRuns(directory, 20, out var filteredSkipped, requested);
        var empty = GateStatsReader.ReadGateRuns(directory, 20, out var emptySkipped,
            new HashSet<string>(StringComparer.Ordinal));
        Assert.Equal(1, skipped);
        Assert.Equal(skipped, filteredSkipped);
        Assert.Equal(skipped, emptySkipped);
        Assert.Equal(3, unfiltered.Count);
        Assert.Equal(3, unfiltered.SelectMany(attempt => attempt.Runs).SelectMany(run => run.Results).Count());
        Assert.Equal(unfiltered.Select(attempt => (attempt.Id, attempt.RecordedAt)),
            filtered.Select(attempt => (attempt.Id, attempt.RecordedAt)));
        Assert.Equal(unfiltered.Select(attempt => attempt.Id), empty.Select(attempt => attempt.Id));
        Assert.Equal(unfiltered.Select(attempt => attempt.Runs.Count), filtered.Select(attempt => attempt.Runs.Count));
        Assert.Equal(unfiltered.SelectMany(attempt => attempt.Runs).Select(run => (run.Lane, run.Run)),
            empty.SelectMany(attempt => attempt.Runs).Select(run => (run.Lane, run.Run)));
        var retained = Assert.Single(filtered.SelectMany(attempt => attempt.Runs).SelectMany(run => run.Results));
        Assert.Equal(Name, retained.Test);
        Assert.Equal("Failed", retained.Outcome);
        Assert.Empty(empty.SelectMany(attempt => attempt.Runs).SelectMany(run => run.Results));
    }

    [Fact]
    public void OrdinaryFallbackDetail_NamesEveryFailedCheckAndFatalTest()
    {
        var receipt = TrainReceipt("detail", null,
            [new("zed", false, ["Tests.B", "Tests.A", "Tests.B", " "]),
             new("alpha", true, ["Tests.A", "Tests.C(\",\\\n)"]), new(" ", false, [])])
            with { FailedChecks = ["zed", "source-only", ""] };

        Assert.Equal("""
            outcome=InfrastructureFailure attempts=2 failed_checks=["alpha","source-only","zed"] fatal_tests=["Tests.A","Tests.B","Tests.C(\",\\\n)"] fallback=ordinary
            """, MergeTrainUnattributedFailureSuppression.OrdinaryFallbackDetail(receipt, 1));
    }

    [Fact]
    public void OrdinaryFallbackDetail_CapsEachListAtFiveWithOmittedCount()
    {
        var checks = Enumerable.Range(1, 7).Reverse().Select(index => $"check-{index}").ToArray();
        var names = Enumerable.Range(1, 8).Reverse().Select(index => $"Tests.Fail{index}").ToArray();
        var receipt = TrainReceipt("caps", null, [new("check-1", false, [.. names, names[0]])])
            with { FailedChecks = checks };

        Assert.Equal("""
            outcome=InfrastructureFailure attempts=1 failed_checks=["check-1","check-2","check-3","check-4","check-5"](+2 omitted) fatal_tests=["Tests.Fail1","Tests.Fail2","Tests.Fail3","Tests.Fail4","Tests.Fail5"](+3 omitted) fallback=ordinary
            """, MergeTrainUnattributedFailureSuppression.OrdinaryFallbackDetail(receipt, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryFallbackDetail_WithoutFailedCheckEvidenceIsLegacyText(bool emptyEvidence)
    {
        var receipt = TrainReceipt("legacy", null, emptyEvidence ? [] : null);

        Assert.Equal("outcome=InfrastructureFailure attempts=1 fallback=ordinary",
            MergeTrainUnattributedFailureSuppression.OrdinaryFallbackDetail(receipt, 0));
    }

    [Fact]
    public void ReceiptFallback_TrainIdAndGateAttemptIdPrintEveryFatalTest()
    {
        using var fixture = new Fixture();
        var names = Enumerable.Range(1, 6).Select(index => $"Tests.Fail{index}").ToArray();
        var receipt = TrainReceipt("uncapped", "merge-train-attempt-uncapped",
            [new("lane-b", false, [names[0], names[0], " "]), new("lane-a", true, names)]);
        TrainStore(fixture).SaveGateReceipt(receipt);

        foreach (var id in new[] { receipt.Identity.Value, receipt.GateAttemptId! })
        {
            var output = fixture.Run(id);
            var lines = output.Split(Environment.NewLine);
            Assert.Contains($"attempt={id}", lines);
            Assert.Contains("cause=unattributed", lines);
            Assert.Equal(new[] { $"failedCheck={Check}", "failedCheck=lane-a", "failedCheck=lane-b" },
                lines.Where(line => line.StartsWith("failedCheck=", StringComparison.Ordinal)));
            Assert.Equal(names.Select(name => $"test={name}").Append($"test={names[0]}"),
                lines.Where(line => line.StartsWith("test=", StringComparison.Ordinal)));
            Assert.Contains($"test={names[0]}{Environment.NewLine}  lane=lane-b", output);
        }

        var detail = MergeTrainUnattributedFailureSuppression.OrdinaryFallbackDetail(receipt, 0);
        Assert.Contains("""fatal_tests=["Tests.Fail1","Tests.Fail2","Tests.Fail3","Tests.Fail4","Tests.Fail5"](+1 omitted)""",
            detail);
    }

    [Fact]
    public void ReceiptFallback_GateAttemptIdUsesMostRecentlySavedReceipt()
    {
        using var fixture = new Fixture();
        var store = TrainStore(fixture);
        const string id = "merge-train-attempt-shared";
        var savedFirst = TrainReceipt("saved-first", id, [new("train", false, ["Tests.SavedFirst"])]);
        var savedLast = TrainReceipt("saved-last", id, [new("train", false, ["Tests.SavedLast"])]);
        store.SaveGateReceipt(savedFirst with { CompletedAt = savedLast.CompletedAt.AddSeconds(1) });
        store.SaveGateReceipt(savedLast);

        var output = fixture.Run(id);
        Assert.Contains($"train={savedLast.Identity.Value} gate_attempt={id}", output);
        Assert.Contains("test=Tests.SavedLast", output);
        Assert.DoesNotContain("test=Tests.SavedFirst", output);
    }

    [Fact]
    public void ReceiptFallback_TrainAttemptIdResolvesItsOwnReceipt()
    {
        using var fixture = new Fixture();
        var store = TrainStore(fixture);
        var initial = store.SaveGateReceipt(TrainReceipt("initial", "merge-train-attempt-other",
            [new("other-check", false, ["Tests.Other"])]));
        var selected = store.SaveGateReceipt(TrainReceipt("retry", "merge-train-attempt-own",
            [new("own-check", true, ["Tests.Own"])]));
        const string id = "41bad018c80c4b3c921ef89ee275471f";
        WriteGroupedTrainAttempt(fixture, id, initial, selected, selected.CompletedAt.AddSeconds(1));

        var output = fixture.Run(id);
        Assert.Contains($"attempt={id}", output);
        Assert.Contains($"train={selected.Identity.Value} gate_attempt={selected.GateAttemptId}", output);
        Assert.Contains("failedCheck=own-check", output);
        Assert.Contains("test=Tests.Own", output);
        Assert.DoesNotContain("test=Tests.Other", output);

        const string staleId = "42bad018c80c4b3c921ef89ee275471f";
        WriteGroupedTrainAttempt(fixture, staleId, initial, selected, selected.CompletedAt.AddSeconds(-1));
        var error = Assert.Throws<ArgumentException>(() => fixture.Run(staleId));
        Assert.Equal($"gate-stats failure: no recorded gate attempt matches id '{staleId}'", error.Message);
    }

    [Fact]
    public void ReceiptFallback_TrainAttemptIdResolvesReceiptReusedByCompletedChild()
    {
        using var fixture = new Fixture();
        var store = TrainStore(fixture);
        var reused = store.SaveGateReceipt(TrainReceipt("retry-reused", "merge-train-attempt-reused",
            [new("reused-check", false, ["Tests.Reused"])]));
        var startedAt = reused.CompletedAt.AddSeconds(1);
        var initial = store.SaveGateReceipt(TrainReceipt("initial-fresh", "merge-train-attempt-fresh",
            [new("fresh-check", false, ["Tests.Fresh"])]) with { CompletedAt = startedAt });
        const string id = "43bad018c80c4b3c921ef89ee275471f";
        WriteGroupedTrainAttempt(fixture, id, initial, reused, startedAt.AddSeconds(1), startedAt);

        var output = fixture.Run(id);
        Assert.Contains($"train={reused.Identity.Value} gate_attempt={reused.GateAttemptId}", output);
        Assert.Contains("failedCheck=reused-check", output);
        Assert.Contains("test=Tests.Reused", output);
        Assert.DoesNotContain("test=Tests.Fresh", output);
    }

    [Fact]
    public void ReceiptFallback_UnknownIdStillThrowsNotFound()
    {
        using var fixture = new Fixture();
        var receipt = TrainReceipt("known", "merge-train-attempt-known", []);
        TrainStore(fixture).SaveGateReceipt(receipt);
        Assert.Contains("cause=apparatus-or-environment", fixture.Run(receipt.Identity.Value));

        const string id = "merge-train-attempt-unknown";
        var error = Assert.Throws<ArgumentException>(() => fixture.Run(id));
        Assert.Equal($"gate-stats failure: no recorded gate attempt matches id '{id}'", error.Message);
    }

    [Fact]
    public void ReceiptFallback_ClassifiedAttemptOutputIsUnchanged()
    {
        using var fixture = new Fixture();
        fixture.Accepted(1);
        fixture.Trx(1, Lane, 0, Name, "Failed");
        var text = fixture.Run(1);
        var json = fixture.Run(1, "--json");
        using var classified = JsonDocument.Parse(json);
        Assert.False(classified.RootElement.TryGetProperty("failedChecks", out _));
        var receipt = TrainReceipt("collision", Fixture.Id(1), [new("train", false, ["Tests.TrainOnly"])]);
        TrainStore(fixture).SaveGateReceipt(receipt);

        Assert.Equal(text, fixture.Run(1));
        Assert.Equal(json, fixture.Run(1, "--json"));
        Assert.Contains("test=Tests.TrainOnly", fixture.Run(receipt.Identity.Value));
    }

    private static MergeTrainReceipt TrainReceipt(string label, string? gateAttemptId,
        IReadOnlyList<MergeTrainFailedCheckEvidence>? evidence)
    {
        var revision = new string('a', 40);
        var members = new[] { '1', '2' }.Select(id => new MergeTrainMemberBinding(new GoalId(new string(id, 32)),
            revision, revision, [], [], ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            "Clean", "NoConflictsDetected", revision)).ToArray();
        var identity = MergeTrainIdentity.Create(members, revision, revision, label);
        return new MergeTrainReceipt($"receipt-{label}", identity, MergeTrainGateOutcome.InfrastructureFailure,
            DateTimeOffset.UnixEpoch.AddMinutes(1), 0, [Check], 1, [])
        {
            GateAttemptId = gateAttemptId,
            FailedCheckEvidence = evidence
        };
    }

    private static MergeTrainAcceptanceStore TrainStore(Fixture fixture) =>
        new(Path.Combine(fixture.Workspace.OrchestratorDirectory, "merge-train-acceptance.db"));

    private static void WriteGroupedTrainAttempt(Fixture fixture, string id, MergeTrainReceipt initial,
        MergeTrainReceipt selected, DateTimeOffset finishedAt, DateTimeOffset? startedAt = null)
    {
        var directory = Path.Combine(fixture.Workspace.OrchestratorDirectory, "grouped-gate-attempts", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".attempt.json"), JsonSerializer.Serialize(new
        {
            AttemptId = id,
            Kind = "train",
            IdentityValue = initial.Identity.Value,
            StartedAt = startedAt ?? DateTimeOffset.UnixEpoch,
            ReconciledAt = finishedAt
        }));
        File.WriteAllText(Path.Combine(directory, id + ".result.json"), GroupedGateChildResultDocument.Serialize(
            initial.Identity.Value, new("infrastructure-failure", selected.ReceiptId)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        internal OrchestratorWorkspace Workspace => OrchestratorWorkspace.ForDirectory(_root);
        internal static string Id(int index) => "12345678-0-" + new DateTime(2026, 11, 4).AddMinutes(index)
            .ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-00000000000000000000000000000000";
        internal string PathFor(int index, string suffix) => Path.Combine(Workspace.OrchestratorDirectory,
            "acceptance-gate-attempts", "123456789abcdef", Id(index) + suffix);

        internal void Artifact(int index, string suffix, string text)
        {
            var path = PathFor(index, suffix);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        internal void Result(int index, object result) => Artifact(index, ".result.json", JsonSerializer.Serialize(result));

        internal void Accepted(int index)
        {
            Result(index, new { kind = "accepted", acceptance = new { passed = false, failedChecks = new[] { Check },
                checkAttributions = new[] { new { checkName = Check, origin = 2, cause = 0, evidence = "fixture attribution" } } } });
            Artifact(index, ".out.log", "");
        }

        internal void Trx(int index, string lane, int run, string name, string outcome, string? message = Message)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var error = message is null ? null : new XElement(ns + "Output", new XElement(ns + "ErrorInfo",
                new XElement(ns + "Message", message), new XElement(ns + "StackTrace",
                    string.Join("\r\n", Enumerable.Range(1, 7).Select(frame => $"  at frame{frame}")))));
            var xml = new XDocument(new XElement(ns + "TestRun", new XElement(ns + "Results",
                new XElement(ns + "UnitTestResult", new XAttribute("testId", "1"), new XAttribute("testName", name),
                    new XAttribute("outcome", outcome), new XAttribute("duration", "00:00:01"), error)),
                new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XAttribute("id", "1"),
                    new XElement(ns + "TestMethod", new XAttribute("className", name[..name.LastIndexOf('.')]),
                        new XAttribute("name", name[(name.LastIndexOf('.') + 1)..].Split('(')[0]))))));
            Artifact(index, $".{lane}{(run == 0 ? "" : $"-run-{run.ToString(CultureInfo.InvariantCulture)}")}.trx", xml.ToString());
        }

        internal JsonElement Json(int index)
        {
            using var document = JsonDocument.Parse(Run(index, "--json"));
            return document.RootElement.Clone();
        }

        internal string Run(int index, params string[] options) => Run(Id(index), options);

        internal string Run(string attemptId, params string[] options)
        {
            var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var directories = Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).Order().ToArray();
            var repository = new ProbeStateRepository(new AgentOrchestratorKernel()) { ThrowOnOutbox = true };
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? goal = null;
            string[] args = ["gate-stats", "failure", "--attempt", attemptId, .. options];
            Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
            var text = CaptureConsole(() =>
            {
                Assert.True(CliReadOnlyCommandRunner.TryExecute(args, repository, Workspace,
                    new InMemoryModelProviderRegistry([]), ref agents, ref profiles, ref goal, out var changed));
                Assert.False(changed);
            });
            Assert.Empty(repository.ObservedWriteOperationTags);
            Assert.Equal(0, repository.FullLoadAttempts + repository.LoadGoalsCount + repository.LoadGoalCount +
                repository.ListGoalMetadataCount + repository.SaveAttempts + repository.MergeSaveAttempts +
                repository.MutationAttempts + repository.ListOutboxMessagesCount + repository.OutboxClaimAttempts);
            Assert.Equal(before.Keys.Order(), Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order());
            Assert.Equal(directories, Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).Order());
            foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
            return text;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
