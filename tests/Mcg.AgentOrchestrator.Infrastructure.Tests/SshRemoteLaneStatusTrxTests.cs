using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using static FakeSshRemoteLaneTransport;

public sealed class SshRemoteLaneStatusTrxTests
{
    // Executor fields quoted by the objective's recorded ledger premise; unrelated fields omitted.
    [Xunit.Theory]
    [Xunit.InlineData("""{"state":"completed","exitCode":29,"seconds":1051,"trx":[]}""", 29)]
    [Xunit.InlineData("""{"state":"completed","exitCode":26,"seconds":155,"trx":[]}""", 26)]
    [Xunit.InlineData("""{"state":"completed","exitCode":24,"seconds":103,"trx":[]}""", 24)]
    [Xunit.InlineData("""{"state":"completed","exitCode":29,"trx":["retained.trx"]}""", 29)]
    public void RecordedExecutorFailureKeepsExitWithoutTrx(string json, int expectedExit)
    {
        var (exit, names) = Parse(json).Completion();
        Assert.Equal(expectedExit, exit);
        Assert.Empty(names);
    }

    [Xunit.Theory]
    [Xunit.InlineData("""{"exitCode":0,"trx":[]}""", "no-trx-produced exitCode=0")]
    [Xunit.InlineData("""{"exitCode":0,"trx":["retained.trx"]}""", "no-trx-produced exitCode=0")]
    [Xunit.InlineData("""{"exitCode":0}""", "missing-trx")]
    [Xunit.InlineData("""{"exitCode":29}""", "missing-trx")]
    [Xunit.InlineData("""{"trx":[]}""", "missing-or-invalid-exitCode")]
    [Xunit.InlineData("""{"exitCode":"29","trx":[]}""", "missing-or-invalid-exitCode")]
    [Xunit.InlineData("""{"exitCode":2147483648,"trx":[]}""", "missing-or-invalid-exitCode")]
    [Xunit.InlineData("""{"exitCode":29,"trx":[17]}""", "invalid-trx-name: non-string")]
    [Xunit.InlineData("""{"exitCode":29,"trx":[""]}""", "invalid-trx-name: ")]
    public void RejectsIncompleteOrInvalidStatus(string json, string expected)
    {
        Assert.Equal(expected, Assert.Throws<RemoteLaneTransportException>(() => Parse(json).Completion()).Message);
    }

    [Xunit.Theory]
    [Xunit.InlineData("null")]
    [Xunit.InlineData("17")]
    [Xunit.InlineData("{}")]
    [Xunit.InlineData("true")]
    [Xunit.InlineData("false")]
    public void NonListValuesStayRejectedForBothExitKinds(string trxJson)
    {
        foreach (var exit in new[] { 0, 29 })
            Assert.Equal("invalid-trx-name: non-string", Assert.Throws<RemoteLaneTransportException>(
                () => Parse($"{{\"exitCode\":{exit},\"trx\":{trxJson}}}").Completion()).Message);
    }

    [Xunit.Theory]
    [Xunit.InlineData("\"" + RunnerTrxOne + "\"", new[] { RunnerTrxOne })]
    [Xunit.InlineData("[\"" + RunnerTrxTwo + "\",\"" + RunnerTrxOne + "\",\"" + RunnerTrxTwo + "\"]",
        new[] { RunnerTrxTwo, RunnerTrxOne, RunnerTrxTwo })]
    [Xunit.InlineData("\"summary-Mcg.AgentOrchestrator.Infrastructure.Tests-1-r1-FullyQualifiedName-RemoteLaneExecutorConfigurationTests.trx\"",
        new[] { "summary-Mcg.AgentOrchestrator.Infrastructure.Tests-1-r1-FullyQualifiedName-RemoteLaneExecutorConfigurationTests.trx" })]
    public void ValidStringAndArrayKeepNamesAndOrder(string trxJson, string[] expected)
    {
        var (exit, names) = Parse($"{{\"exitCode\":0,\"trx\":{trxJson}}}").Completion();
        Assert.Equal(0, exit);
        Assert.Equal(expected, names);
    }

    [Xunit.Theory]
    [Xunit.InlineData("../unsafe.trx", "..?unsafe.trx")]
    [Xunit.InlineData(@"a\b.trx", "a?b.trx")]
    [Xunit.InlineData("a/b.trx", "a?b.trx")]
    [Xunit.InlineData("ok.trx\nx", "ok.trx?x")]
    [Xunit.InlineData("ok.trx\n", "ok.trx?")]
    [Xunit.InlineData("a \"b.trx", "a ?b.trx")]
    [Xunit.InlineData("no-extension", "no-extension")]
    public void UnsafeNameIsRejectedWithSafeValue(string name, string expected)
    {
        var error = Assert.Throws<RemoteLaneTransportException>(() => WithNames(new[] { name }).Completion());
        Assert.StartsWith("invalid-trx-name: ", error.Message);
        Assert.Equal("invalid-trx-name: " + expected, error.Message);
        Assert.DoesNotContain(error.Message, character => character is '\r' or '\n' or '/' or '\\' or '"');
    }

    [Xunit.Fact]
    public void LongInvalidNameHasBoundedValue()
    {
        var error = Assert.Throws<RemoteLaneTransportException>(() => WithNames(new[] { new string('a', 300) }).Completion());
        const string prefix = "invalid-trx-name: ";
        Assert.StartsWith(prefix, error.Message);
        var value = error.Message[prefix.Length..];
        Assert.InRange(value.Length, 0, 83);
        Assert.Equal(new string('a', 80) + "...", value);
    }

    [Xunit.Theory]
    [Xunit.InlineData("A_z-09.test.trx")]
    [Xunit.InlineData("..trx")]
    [Xunit.InlineData("Summary-Infrastructure-1-r1--LaneTests-0123456789abcdef.trx")]
    [Xunit.InlineData("summary-Infrastructure.trx")]
    [Xunit.InlineData("xsummary-Infrastructure-1-r1--LaneTests-0123456789abcdef.trx")]
    public void IgnoredNamesAreNotSanitized(string name)
    {
        var status = WithNames([name]);
        Assert.Empty(status.Completion().Names);
        Assert.Equal(new[] { name }, status.IgnoredTrx());
    }

    [Xunit.Fact]
    public void ValidLongNameIsAcceptedWithoutTruncation()
    {
        var name = "summary-Infrastructure-1-r1--" + new string('a', 300) + "-0123456789abcdef.trx";
        Assert.Equal(new[] { name }, WithNames(new[] { name }).Completion().Names);
    }

    [Xunit.Theory]
    [Xunit.InlineData("[\"one.trx\",\"../first.trx\",17]", "invalid-trx-name: ..?first.trx")]
    [Xunit.InlineData("[\"one.trx\",17,\"../second.trx\"]", "invalid-trx-name: non-string")]
    public void ReportsFirstOffendingElement(string trxJson, string expected)
    {
        Assert.Equal(expected, Assert.Throws<RemoteLaneTransportException>(
            () => Parse($"{{\"exitCode\":29,\"trx\":{trxJson}}}").Completion()).Message);
    }

    [Xunit.Fact]
    public async Task RunnerSummaryIsFetchedAndRetainedTrxIsIgnoredIntoHealthRecord()
    {
        const string retained = "retained.trx";
        string[] names = [RunnerTrxOne, retained];
        var status = Parse(JsonSerializer.Serialize(new { exitCode = 0, trx = names }));
        Assert.Equal(new[] { RunnerTrxOne }, status.Completion().Names);
        Assert.Equal(new[] { retained }, status.IgnoredTrx());

        await using var lane = new RemoteLaneLeaseFirstPollMissTests.CoordinatorFixture(usePollEvidence: true);
        lane.SetPassingResult();
        var fake = lane.Transport.Fake;
        fake.FetchContents[retained] = "<TestRun><Results /></TestRun>";
        await lane.WaitForPollStart();
        var completed = RemoteLaneLeaseFirstPollMissTests.CompletedPoll(lane.Request);
        completed.Status!["trx"] = names;
        await lane.Poll(completed);

        var outcome = await lane.Finish();
        Assert.NotNull(outcome.Accepted);
        Assert.True(outcome.Accepted.Passed);
        var fetch = Assert.Single(fake.Calls.SelectMany(call => call.Arguments)
            .Where(argument => argument.EndsWith(".trx", StringComparison.Ordinal)));
        Assert.EndsWith("/" + RunnerTrxOne, fetch);
        var row = Assert.Single(lane.Rows());
        Assert.Equal(RemoteLaneOutcomeCode.Accepted, row.Outcome);
        Assert.Equal(new[] { retained }, row.IgnoredTrx);

        using var json = JsonDocument.Parse(Assert.Single(File.ReadLines(RemoteExecutorHealthLedger.ResolveStorePath(fake.Root))));
        Assert.Equal(retained, Assert.Single(json.RootElement.GetProperty("ignored_trx").EnumerateArray()).GetString());
    }

    [Xunit.Fact]
    public async Task RunnerOnlyCompletionRecordsEmptyIgnoredTrx()
    {
        await using var lane = new RemoteLaneLeaseFirstPollMissTests.CoordinatorFixture(usePollEvidence: true);
        lane.SetPassingResult();
        await lane.WaitForPollStart();
        await lane.Poll(RemoteLaneLeaseFirstPollMissTests.CompletedPoll(lane.Request));

        Assert.NotNull((await lane.Finish()).Accepted);
        var row = Assert.Single(lane.Rows());
        Assert.Equal(RemoteLaneOutcomeCode.Accepted, row.Outcome);
        Assert.NotNull(row.IgnoredTrx);
        Assert.Empty(row.IgnoredTrx);

        var path = RemoteExecutorHealthLedger.ResolveStorePath(lane.Transport.Fake.Root);
        using var json = JsonDocument.Parse(Assert.Single(File.ReadLines(path)));
        Assert.Empty(json.RootElement.GetProperty("ignored_trx").EnumerateArray());
    }

    [Xunit.Fact]
    public async Task IgnoredOnlyCompletionRecordsMissingRunnerTrx()
    {
        const string retained = "retained.trx";
        await using var lane = new RemoteLaneLeaseFirstPollMissTests.CoordinatorFixture(usePollEvidence: true);
        await lane.WaitForPollStart();
        var completed = RemoteLaneLeaseFirstPollMissTests.CompletedPoll(lane.Request);
        completed.Status!["trx"] = new[] { retained };
        await lane.Poll(completed);

        Assert.Null((await lane.Finish()).Accepted);
        Assert.DoesNotContain(lane.Transport.Fake.Calls.SelectMany(call => call.Arguments),
            argument => argument.EndsWith("/" + retained, StringComparison.Ordinal));
        var row = Assert.Single(lane.Rows());
        Assert.Equal(RemoteLaneOutcomeCode.Unreachable, row.Outcome);
        Assert.Equal("RemoteLaneTransportException: no-trx-produced exitCode=0", row.Reason);
        Assert.Equal(new[] { retained }, row.IgnoredTrx);
    }

    [Xunit.Fact]
    public async Task IgnoredNamesSurviveLaterPollsAndFetchFailure()
    {
        await using var lane = new RemoteLaneLeaseFirstPollMissTests.CoordinatorFixture(usePollEvidence: true);
        await lane.WaitForPollStart();
        var own = Status("running");
        own["attemptId"] = lane.Request.AttemptId;
        own["trx"] = new[] { "first.trx", "retained.trx" };
        await lane.Poll(new(own));
        await lane.DecideHealthy();
        var sibling = Status("running");
        sibling["attemptId"] = "sibling";
        sibling["trx"] = new[] { "sibling.trx" };
        await lane.Poll(new(sibling));
        await lane.DecideHealthy();

        lane.Transport.Fake.FailFetchName = RunnerTrxOne;
        var completed = RemoteLaneLeaseFirstPollMissTests.CompletedPoll(lane.Request);
        completed.Status!["trx"] = new[] { RunnerTrxOne, "retained.trx", "last.trx" };
        await lane.Poll(completed);

        Assert.Null((await lane.Finish()).Accepted);
        var row = Assert.Single(lane.Rows());
        Assert.Equal(RemoteLaneOutcomeCode.Unreachable, row.Outcome);
        Assert.Contains("result-fetch-failed", row.Reason);
        Assert.Equal(new[] { "first.trx", "retained.trx", "last.trx" }, row.IgnoredTrx);
    }

    [Xunit.Fact]
    public void HealthRecordOmitsIgnoredTrxWhenUnrecorded()
    {
        var directory = Directory.CreateTempSubdirectory("remote-trx-health-");
        try
        {
            var path = Path.Combine(directory.FullName, RemoteExecutorHealthLedger.FileName);
            var binding = new RemoteLaneBinding("executor", "lane", "commit", "tree", "main", "filter", "manifest");
            RemoteExecutorHealthLedger.Append(path, new(DateTimeOffset.UnixEpoch, binding.ExecutorId, "attempt",
                binding.Lane, RemoteLaneOutcomeCode.Accepted, null, binding, binding));

            using var json = JsonDocument.Parse(Assert.Single(File.ReadLines(path)));
            Assert.False(json.RootElement.TryGetProperty("ignored_trx", out _));
            Assert.Null(Assert.Single(RemoteExecutorHealthLedger.ReadAll(path)).IgnoredTrx);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static SshRemoteLaneStatus WithNames(string[] names) =>
        Parse(JsonSerializer.Serialize(new { exitCode = 29, trx = names }));

    private static SshRemoteLaneStatus Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new(document.RootElement.Clone());
    }
}
