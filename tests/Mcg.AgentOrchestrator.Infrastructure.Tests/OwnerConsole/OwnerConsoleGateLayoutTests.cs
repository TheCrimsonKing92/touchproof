// Parallel-safe: fixed clocks, private log files and scoped probe overrides.
using System.Text.Json;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using LiveGateOccupant = Mcg.AgentOrchestrator.Infrastructure.GateLoadContextProbe.LiveGateOccupant;

public sealed class OwnerConsoleGateLayoutTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddHours(2);
    private static readonly LiveGateOccupant Main = new(4101, null, 0, TimeSpan.Zero,
        RunClass: GateHeartbeatRunClass.Acceptance, RunId: MainFullVerificationRunner.RunId("d9cae13c3"));
    private static readonly LiveGateOccupant Train = new(4102, null, 1, TimeSpan.Zero,
        RunClass: GateHeartbeatRunClass.Acceptance, RunId: ConductorDriver.TrainGateRunIdentity(["16ddd10401", "3bbdaf2d02"]));
    private static readonly LiveGateOccupant GoalGate = new(4103, "10286051abcdef0123456789abcdef01", 2, TimeSpan.Zero,
        RunClass: GateHeartbeatRunClass.Acceptance);
    private static readonly LiveGateOccupant Focused = new(4104, "focused-goal", 3, TimeSpan.Zero,
        RunClass: GateHeartbeatRunClass.FocusedEvidence);
    private static readonly LiveGateOccupant Foreign = new(4105, "foreign-goal", 4, TimeSpan.Zero,
        RunClass: GateHeartbeatRunClass.Acceptance, OwnerStateDirectory: "foreign-state");

    [Fact]
    public void MainVerificationOccupant_HeaderNamesRunPrefixAndElapsed_CompactAndFull()
    {
        var captures = 0;
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
        {
            captures++;
            return [Main];
        });

        var gate = Assert.IsType<OwnerConsoleGateProgress>(LoadGateProgress());

        const string expected = "gate: main verification d9cae13c 17m";
        Assert.Equal(expected, OwnerConsoleGateFormatter.StatusSegment(gate));
        Assert.Equal(expected, OwnerConsoleGateFormatter.StatusSegment(gate, compact: true));
        Assert.Equal(expected, Assert.Single(Render(gate, 120)));
        Assert.Equal(1, captures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Header_MatchedGoalOccupant_PreservesGoalWording(bool withMainVerification)
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            withMainVerification ? [GoalGate, Main] : [GoalGate]);
        var gate = Assert.IsType<OwnerConsoleGateProgress>(LoadGateProgress(GoalGate.GoalId));
        var goal = Assert.Single(gate.AcceptanceOccupants!, occupant => occupant.Kind == OwnerConsoleAcceptanceOccupantKind.Goal);
        Assert.NotNull(goal.Progress);

        var prefix = withMainVerification ? "gate: main verification d9cae13c 17m; " : "gate: ";
        const string goalStatus = "solo 1028 schedule unknown ETA unknown";
        Assert.Equal(prefix + goalStatus, OwnerConsoleGateFormatter.StatusSegment(gate, compact: true));
        Assert.Equal(prefix + goalStatus + " elapsed 2m", OwnerConsoleGateFormatter.StatusSegment(gate));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MainVerificationOccupant_BoardNamesBlocker(bool held, bool staleMember)
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => [Main]);
        const string id = "11111111111111111111111111111111";
        var gate = Assert.IsType<OwnerConsoleGateProgress>(LoadGateProgress(staleMember ? id : null));
        Assert.Equal(staleMember, gate.ForMember(id) is { Live: true });
        var clock = new OwnerConsoleTestClock { Now = Now };
        var harness = new OwnerConsoleHarness(clock);
        harness.AddGoal(id, "Queued goal", AgentRole.Developer);
        var snapshot = harness.Kernel.ExportSnapshot();
        var goal = Assert.Single(snapshot.Goals);
        harness.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = [goal with
            {
                Status = GoalStatus.Verified,
                Tasks = goal.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
                LandingBlocker = held
                    ? new("untyped/AcceptanceQueue", "queue", "queue", Now.AddMinutes(-83), "unmapped", "unmapped")
                    : null
            }]
        });

        var board = await new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
            new Epics(), clock, gateProgress: _ => gate).BuildBoardAsync();

        Assert.Equal("waiting for gate (1st in queue) behind main verification, 17m in", Assert.Single(board.Board).Stage);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    public void HeaderListsEachCountedOccupantAndShowsIdleOnlyWhenNoneCount(int mask, bool uncountedOnly)
    {
        using var owner = GateHeartbeatOwner.Push("console-state");
        var candidates = new[] { Main, Train, GoalGate };
        var selected = candidates.Where((_, i) => (mask & (1 << i)) != 0).Reverse().ToArray();
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => uncountedOnly ? [Focused, Foreign] : selected);
        var gate = Assert.IsType<OwnerConsoleGateProgress>(LoadGateProgress());
        var labels = new[] { "main verification d9cae13c 17m", "train 16ddd104+1 17m", "goal 10286051 17m" };
        var expected = mask == 0 ? "gate: idle" : "gate: " +
            string.Join("; ", labels.Where((_, i) => (mask & (1 << i)) != 0));

        Assert.Equal(expected, OwnerConsoleGateFormatter.StatusSegment(gate));
        Assert.Equal(expected, OwnerConsoleGateFormatter.StatusSegment(gate, compact: true));
    }

    [Fact]
    public void StaleConductLogTrainDoesNotOccupyAnEmptyGate()
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        var stale = Model();
        var gate = stale with { AcceptanceOccupants = OwnerConsoleAcceptanceOccupants.Capture(stale, Now) };

        Assert.Equal("gate: idle", OwnerConsoleGateFormatter.StatusSegment(gate));
        Assert.Equal("gate: idle", OwnerConsoleGateFormatter.StatusSegment(gate, compact: true));
    }

    [Fact]
    public void ConsoleAndAdmissionCountTheSameCanonicalIdentities()
    {
        using var owner = GateHeartbeatOwner.Push("console-state");
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            [Foreign, GoalGate with { ProcessId = 4106 }, Main, Focused, Train, GoalGate,
                GoalGate with { ProcessId = 4107, GoalId = "10286051abcdef0123456789abcdef02" }]);
        var gate = Assert.IsType<OwnerConsoleGateProgress>(LoadGateProgress());
        var observed = GateLoadContextProbe.CaptureLiveGateOccupants();
        var capacity = new ConductorAcceptanceCapacitySnapshot([]);
        var census = ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(), capacity, observed);

        var identities = Assert.IsAssignableFrom<IReadOnlyList<OwnerConsoleAcceptanceOccupant>>(gate.AcceptanceOccupants)
            .Select(occupant => occupant.Identity).Order(StringComparer.Ordinal);
        var admissionIdentities = census.Entries.SelectMany(entry => entry.GoalIds.Count == 0
            ? new[] { entry.Label } : entry.GoalIds.Select(id => $"goal:{id}")).Order(StringComparer.Ordinal);
        Assert.Equal(4, census.OccupiedCount);
        Assert.Equal(admissionIdentities, identities);

        var withInProcessMain = ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(), capacity, observed, Main.RunId);
        Assert.Equal(census.OccupiedCount, withInProcessMain.OccupiedCount);
        Assert.Contains("main-full-verification", withInProcessMain.Occupants);
    }

    [Fact]
    public void UnavailableOccupancyDoesNotLoadAnIdleGate()
    {
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            throw new GateLoadContextProbe.LoadProbeUnavailableException("injected probe failure"));

        Assert.Null(LoadGateProgress());
    }

    private static OwnerConsoleGateProgress? LoadGateProgress(string? conductLogMember = null)
    {
        var root = Directory.CreateTempSubdirectory("owner-console-occupancy-");
        try
        {
            var log = Path.Combine(root.FullName, "conduct.jsonl");
            File.WriteAllText(log, conductLogMember is null ? "" : JsonSerializer.Serialize(new
            {
                timestamp = Now.AddMinutes(-2),
                eventKind = "gate-progress",
                goalId = conductLogMember,
                detail = $"PHASE_PROGRESS goal={conductLogMember} phase=verification-check target=A elapsed_ms=0"
            }) + "\n");
            return new OwnerConsoleGateProgressLoader(log, Path.Combine(root.FullName, "manifest.json"),
                Path.Combine(root.FullName, "durations.jsonl"), new OwnerConsoleTestClock { Now = Now },
                readManifest: _ => """{"engine":{"infrastructureTestLanes":[]}}""",
                occupantStartedAt: _ => Now.AddMinutes(-17).AddSeconds(-59)).Load(new Dictionary<string, string>());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult("");
    }

    [Fact]
    public void FailingTrain_Collapsed_RendersExactGroupedColumns()
    {
        Assert.Equal(new[]
        {
            "GATE train | elapsed 29m | FAILING, confirming 1 failure(s)",
            "  ca798e7c  First",
            "  171a09ca  Second",
            " x 1 failed   > 4 running   + 4 passed   = 1 cached   . 1 queued",
            "FAILED",
            " x Remainder                     1091s / 970s  local slot 0  failed",
            "     AlphaCase.FailsOnPurpose",
            "     BetaCase.AlsoFails",
            "     GammaCase.Fails",
            "     DeltaCase.Fails",
            "     confirming: re-running 1 failed test(s), 60s",
            "RUNNING (longest pole first)",
            "  lanes",
            " > Process spawning parallel      772s / 555s  mcg-exec-2    [##########]",
            " > Fast lane                      100s / 600s  local slot 1  [#---------]",
            " > Goal worktree cleanup cohort   290s / 573s  mcg-exec-1    [#####-----]",
            "  checks",
            " > provider environment tests      40s / ?     local         [----------]",
            "QUEUED",
            " . Mtp managed project rebuild       - / 210s  local",
            "BASELINE  1 comparison runs: 1 passed (Enter to expand)",
            "PASSED  4 lanes, 1 checks (Enter to expand)",
            "WHERE   local 0 [##########]   local 1 [----------]   mcg-exec-1 [----------]  …",
        }, Render(Model(), 80));
    }

    [Fact]
    public void Expanded_PassedAndBaseline_ShowGroupedRows()
    {
        var lines = Render(Model(), 120, true);
        var baseline = Array.FindIndex(lines, line => line.StartsWith("BASELINE"));
        var passed = Array.FindIndex(lines, line => line.StartsWith("PASSED"));
        Assert.Equal("BASELINE  1 comparison runs: 1 passed (Enter to collapse)", lines[baseline]);
        Assert.StartsWith(" + cli tests [trusted main baseline]", lines[baseline + 1]);
        Assert.Equal("PASSED  4 lanes, 1 checks (Enter to collapse)", lines[passed]);
        Assert.Equal("  lanes", lines[passed + 1]);
        Assert.StartsWith(" + Passed A", lines[passed + 2]);
        Assert.StartsWith(" + Passed B", lines[passed + 3]);
        Assert.StartsWith(" + Passed C", lines[passed + 4]);
        Assert.StartsWith(" = Cached", lines[passed + 5]);
        Assert.Equal("  checks", lines[passed + 6]);
        Assert.StartsWith(" + cli tests ", lines[passed + 7]);
    }

    [Fact]
    public void PassingGate_ShowsProgressAndNoFailedSection()
    {
        var gate = Model() with { Lanes = Model().Lanes.Where(row => row.Outcome != "failed").ToArray() };
        var lines = Render(gate);
        Assert.DoesNotContain("FAILED", lines);
        Assert.Equal(OwnerConsoleGateFormatter.ProgressLine(gate), lines[4]);
        Assert.EndsWith("ETA ~9m left", OwnerConsoleGateFormatter.StatusSegment(gate));
        Assert.EndsWith("FAILING", OwnerConsoleGateFormatter.StatusSegment(Model()));
    }

    [Fact]
    public void BaselineStates_AreExcludedFromOrdinarySectionsAndCounts()
    {
        var gate = Model();
        var changed = gate with { Lanes = gate.Lanes.Concat(new[]
        {
            Lane("core tests [trusted main baseline]", OwnerConsoleGateLaneState.Done, "failed", manifest: false),
            Lane("execution tests [trusted main baseline]", OwnerConsoleGateLaneState.Running, manifest: false)
        }).ToArray() };
        var before = Render(gate, 120);
        var collapsed = Render(changed, 120);
        Assert.Equal(before[0], collapsed[0]);
        Assert.Equal(before[3], collapsed[3]);
        Assert.Contains("BASELINE  3 comparison runs: 1 failed, 1 running, 1 passed (Enter to expand)", collapsed);
        Assert.DoesNotContain(collapsed, line => line.Contains("core tests") || line.Contains("execution tests"));
        var expanded = Render(changed, 120, true);
        var index = Array.FindIndex(expanded, line => line.StartsWith("BASELINE"));
        Assert.StartsWith(" x core tests", expanded[index + 1]);
        Assert.StartsWith(" > execution tests", expanded[index + 2]);
        Assert.StartsWith(" + cli tests [trusted main baseline]", expanded[index + 3]);
    }

    [Fact]
    public void KindPrecedence_AttributionThenBaselineThenManifest_DeterminesGrouping()
    {
        var gate = Model() with { Lanes = new[]
        {
            Lane("x [trusted main baseline]", OwnerConsoleGateLaneState.Done, "passed"),
            Lane("x [trusted main baseline]", OwnerConsoleGateLaneState.Running, manifest: true) with
                { IsAttribution = true, Target = "reviewer focused evidence: Signal" },
            Lane("unrelated check", OwnerConsoleGateLaneState.Running, manifest: false),
            Lane("done lane", OwnerConsoleGateLaneState.Done, "passed")
        } };
        var lines = Render(gate, 120, true);
        Assert.Equal(" x 0 failed   > 1 running   + 1 passed   = 0 cached   . 0 queued", lines[3]);
        Assert.Contains("  checks", lines);
        Assert.Contains("  confirming", lines);
        Assert.Contains(lines, line => line.StartsWith(" > confirming failure: Signal"));
        Assert.Contains(lines, line => line.StartsWith(" + x [trusted main baseline]"));
        Assert.Contains("BASELINE  1 comparison runs: 1 passed (Enter to collapse)", lines);
        Assert.Contains("PASSED  1 lanes (Enter to collapse)", lines);
    }

    [Fact]
    public void OnlyPassedLanes_OmitsEmptySectionsAndSubheaders()
    {
        var gate = Model() with { Lanes = [Lane("one lane", OwnerConsoleGateLaneState.Done, "passed")] };
        var lines = Render(gate);
        Assert.Equal(new[] { "GATE train | elapsed 29m", "  ca798e7c  First", "  171a09ca  Second",
            " x 0 failed   > 0 running   + 1 passed   = 0 cached   . 0 queued",
            "[######----] estimate 62%  ~9m left", "PASSED  1 lanes (Enter to expand)", "WHERE   local [##########]" }, lines);
        Assert.DoesNotContain(Render(gate, 120, true).Skip(1 + gate.Members.Count), line => line.StartsWith("  "));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(120)]
    public void ExpandedRows_ShareTimeLocationOutcomeAndElapsedEndColumns(int width)
    {
        AssertColumns(Render(Model(), width, true));
    }

    [Fact]
    public void NamesWithinCap_AtWidth120_RemainUncutAcrossExpandedSections()
    {
        var gate = Model();
        var lines = Render(gate, 120, true);
        var rows = gate.Lanes.Select(row => (Row: row, Name: row.IsAttribution
            ? OwnerConsoleGateFormatter.AttributionName(row) : row.Name)).Where(item => item.Name.Length <= 33).ToArray();
        Assert.NotEmpty(rows);
        foreach (var (row, name) in rows)
        {
            var prefix = $" {OwnerConsoleGateFormatter.Marker(row)} {name.PadRight(33)}  ";
            var line = Assert.Single(lines, line => line.StartsWith(prefix, StringComparison.Ordinal));
            Assert.Equal(name, line.Substring(3, 33).TrimEnd());
            Assert.DoesNotContain('…', line.Substring(3, 33));
        }
        AssertColumns(lines);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(120)]
    public void LongNames_RespectThirtyThreeCharacterCapAndPreserveOtherColumns(int width)
    {
        var gate = Model() with { Lanes = Model().Lanes.Select((row, index) =>
            index == 2 ? row with { Name = new string('N', 60) } : row).ToArray() };
        var lines = Render(gate, width, true);
        Assert.Contains(lines, line => line.Contains(new string('N', 32) + "…"));
        Assert.Contains(lines, line => line.Contains("100s / 600s  local slot 1  [#---------]"));
        AssertColumns(lines);
        Assert.Contains(lines, line => line.Contains("Goal worktree cleanup cohort "));
    }

    [Fact]
    public void HostActivity_LiveIdleAndEmpty_RenderSnapshotAges()
    {
        var gate = Model();
        var other = gate with { Kind = "cohort", Members = [new("aaaaaaaa1", ""), new("bbbbbbbb2", "")], Elapsed = TimeSpan.FromMinutes(7) };
        var activity = new OwnerConsoleHostActivity("c8cfc17efull", "SampleTests, +2", DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5));
        var lines = Render(gate with { OtherLiveGates = [other], HostActivity = [activity] }, 120);
        Assert.Equal("ALSO ON HOST  gate cohort aaaaaaaa+bbbbbbbb 7m", lines[^2]);
        Assert.Equal("ALSO ON HOST  c8cfc17e evidence (SampleTests, +2) 5m", lines[^1]);
        Assert.Equal(new[] { "gate: idle", lines[^1] }, Render(OwnerConsoleGateProgress.Idle() with { HostActivity = [activity] }, 120));
        Assert.DoesNotContain(Render(gate), line => line.StartsWith("ALSO ON HOST"));
        Assert.Equal(new[] { "gate: unavailable" }, OwnerConsoleGateLayout.Lines(null, 80, false));
    }

    [Fact]
    public void UnknownOutcomesQuietBoundaryAndDataCharacters_AreRenderedSafely()
    {
        var gate = Model() with { Lanes =
        [
            Lane("no outcome", OwnerConsoleGateLaneState.Done),
            Lane("café\nname", OwnerConsoleGateLaneState.Running, elapsed: 20, median: null) with { QuietSeconds = 301 }
        ] };
        var lines = Render(gate, 120);
        Assert.Contains("DONE  1 without a recorded outcome", lines);
        Assert.Contains(lines, line => line.Contains("caf??name") && line.EndsWith("[----------] quiet 5m"));
        Assert.DoesNotContain(Render(gate with { Lanes = [gate.Lanes[1] with { QuietSeconds = 300 }] }, 120),
            line => line.Contains("quiet"));
        Assert.Equal(new[] { "…" }, OwnerConsoleGateLayout.Lines(null, 1, false));
    }

    private static string[] Render(OwnerConsoleGateProgress gate, int width = 100, bool expanded = false)
    {
        var lines = OwnerConsoleGateLayout.Lines(gate, width, expanded).ToArray();
        Assert.All(lines, line =>
        {
            Assert.True(line.Length <= width, line);
            Assert.All(line, c => Assert.True(c is >= ' ' and <= '~' || c == '…', line));
        });
        return lines;
    }

    private static void AssertColumns(IReadOnlyList<string> lines)
    {
        var rows = lines.Where(line => line.Length > 3 && line[0] == ' ' && "x>+.=".Contains(line[1]) &&
            line.Contains(" / ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(rows);
        var slash = rows[0].IndexOf(" / ", StringComparison.Ordinal);
        // Five-wide elapsed, four-wide median, twelve-wide location in this fixture.
        Assert.All(rows, row => Assert.Equal(slash, row.IndexOf(" / ", StringComparison.Ordinal)));
        foreach (var row in rows.Where(row => row[1] != '.'))
        {
            Assert.Equal('s', row[slash - 1]);
            var location = row.Substring(slash + 9, 12).Trim();
            Assert.Contains(location, new[] { "local", "local slot 0", "local slot 1", "mcg-exec-1", "mcg-exec-2" });
            Assert.Contains(row[(slash + 23)..], new[] { "failed", "passed", "cached", "[##########]", "[#---------]", "[#####-----]", "[----------]" });
        }
    }

    private static OwnerConsoleGateProgress Model() => new(true, "train",
        [new("ca798e7c", "First"), new("171a09ca", "Second")], DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(29),
        [
            Lane("Remainder", OwnerConsoleGateLaneState.Done, "failed", 1091, 970, "local slot 0") with
                { FailingTestNames = ["AlphaCase.FailsOnPurpose", "BetaCase.AlsoFails", "GammaCase.Fails", "DeltaCase.Fails"] },
            Lane("confirmation", OwnerConsoleGateLaneState.Running, elapsed: 60, median: null, manifest: false) with
                { IsAttribution = true, Target = "reviewer focused evidence: Infra FullyQualifiedName~Fails" },
            Lane("Fast lane", OwnerConsoleGateLaneState.Running, elapsed: 100, median: 600, location: "local slot 1"),
            Lane("Goal worktree cleanup cohort", OwnerConsoleGateLaneState.Running, elapsed: 290, median: 573, location: "mcg-exec-1"),
            Lane("Process spawning parallel", OwnerConsoleGateLaneState.Running, elapsed: 772, median: 555, location: "mcg-exec-2"),
            Lane("provider environment tests", OwnerConsoleGateLaneState.Running, elapsed: 40, median: null, manifest: false),
            Lane("Mtp managed project rebuild", OwnerConsoleGateLaneState.Queued, median: 210),
            Lane("Passed A", OwnerConsoleGateLaneState.Done, "passed"),
            Lane("Passed B", OwnerConsoleGateLaneState.Done, "passed"),
            Lane("Passed C", OwnerConsoleGateLaneState.Done, "passed"),
            Lane("Cached", OwnerConsoleGateLaneState.Cached, "passed"),
            Lane("cli tests", OwnerConsoleGateLaneState.Done, "passed", manifest: false),
            Lane("cli tests [trusted main baseline]", OwnerConsoleGateLaneState.Done, "passed", manifest: false)
        ], .62, 540, 5, 10);

    private static OwnerConsoleGateLane Lane(string name, OwnerConsoleGateLaneState state, string outcome = "unknown",
        int elapsed = 0, double? median = 100, string location = "local", bool manifest = true) =>
        new(name, state, outcome, location, TimeSpan.FromSeconds(elapsed), median, false, IsManifestLane: manifest);
}
