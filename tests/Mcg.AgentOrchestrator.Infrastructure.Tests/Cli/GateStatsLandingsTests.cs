using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using SoloOutcome = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptOutcome;

// Each test seeds an isolated directory and uses no running conductor.
public sealed class GateStatsLandingsTests : CliTaskQueryTestSupport, IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Filed = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-stats-landings", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Landings_ReportsHandComputedPerGoalAndFleetValues()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var sources = GateLandingsSources.FromWorkspace(workspace);
        SeedTwoLandings(sources);
        string[] args = ["gate-stats", "landings", "--json"];
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
        Assert.True(CliReadOnlyCommandRunner.IsReadOnlyCommand(args));
        CliCommandHelp.ThrowIfInvalidFlags(args);
        using var document = JsonDocument.Parse(CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, workspace)));
        AssertJson(HandComputedReportWithoutRemoteWork(), document.RootElement);

        var text = CaptureConsole(() => CliGateStatsQueryCommand.Execute(["gate-stats", "landings"], workspace));
        Assert.Contains("builds.gate.cpuSeconds.value=unknown\tbuilds.gate.cpuSeconds.unknownContributors=1", text);
        Assert.Contains("builds.worker-check.cpuSeconds.partial=true", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Landings_MissingOrEmptyRemoteStoreLeavesExistingValuesUnchanged(bool emptyStore)
    {
        var sources = IsolatedSources();
        SeedTwoLandings(sources);
        if (emptyStore)
            File.WriteAllText(sources.RemoteHealthPath, "");
        Assert.Equal(emptyStore, File.Exists(sources.RemoteHealthPath));

        using var document = JsonDocument.Parse(Run(sources, ["--json"]));
        AssertJson(HandComputedReportWithoutRemoteWork(), document.RootElement);
    }

    [Fact]
    public void Landings_AllocatesRemoteLaneCpuAcrossSharedGatesAndGoals()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var sources = GateLandingsSources.FromWorkspace(workspace);
        Assert.Equal(RemoteExecutorHealthLedger.ResolveStorePath(workspace.ExecutionDirectory), sources.RemoteHealthPath);
        WriteEvents(sources, "a", Event("a", "GoalCreated", 0, 0), Event("a", "GoalLanded", 5, 1));
        WriteEvents(sources, "b", Event("b", "GoalCreated", 0, 0), Event("b", "GoalLanded", 6, 1));
        WriteGrouped(sources, "train-ab", ["a", "b"]);
        WriteSolo(sources, "b", "solo-b", SoloOutcome.Passed, minute: 1);
        WriteSolo(sources, "c", "solo-c", SoloOutcome.Passed, minute: 1);
        Write(sources.RemoteHealthPath, "{malformed");
        AppendRemote(sources, "train-ab", 8, goalId: "a", minute: 7);
        AppendRemote(sources, "focused-a", 3, goalId: "a");
        AppendRemote(sources, "orphan", 100);
        AppendRemote(sources, "focused-c", 50, goalId: "c");
        AppendRemote(sources, "solo-c", 40, goalId: "a");
        AppendRemote(sources, "late-focused-a", 30, goalId: "a", minute: 7);

        using var measured = JsonDocument.Parse(CaptureConsole(() =>
            CliGateStatsQueryCommand.Execute(["gate-stats", "landings", "--json"], workspace)));
        var rows = measured.RootElement.GetProperty("landings").EnumerateArray().ToArray();
        Assert.Equal(new[] { "b", "a" }, rows.Select(row => row.GetProperty("goalId").GetString()));
        AssertJson(Remote(0.5, 4), rows[0].GetProperty("remote"));
        AssertJson(Remote(1.5, 7), rows[1].GetProperty("remote"));
        var fleet = measured.RootElement.GetProperty("fleet");
        AssertJson(Stat(1, 1.5, 2), fleet.GetProperty("remote.recordCount"));
        AssertJson(Stat(5.5, 7, 11), fleet.GetProperty("remote.cpuSeconds"));

        using var filtered = JsonDocument.Parse(Run(sources, ["--last", "1", "--json"]));
        var onlyLanding = Assert.Single(filtered.RootElement.GetProperty("landings").EnumerateArray());
        Assert.Equal("b", onlyLanding.GetProperty("goalId").GetString());
        AssertJson(Remote(0.5, 4), onlyLanding.GetProperty("remote"));
        var filteredFleet = filtered.RootElement.GetProperty("fleet");
        AssertJson(Stat(0.5, 0.5, 0.5), filteredFleet.GetProperty("remote.recordCount"));
        AssertJson(Stat(4, 4, 4), filteredFleet.GetProperty("remote.cpuSeconds"));

        AppendRemote(sources, "solo-b", null);
        using var unknown = JsonDocument.Parse(Run(sources, ["--json"]));
        var unknownRows = unknown.RootElement.GetProperty("landings").EnumerateArray().ToArray();
        AssertJson(Remote(1.5, null, unknownContributors: 1), unknownRows[0].GetProperty("remote"));
        AssertJson(Remote(1.5, 7), unknownRows[1].GetProperty("remote"));
        var unknownFleet = unknown.RootElement.GetProperty("fleet");
        AssertJson(Stat(1.5, 1.5, 3), unknownFleet.GetProperty("remote.recordCount"));
        AssertJson(Stat(7, 7, null, unknown: 1, unknownContributors: 1), unknownFleet.GetProperty("remote.cpuSeconds"));

        var text = Run(sources, []);
        var textRows = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var goalRow = Assert.Single(textRows, row => row.StartsWith("goalId=b\t", StringComparison.Ordinal));
        Assert.Contains("remote.recordCount=1.5", goalRow, StringComparison.Ordinal);
        Assert.Contains("remote.cpuSeconds.value=unknown", goalRow, StringComparison.Ordinal);
        var cpuRow = Assert.Single(textRows, row => row.StartsWith("metric=remote.cpuSeconds\t", StringComparison.Ordinal));
        Assert.Contains("\ttotal=unknown\tunknown=1\tunknownContributors=1", cpuRow, StringComparison.Ordinal);
    }

    private static object HandComputedReportWithoutRemoteWork() =>
        new
        {
            durationUnit = "seconds",
            cpuUnit = "seconds",
            gateFleetTotals = "Full distinct attempts, including shares of members outside the listed landings.",
            landings = new[]
            {
                new
                {
                    goalId = "b", landedAt = Filed.AddMinutes(5), leadTimeSeconds = 300, dispatchesWithoutRole = 0,
                    dispatches = new Dictionary<string, object>
                    {
                        ["Developer"] = Dispatch(0, 0), ["Planner"] = Dispatch(1, 0), ["Reviewer"] = Dispatch(0, 0)
                    },
                    builds = new Dictionary<string, object> { ["gate"] = Build(1, 3, 0), ["worker-check"] = Build(0, 0, 0) },
                    gates = new { passed = Gate(0.5, 5, 6), failed = Gate(0, 0, 0), unclassified = Gate(0, 0, 0) },
                    remote = Remote(0, 0)
                },
                new
                {
                    goalId = "a", landedAt = Filed.AddMinutes(2), leadTimeSeconds = 120, dispatchesWithoutRole = 1,
                    dispatches = new Dictionary<string, object>
                    {
                        ["Developer"] = Dispatch(2, 1), ["Planner"] = Dispatch(0, 0), ["Reviewer"] = Dispatch(1, 0)
                    },
                    builds = new Dictionary<string, object> { ["gate"] = Build(1, null, 1), ["worker-check"] = Build(2, 2, 1) },
                    gates = new { passed = Gate(1, 6, 8), failed = Gate(1, 4, 4), unclassified = Gate(0, 0, 0) },
                    remote = Remote(0, 0)
                }
            },
            fleet = new Dictionary<string, object>
            {
                ["leadTimeSeconds"] = Stat(210, 300, 420),
                ["dispatchesWithoutRole"] = Stat(0.5, 1, 1),
                ["dispatches.Developer.count"] = Stat(1, 2, 2),
                ["dispatches.Developer.retries"] = Stat(0.5, 1, 1),
                ["dispatches.Planner.count"] = Stat(0.5, 1, 1),
                ["dispatches.Planner.retries"] = Stat(0, 0, 0),
                ["dispatches.Reviewer.count"] = Stat(0.5, 1, 1),
                ["dispatches.Reviewer.retries"] = Stat(0, 0, 0),
                ["builds.gate.receiptCount"] = Stat(1, 1, 2),
                ["builds.gate.cpuSeconds"] = Stat(3, 3, 3, unknown: 1, unknownContributors: 1),
                ["builds.worker-check.receiptCount"] = Stat(1, 2, 2),
                ["builds.worker-check.cpuSeconds"] = Stat(0, 0, 2, unknown: 1, unknownContributors: 1),
                ["gates.passed.attemptCount"] = Stat(0.75, 1, 2),
                ["gates.passed.jobCpuSeconds"] = Stat(5.5, 6, 16),
                ["gates.passed.processesCreated"] = Stat(7, 8, 20),
                ["gates.failed.attemptCount"] = Stat(0.5, 1, 1),
                ["gates.failed.jobCpuSeconds"] = Stat(2, 4, 4),
                ["gates.failed.processesCreated"] = Stat(2, 4, 4),
                ["gates.unclassified.attemptCount"] = Stat(0, 0, 0),
                ["gates.unclassified.jobCpuSeconds"] = Stat(0, 0, 0),
                ["gates.unclassified.processesCreated"] = Stat(0, 0, 0),
                ["remote.recordCount"] = Stat(0, 0, 0),
                ["remote.cpuSeconds"] = Stat(0, 0, 0)
            }
        };

    private static void AssertJson(object expected, JsonElement actual)
    {
        var expectedJson = JsonSerializer.SerializeToElement(expected, WebJson);
        Assert.True(JsonElement.DeepEquals(expectedJson, actual),
            $"Expected {expectedJson.GetRawText()}{Environment.NewLine}Actual {actual.GetRawText()}");
    }

    [Fact]
    public void Landings_ReadsEachStoreFileOnceAndLeavesStoresUnchanged()
    {
        var sources = IsolatedSources();
        var goals = Enumerable.Range(0, 50).Select(i => $"goal-{i:D2}").ToArray();
        foreach (var goal in goals)
        {
            WriteEvents(sources, goal, Event(goal, "GoalCreated", 0, 0), Event(goal, "GoalLanded", 5, 1));
            WriteSolo(sources, goal, $"solo-{goal}", SoloOutcome.Passed, minute: 1);
        }
        var pairs = goals.Chunk(2).ToArray();
        foreach (var pair in pairs)
            WriteGrouped(sources, $"train-{pair[0]}", pair);

        Write(sources.BuildReceiptPaths[0], goals.Take(25).Select(goal => Receipt(goal, "worker-check", 1000)).ToArray());
        Write(sources.BuildReceiptPaths[1], goals.Skip(25).Select(goal => Receipt(goal, "gate", 2000)).ToArray());
        Write(sources.HostSamplesPath,
            goals.Select(goal => Host($"solo-{goal}", "completed", 2, 3, 4))
                .Concat(pairs.Select(pair => Host($"train-{pair[0]}", "completed", 4, 4, 8))).ToArray());
        AppendRemote(sources, $"train-{pairs[0][0]}", 8);

        var files = SnapshotFiles();
        var directories = SnapshotDirectories();
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        IEnumerable<string> CountedRead(string path)
        {
            reads[path] = reads.GetValueOrDefault(path) + 1;
            foreach (var line in SharedJsonlFile.ReadLines(path))
                yield return line;
        }

        using var document = JsonDocument.Parse(Run(sources, ["--last", "50", "--json"], CountedRead));
        Assert.Equal(goals, document.RootElement.GetProperty("landings").EnumerateArray()
            .Select(row => row.GetProperty("goalId").GetString()));
        Assert.Equal(129, files.Length);
        Assert.Equal(files.Select(file => new KeyValuePair<string, int>(file.Path, 1)),
            reads.OrderBy(read => read.Key, StringComparer.Ordinal));
        Assert.Equal(files, SnapshotFiles());
        Assert.Equal(directories, SnapshotDirectories());
    }

    [Theory]
    [InlineData("build")]
    [InlineData("host")]
    [InlineData("remote")]
    public void Landings_RejectsDirectoryAtLedgerPath(string ledger)
    {
        var sources = IsolatedSources();
        var path = ledger switch
        {
            "build" => sources.BuildReceiptPaths[0],
            "host" => sources.HostSamplesPath,
            "remote" => sources.RemoteHealthPath,
            _ => throw new ArgumentOutOfRangeException(nameof(ledger))
        };
        Directory.CreateDirectory(path);

        var error = Assert.Throws<IOException>(() => Run(sources, []));
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Landings_JsonAndTextReportTheSameValues()
    {
        var sources = IsolatedSources();
        SeedTwoLandings(sources);

        using var document = JsonDocument.Parse(Run(sources, ["--json", "--last", "10"]));
        var root = document.RootElement;
        var textRows = Run(sources, []).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var expectedRows = new List<IReadOnlyDictionary<string, string>>
        {
            new Dictionary<string, string>
            {
                ["durationUnit"] = root.GetProperty("durationUnit").GetString()!,
                ["cpuUnit"] = root.GetProperty("cpuUnit").GetString()!,
                ["gateFleetTotals"] = root.GetProperty("gateFleetTotals").GetString()!
            }
        };
        expectedRows.AddRange(root.GetProperty("landings").EnumerateArray().Select(row => JsonCells(row)));
        foreach (var metric in root.GetProperty("fleet").EnumerateObject())
        {
            var row = JsonCells(metric.Value);
            row.Add("metric", metric.Name);
            expectedRows.Add(row);
        }

        Assert.Equal(expectedRows.Count, textRows.Length);
        for (var i = 0; i < textRows.Length; i++)
        {
            var actual = textRows[i].Split('\t').Select(cell => cell.Split('=', 2))
                .ToDictionary(cell => cell[0], cell => cell[1]);
            Assert.Equal(expectedRows[i].OrderBy(cell => cell.Key, StringComparer.Ordinal),
                actual.OrderBy(cell => cell.Key, StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--last", "0")]
    [InlineData("--last", "-1")]
    [InlineData("--last")]
    [InlineData("--last", "x")]
    [InlineData("--last", "2147483648")]
    [InlineData("--json", "--json")]
    [InlineData("--last", "1", "--last", "2")]
    [InlineData("positional")]
    public void Landings_RejectsInvalidArguments(params string[] flags)
    {
        Assert.Contains("gate-stats landings [--last <n>] [--json]", CliCommandHelp.GateStatsUsage, StringComparison.Ordinal);
        Assert.Equal(CliCommandHelp.GateStatsUsage, Assert.Throws<ArgumentException>(() => Run(IsolatedSources(), flags)).Message);
    }

    [Fact]
    public void Landings_DerivesGateJobCpuAndProcessesFromGateOwnerSamplesWhenSummaryHasNoJobCounters()
    {
        var sources = IsolatedSources();
        SeedGateWindow(sources, "g", 2, new { });
        var store = new HostAttributionStore(HostAttributionStore.Beside(sources.HostSamplesPath));
        AppendGateOwner(store, Filed.AddSeconds(109), 9000, 100);
        AppendGateOwner(store, Filed.AddSeconds(110), 4000, 3);
        AppendGateOwner(store, Filed.AddSeconds(120), 2000, 5);
        AppendGateOwner(store, Filed.AddSeconds(121), 9000, 100);

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var landing = Assert.Single(report.RootElement.GetProperty("landings").EnumerateArray());
        AssertJson(Gate(1, 30, 8), landing.GetProperty("gates").GetProperty("passed"));
        var fleet = report.RootElement.GetProperty("fleet");
        AssertJson(Stat(30, 30, 30), fleet.GetProperty("gates.passed.jobCpuSeconds"));
        AssertJson(Stat(8, 8, 8), fleet.GetProperty("gates.passed.processesCreated"));
    }

    [Fact]
    public void Landings_PrefersSummaryJobCountersAndReportsUnknownWithoutUsableGateOwnerSamples()
    {
        var sources = IsolatedSources();
        SeedGateWindow(sources, "summary", 2, new
        {
            userTimeTicks = Peak(2 * TimeSpan.TicksPerSecond),
            kernelTimeTicks = Peak(3 * TimeSpan.TicksPerSecond),
            processesCreated = Peak(4)
        });
        SeedGateWindow(sources, "empty", 3, new { });
        SeedGateWindow(sources, "missing-cpu", 4, new { });
        SeedGateWindow(sources, "missing-processes", 5, new { });
        SeedGateWindow(sources, "partial", 6, new { processesCreated = Peak(7) });
        var store = new HostAttributionStore(HostAttributionStore.Beside(sources.HostSamplesPath));
        AppendGateOwner(store, Filed.AddMinutes(2), 4000, 30);
        AppendGateOwner(store, Filed.AddMinutes(4).AddSeconds(-5), 1000, 2);
        AppendGateOwner(store, Filed.AddMinutes(4), null, 3);
        AppendGateOwner(store, Filed.AddMinutes(5), 0, null);
        AppendGateOwner(store, Filed.AddMinutes(6), 4000, 30);

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var passed = report.RootElement.GetProperty("landings").EnumerateArray()
            .ToDictionary(row => row.GetProperty("goalId").GetString()!, row => row.GetProperty("gates").GetProperty("passed"));
        AssertJson(Gate(1, 5, 4), passed["summary"]);
        AssertJson(Measure(null, 1), passed["empty"].GetProperty("jobCpuSeconds"));
        AssertJson(Measure(null, 1), passed["empty"].GetProperty("processesCreated"));
        AssertJson(Measure(null, 1), passed["missing-cpu"].GetProperty("jobCpuSeconds"));
        AssertJson(Measure(5, 0), passed["missing-cpu"].GetProperty("processesCreated"));
        AssertJson(Measure(0, 0), passed["missing-processes"].GetProperty("jobCpuSeconds"));
        AssertJson(Measure(null, 1), passed["missing-processes"].GetProperty("processesCreated"));
        AssertJson(Measure(null, 1), passed["partial"].GetProperty("jobCpuSeconds"));
        AssertJson(Measure(7, 0), passed["partial"].GetProperty("processesCreated"));
    }

    private const string TrainId = "78c97ec1e4b04fe5b9e2e4133cb9c9b5";
    private const string FirstMember = "e5616ed8aaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SecondMember = "adefe271bbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void Landings_TrainWithoutOwnHostRecordUsesMemberHostSamples()
    {
        var sources = IsolatedSources();
        SeedTrain(sources, [FirstMember], 3);
        WriteHostWindow(sources, "e5616ed8-gate-20261201000200000-" + TrainId, 2, new { }, "failed");
        var store = new HostAttributionStore(HostAttributionStore.Beside(sources.HostSamplesPath));
        AppendGateOwner(store, Filed.AddSeconds(109), 9000, 100);
        AppendGateOwner(store, Filed.AddSeconds(110), 4000, 3);
        AppendGateOwner(store, Filed.AddSeconds(120), 2000, 5);
        AppendGateOwner(store, Filed.AddSeconds(121), 9000, 100);

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var gates = Assert.Single(report.RootElement.GetProperty("landings").EnumerateArray()).GetProperty("gates");
        AssertJson(Gate(1, 30, 8), gates.GetProperty("failed"));
        AssertJson(Gate(0, 0, 0), gates.GetProperty("unclassified"));
    }

    [Theory]
    [InlineData("E5616ed8-gate-other", 2, 3)]
    [InlineData("e5616ed8-gate-before", 0, 3)]
    [InlineData("e5616ed8-gate-after", 4, 3)]
    [InlineData("e5616ed8-gate-open", 1, null)]
    public void Landings_TrainWithoutInWindowMemberHostStaysUnclassified(string id, int minute, int? end)
    {
        var sources = IsolatedSources();
        SeedTrain(sources, [FirstMember], end);
        Write(sources.HostSamplesPath, Host(id, "completed", 1, 2, 4, minute));

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var gates = Assert.Single(report.RootElement.GetProperty("landings").EnumerateArray()).GetProperty("gates");
        AssertJson(new { attemptCount = 1, jobCpuSeconds = Measure(null, 1), processesCreated = Measure(null, 1) },
            gates.GetProperty("unclassified"));
    }

    [Fact]
    public void Landings_TrainCountsLatestMemberHostOnceAndSplitsAcrossGoals()
    {
        var sources = IsolatedSources();
        SeedTrain(sources, [FirstMember, SecondMember], 3);
        WriteHostWindow(sources, "e5616ed8-gate-early", 2, new { }, "failed");
        WriteHostWindow(sources, "adefe271-gate-late", 3, new { }, "completed");
        var store = new HostAttributionStore(HostAttributionStore.Beside(sources.HostSamplesPath));
        AppendGateOwner(store, Filed.AddMinutes(2), 9000, 100);
        AppendGateOwner(store, Filed.AddMinutes(3), 4000, 8);

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var landings = report.RootElement.GetProperty("landings");
        Assert.Equal(2, landings.GetArrayLength());
        foreach (var row in landings.EnumerateArray())
            AssertJson(Gate(0.5, 10, 4), row.GetProperty("gates").GetProperty("passed"));
        var fleet = report.RootElement.GetProperty("fleet");
        Assert.Equal(20d, fleet.GetProperty("gates.passed.jobCpuSeconds").GetProperty("total").GetDouble());
        Assert.Equal(8d, fleet.GetProperty("gates.passed.processesCreated").GetProperty("total").GetDouble());
    }

    [Fact]
    public void Landings_TrainWithOwnHostRecordIgnoresMemberHostRecords()
    {
        var sources = IsolatedSources();
        SeedTrain(sources, [FirstMember], 3);
        Write(sources.HostSamplesPath, Host(TrainId, "completed", 2, 3, 4, 1),
            Host("e5616ed8-gate-later", "failed", 10, 20, 80, 2));

        using var report = JsonDocument.Parse(Run(sources, ["--json"]));
        var gates = Assert.Single(report.RootElement.GetProperty("landings").EnumerateArray()).GetProperty("gates");
        AssertJson(Gate(1, 5, 4), gates.GetProperty("passed"));
    }

    private static void SeedTrain(GateLandingsSources sources, string[] goals, int? end)
    {
        foreach (var goal in goals)
            WriteEvents(sources, goal, Event(goal, "GoalCreated", 0, 0), Event(goal, "GoalLanded", 5, 1));
        WriteGrouped(sources, TrainId, goals, end is int minute ? Filed.AddMinutes(minute) : null);
    }

    private static void SeedGateWindow(GateLandingsSources sources, string goal, int minute, object resources)
    {
        WriteEvents(sources, goal, Event(goal, "GoalCreated", 0, 0), Event(goal, "GoalLanded", minute, 1));
        WriteSolo(sources, goal, goal, SoloOutcome.Passed, minute - 1);
        WriteHostWindow(sources, goal, minute, resources, "completed");
    }

    private static void WriteHostWindow(GateLandingsSources sources, string goal, int minute, object resources, string outcome)
    {
        var end = Filed.AddMinutes(minute);
        Directory.CreateDirectory(Path.GetDirectoryName(sources.HostSamplesPath)!);
        File.AppendAllLines(sources.HostSamplesPath, new[]
        {
            JsonSerializer.Serialize(new { kind = "sample", version = 1, attemptKey = goal, observedAt = end.AddSeconds(-10) }),
            JsonSerializer.Serialize(new { kind = "sample", version = 1, attemptKey = goal, observedAt = end }),
            JsonSerializer.Serialize(new
            {
                kind = "summary", version = 1, gateAttemptId = goal, attemptKey = goal, outcome,
                observedAt = end, sampleCount = 2, launchesPerSecond = 0, resources
            })
        });
    }

    private static void AppendGateOwner(HostAttributionStore store, DateTimeOffset at, ulong? millicores, ulong? processes)
    {
        var owners = HostAttributionSample.OwnerNames.ToDictionary(name => name, _ => HostAttributionMeters.Zero);
        owners[HostAttributionSample.Gate] = new(millicores, 0, processes, 0, 0);
        store.Append(new(at, 17, true, new(16000, 0, null, 0, 0), owners));
    }

    private static void SeedTwoLandings(GateLandingsSources sources)
    {
        WriteEvents(sources, "a", Event("a", "GoalCreated", 0, 0), Event("a", "GoalCreated", 1, 1),
            Event("a", "TaskDispatched", 1, 2, "Developer"), Event("a", "TaskDispatched", 1, 2, "Developer"),
            Event("a", "TaskDispatched", 1, 3, "Developer"), Event("a", "TaskDispatched", 1, 4, "Reviewer"),
            Event("a", "TaskDispatched", 1, 5), Event("a", "GoalLanded", 2, 6),
            Event("a", "TaskDispatched", 3, 7, "Planner"));
        WriteEvents(sources, "b", Event("b", "GoalCreated", 0, 0), Event("b", "GoalLanded", 1, 1),
            Event("b", "TaskDispatched", 2, 2, "Planner"), Event("b", "GoalLanded", 5, 3));
        WriteEvents(sources, "c", Event("c", "GoalCreated", 0, 0));
        Write(sources.BuildReceiptPaths[0], Receipt("a", "worker-check", 2000), Receipt("a", "worker-check", null),
            Receipt("a", "gate", null), Receipt("a", "gate", 99000, minute: 3), Receipt("b", "gate", 3000));
        WriteSolo(sources, "a", "pass-a", SoloOutcome.Passed, minute: 1);
        WriteSolo(sources, "a", "fail-a", SoloOutcome.Failed, minute: 1);
        WriteSolo(sources, "a", "after-a", SoloOutcome.Passed, minute: 3);
        WriteGrouped(sources, "train", ["b", "c", "c"]);
        Write(sources.HostSamplesPath, Host("train", "completed", 8, 2, 12), Host("pass-a", "completed", 4, 2, 8),
            Host("fail-a", "failed", 1, 3, 4), Host("train", "failed", 1, 1, 1, minute: 1));
    }

    private GateLandingsSources IsolatedSources() => new(
        [Path.Combine(_root, "build-receipts.jsonl"), Path.Combine(_root, "other-receipts.jsonl")],
        Path.Combine(_root, "gate-host-samples.jsonl"), Path.Combine(_root, "acceptance-gate-attempts"),
        Path.Combine(_root, "grouped-gate-attempts"), Path.Combine(_root, "goal-events"),
        Path.Combine(_root, RemoteExecutorHealthLedger.FileName));

    private static string Run(GateLandingsSources sources, string[] flags, Func<string, IEnumerable<string>>? read = null)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        CliGateStatsLandingsCommand.Execute(["gate-stats", "landings", .. flags], sources, output, read);
        return output.ToString();
    }

    private static object Dispatch(int count, int retries) => new { count, retries };
    private static object Build(int receiptCount, double? cpu, int unknown) => new { receiptCount, cpuSeconds = Measure(cpu, unknown) };
    private static object Gate(double attemptCount, double cpu, double processes) =>
        new { attemptCount, jobCpuSeconds = Measure(cpu, 0), processesCreated = Measure(processes, 0) };
    private static object Remote(double recordCount, double? cpu, int unknownContributors = 0) =>
        new { recordCount, cpuSeconds = Measure(cpu, unknownContributors) };
    private static object Measure(double? value, int unknownContributors) =>
        new { value, unknownContributors, partial = value.HasValue && unknownContributors > 0 };
    private static object Stat(double median, double p95, double? total, int unknown = 0, int unknownContributors = 0) =>
        new { median, p95, total, unknown, unknownContributors, partial = total.HasValue && unknownContributors > 0 };

    private static Dictionary<string, string> JsonCells(JsonElement node, string prefix = "")
    {
        var cells = new Dictionary<string, string>();
        foreach (var property in node.EnumerateObject())
        {
            var key = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var cell in JsonCells(property.Value, key + "."))
                    cells.Add(cell.Key, cell.Value);
                continue;
            }

            cells.Add(key, property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString()!,
                JsonValueKind.Null => "unknown",
                _ => property.Value.GetRawText()
            });
        }

        return cells;
    }

    private static string Event(string goalId, string eventType, int minute, int cursor, string? role = null) =>
        JsonSerializer.Serialize(new { goalId, eventType, timestamp = Filed.AddMinutes(minute), cursor, role }, WebJson);

    private static string Receipt(string goal, string origin, double? cpu, int minute = 1) =>
        new BuildReceipt(Filed.AddMinutes(minute), goal, origin, "wbc1:git-tree:sample", ["App.csproj"], 3000, cpu,
            cpu is null ? "unavailable" : null, "miss").ToJson();

    private static void AppendRemote(GateLandingsSources sources, string attemptId, double? cpu, string? goalId = null, int minute = 2)
    {
        var binding = new RemoteLaneBinding("executor", "lane", "commit", "tree", "main", "filter", "manifest");
        RemoteExecutorHealthLedger.Append(sources.RemoteHealthPath,
            new(Filed.AddMinutes(minute), binding.ExecutorId, attemptId, binding.Lane, RemoteLaneOutcomeCode.Accepted,
                null, binding, binding, GoalId: goalId, RemoteTestHostCpuSeconds: cpu));
    }

    private static string Host(string gateAttemptId, string outcome, long user, long kernel, long processes, int minute = 2) =>
        JsonSerializer.Serialize(new
        {
            kind = "summary", version = 1, gateAttemptId, outcome, observedAt = Filed.AddMinutes(minute), sampleCount = 1,
            launchesPerSecond = (double?)null,
            resources = new
            {
                userTimeTicks = Peak(user * TimeSpan.TicksPerSecond),
                kernelTimeTicks = Peak(kernel * TimeSpan.TicksPerSecond),
                processesCreated = Peak(processes)
            }
        }, WebJson);

    private static object Peak(long peak) => new { peak, p95 = peak };

    private static void WriteEvents(GateLandingsSources sources, string goal, params string[] lines) =>
        Write(Path.Combine(sources.GoalEventsDirectory, goal + ".jsonl"), lines);

    private static void WriteSolo(GateLandingsSources sources, string goalId, string attemptId, SoloOutcome outcome, int minute)
    {
        var path = Path.Combine(sources.SoloAttemptsRoot, goalId, attemptId + ".attempt.json");
        var at = Filed.AddMinutes(minute);
        var attempt = new ConductorParallelAcceptanceAttempt(attemptId, goalId, goalId, 0, null, null, at, at, 0, outcome,
            "", "", "", "", "", path);
        Write(path, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(WebJson) { WriteIndented = true }));
    }

    private static void WriteGrouped(GateLandingsSources sources, string attemptId, string[] goals, DateTimeOffset? reconciledAt = null)
    {
        var path = Path.Combine(sources.GroupedAttemptsRoot, attemptId + ".attempt.json");
        var members = goals.Select(id => new ConductorGroupedGateMember(id, "", "", [], [], ChangeRiskTier.Behavior)).ToArray();
        var attempt = new ConductorGroupedGateAttempt(attemptId, "merge-train", members, "", "", "", "", Filed.AddMinutes(1), 0, 0,
            path, "", "", "", "", "", "{}", Outcome: "Reconciled", ReconciledAt: reconciledAt);
        Write(path, JsonSerializer.Serialize(attempt, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void Write(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    private (string Path, string Hash)[] SnapshotFiles() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => (path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).ToArray();

    private string[] SnapshotDirectories() => Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).ToArray();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
