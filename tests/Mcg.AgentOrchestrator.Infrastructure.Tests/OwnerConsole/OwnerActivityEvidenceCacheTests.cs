using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its loader, counting reader and any temporary files.
public sealed class OwnerActivityEvidenceCacheTests
{
    [Fact]
    public void Resolve_RepeatedRefreshes_ReadsEachSuccessfulReceiptOnce()
    {
        var reads = new Dictionary<string, int>();
        var loader = new OwnerActivityEvidenceLoader(item =>
        {
            var receipt = OwnerEventFields.Field(item, "receipt")!;
            reads[receipt] = reads.GetValueOrDefault(receipt) + 1;
            return new([receipt + ".FailedTest"], ["test-check"], true, "failure " + receipt);
        });
        OwnerConductEvent[] events = [Item("one"), Item("two")];
        var first = loader.Resolve(events);
        // A refreshed event timestamp is not part of the immutable receipt identity.
        var again = events.Select(item => item with { Timestamp = item.Timestamp.AddSeconds(1) }).ToArray();
        var second = loader.Resolve(again);
        Assert.Equal(2, reads.Count);
        Assert.All(reads.Values, count => Assert.Equal(1, count));
        for (var i = 0; i < events.Length; i++)
        {
            Assert.NotNull(first[events[i]]);
            Assert.Same(first[events[i]], second[again[i]]);
        }
    }

    [Fact]
    public void Resolve_MissingReceipt_RetriesUntilEvidenceAppears()
    {
        var reads = 0;
        var evidence = new OwnerActivityTestEvidence(["Late.Test"], [], FirstFailure: "late failure");
        var loader = new OwnerActivityEvidenceLoader(_ => ++reads == 1 ? null : evidence);
        var item = Item("late");
        Assert.Null(loader.Resolve([item])[item]);
        Assert.Same(evidence, loader.Resolve([item])[item]);
        Assert.Same(evidence, loader.Resolve([item])[item]);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Resolve_CapacityExceeded_EvictsOldestAndKeepsNewest()
    {
        var reads = new Dictionary<OwnerConductEvent, int>();
        var loader = new OwnerActivityEvidenceLoader(item =>
        {
            reads[item] = reads.GetValueOrDefault(item) + 1;
            return new(["Test"], []);
        });
        var events = Enumerable.Range(0, 513).Select(i => Item(i.ToString())).ToArray();
        Assert.Equal(513, loader.Resolve(events).Count);
        loader.Resolve([events[^1]]);
        Assert.Equal(1, reads[events[^1]]);
        loader.Resolve([events[0]]);
        Assert.Equal(2, reads[events[0]]);
    }

    [Theory]
    [InlineData("acceptance")]
    [InlineData("canary-gate")]
    public void Resolve_ReceiptlessEventWithUnchangedSources_ReadsSourcesOnce(string eventKind)
    {
        using var gate = new GateFixture();
        gate.WriteFailure("first failure");
        var first = gate.Resolve(eventKind);
        Assert.Equal("GateTests.Fails: first failure", first?.FirstFailure);
        Assert.Same(first, gate.Resolve(eventKind));
        Assert.Same(first, gate.Resolve(eventKind));
        Assert.Equal(1, gate.Reads);
    }

    [Theory]
    [InlineData("result-file-appears")]
    [InlineData("metadata-rewritten")]
    public void Resolve_AbsentEvidence_RereadsWhenSourceAppearsOrIsRewritten(string change)
    {
        using var gate = new GateFixture();
        if (change == "metadata-rewritten")
        {
            gate.WriteMetadata(includeResult: false);
            gate.WriteFailure("late failure");
        }
        Assert.Null(gate.Resolve());
        Assert.Null(gate.Resolve());
        Assert.Equal(1, gate.Reads);

        if (change == "metadata-rewritten") gate.WriteMetadata(includeResult: true);
        else gate.WriteFailure("late failure");
        Assert.Equal("GateTests.Fails: late failure", gate.Resolve()?.FirstFailure);
        Assert.Equal(2, gate.Reads);
    }

    [Theory]
    [InlineData("a1.attempt.json", "length")]
    [InlineData("a1.attempt.json", "time")]
    [InlineData("a1.result.json", "length")]
    [InlineData("a1.result.json", "time")]
    [InlineData("a1.exit.txt", "length")]
    [InlineData("a1.exit.txt", "time")]
    [InlineData("failure.trx", "length")]
    [InlineData("failure.trx", "time")]
    [InlineData("11111111-retry", "listing")]
    public void Resolve_ConsultedSourceIdentityChanges_Rereads(string source, string change)
    {
        using var gate = new GateFixture();
        gate.WriteFailure("first failure");
        var first = gate.Resolve();
        Assert.Equal("GateTests.Fails: first failure", first?.FirstFailure);
        Assert.Same(first, gate.Resolve());
        Assert.Equal(1, gate.Reads);

        if (change == "listing")
        {
            Directory.CreateDirectory(Path.Combine(gate.Attempts, source));
            Assert.Null(gate.Resolve());
        }
        else
        {
            var path = Path.Combine(gate.Attempt, source);
            var time = File.GetLastWriteTimeUtc(path);
            if (change == "length") File.AppendAllText(path, " ");
            File.SetLastWriteTimeUtc(path, change == "time" ? time.AddMinutes(1) : time);
            Assert.Equal(first!.FirstFailure, gate.Resolve()?.FirstFailure);
        }
        Assert.Equal(2, gate.Reads);
    }

    [Fact]
    public void Resolve_GateReaderOverUnchangedFiles_SkipsParseAndRereadsRewrittenResult()
    {
        using var gate = new GateFixture();
        gate.WriteFailure("old failure");
        Assert.Equal("GateTests.Fails: old failure", gate.Resolve()?.FirstFailure);
        Assert.Equal("GateTests.Fails: old failure", gate.Resolve()?.FirstFailure);
        Assert.Equal(1, gate.Reads);
        Assert.Equal(1, gate.Parses);

        var time = File.GetLastWriteTimeUtc(gate.ResultPath);
        gate.WriteFailure("new failure");
        File.SetLastWriteTimeUtc(gate.ResultPath, time);
        Assert.Equal("GateTests.Fails: old failure", gate.Resolve()?.FirstFailure);
        Assert.Equal(1, gate.Parses);

        gate.WriteFailure("rewritten failure message");
        Assert.Equal("GateTests.Fails: rewritten failure message", gate.Resolve()?.FirstFailure);
        Assert.Equal(2, gate.Reads);
        Assert.Equal(2, gate.Parses);
    }

    [Fact]
    public void Resolve_UnreadableResult_RetriesEvenWhenFilesAreUnchanged()
    {
        var unreadable = true;
        using var gate = new GateFixture(path => unreadable
            ? new(path, AcceptanceTrxReadStatus.Unreadable, [])
            : AcceptanceTrxFailureReader.Read(path));
        gate.WriteFailure("recovered failure");
        Assert.Null(gate.Resolve());
        unreadable = false;
        Assert.Equal("GateTests.Fails: recovered failure", gate.Resolve()?.FirstFailure);
        Assert.Equal(2, gate.Reads);
    }

    [Theory]
    [InlineData("goal")]
    [InlineData("event-kind")]
    [InlineData("identity")]
    [InlineData("attempt")]
    [InlineData("kind")]
    public void Resolve_SharedReceiptDifferentSource_DoesNotReuseEvidence(string field)
    {
        var reads = 0;
        var loader = new OwnerActivityEvidenceLoader(_ => new(["Read" + ++reads], []));
        var first = Item("shared", "identity=first attempt=first kind=cohort");
        var second = field switch
        {
            "goal" => first with { GoalId = "other" },
            "event-kind" => first with { EventKind = "canary-gate" },
            _ => first with { Detail = first.Detail.Replace(field + "=first", field + "=second") }
        };
        if (field == "kind") second = first with { Detail = first.Detail.Replace("kind=cohort", "kind=train") };
        Assert.NotEqual(first, second);
        loader.Resolve([first, second]);
        loader.Resolve([first, second]);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Resolve_UnchangedFailuresAcrossAllRoutes_PerformsNoMoreContentReads()
    {
        using var gate = new GateFixture();
        gate.WriteFailure("initial failure");
        var database = Path.Combine(gate.Root, "cohort-acceptance.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE cohort_receipts(receipt_id TEXT, failed_checks_json TEXT,
                    gate_test_result_paths_json TEXT, attributed_members_json TEXT);
                INSERT INTO cohort_receipts VALUES ('one','[]',$paths,'[]');
                """;
            command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(new[] { gate.ResultPath }));
            command.ExecuteNonQuery();
        }

        var reads = 0;
        var receipt = new OwnerActivityEvidenceReader(database, () => reads++);
        var joint = new OwnerJointGateEvidenceStore(new OwnerJointGateFailureEvidence(gate.Root).Observe, TimeProvider.System);
        var loader = new OwnerActivityEvidenceLoader(item => joint.Read(item, receipt.Read(item)), gate.Observe);
        OwnerConductEvent[] events = [GateFixture.Event("acceptance"), GateFixture.Event("canary-gate"), Item("one")];
        var first = loader.Resolve(events);
        Assert.All(events, item => Assert.Equal("GateTests.Fails: initial failure", first[item]?.FirstFailure));
        Assert.Equal(2, gate.Parses);
        Assert.Equal(2, reads);
        var second = loader.Resolve(events);
        Assert.All(events, item => Assert.Same(first[item], second[item]));
        Assert.Equal(2, gate.Reads);
        Assert.Equal(2, gate.Parses);
        Assert.Equal(2, reads);

        gate.WriteFailure("updated receipt failure");
        Assert.Equal("GateTests.Fails: updated receipt failure", loader.Resolve([events[2]])[events[2]]?.FirstFailure);
        Assert.Equal(4, reads);
    }

    [Fact]
    public void Resolve_ReceiptlessTrain_ReusesAbsenceUntilResultAppears()
    {
        using var gate = new GateFixture();
        var observations = 0;
        var joint = new OwnerJointGateFailureEvidence(gate.Root);
        var store = new OwnerJointGateEvidenceStore(item =>
        {
            observations++;
            return joint.Observe(item);
        }, TimeProvider.System);
        var loader = new OwnerActivityEvidenceLoader(item => store.Read(item), gate.Observe);
        var item = new OwnerConductEvent(default, "acceptance-cohort", null, "outcome=failed kind=train identity=t1");
        Assert.Null(loader.Resolve([item])[item]);
        Assert.Null(loader.Resolve([item])[item]);
        Assert.Equal(1, observations);
        var directory = Directory.CreateDirectory(Path.Combine(gate.Root, "merge-train-evidence", "t1"));
        gate.WriteFailure("late failure");
        File.Copy(gate.ResultPath, Path.Combine(directory.FullName, "late.trx"));
        Assert.Equal("GateTests.Fails: late failure", loader.Resolve([item])[item]?.FirstFailure);
        Assert.Equal(2, observations);
    }

    private static OwnerConductEvent Item(string receipt, string extra = "") =>
        new(DateTimeOffset.UnixEpoch, "acceptance-cohort", "goal",
            $"outcome=failed result=failed receipt={receipt} {extra}");

    private sealed class GateFixture : IDisposable
    {
        private readonly string _root = SharedTestSupport.CreateTempDirectory();
        private readonly OwnerActivityEvidenceLoader _loader;

        internal string Root => _root;
        internal Func<OwnerConductEvent, OwnerJointGateEvidenceStore.Observation> Observe { get; }
        internal string Attempts => Path.Combine(_root, "acceptance-gate-attempts");
        internal string Attempt => Path.Combine(Attempts, "11111111-full");
        internal string ResultPath => Path.Combine(Attempt, "failure.trx");
        internal int Reads { get; private set; }
        internal int Parses { get; private set; }

        internal GateFixture(Func<string, AcceptanceTrxReadResult>? readTrx = null)
        {
            Directory.CreateDirectory(Attempt);
            WriteMetadata(includeResult: true);
            File.WriteAllText(Path.Combine(Attempt, "a1.result.json"), """{"kind":"rejected","acceptance":{"passed":false}}""");
            File.WriteAllText(Path.Combine(Attempt, "a1.exit.txt"), "1");
            var reader = new OwnerGateFailureEvidence(_root, path =>
            {
                Parses++;
                return (readTrx ?? AcceptanceTrxFailureReader.Read)(path);
            });
            Observe = item =>
            {
                Reads++;
                return reader.Observe(item);
            };
            _loader = new OwnerActivityEvidenceLoader(null, Observe);
        }

        internal static OwnerConductEvent Event(string eventKind) =>
            new(DateTimeOffset.UnixEpoch, eventKind, "11111111", "result=failed attempt=a1");

        internal OwnerActivityTestEvidence? Resolve(string eventKind = "acceptance")
        {
            var item = Event(eventKind);
            return _loader.Resolve([item])[item];
        }

        internal void WriteMetadata(bool includeResult) => File.WriteAllText(Path.Combine(Attempt, "a1.attempt.json"),
            includeResult ? JsonSerializer.Serialize(new { attemptId = "a1", testResultPaths = new[] { "failure.trx" } })
                          : JsonSerializer.Serialize(new { attemptId = "a1" }));

        internal void WriteFailure(string message) => File.WriteAllText(ResultPath, $"""
            <TestRun><Results><UnitTestResult testName="Tests.GateTests.Fails" outcome="Failed">
            <Output><ErrorInfo><Message>{message}</Message></ErrorInfo></Output>
            </UnitTestResult></Results></TestRun>
            """);

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }
}
